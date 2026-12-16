using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RenPyLocalizationStudio.Core.Agent;

public sealed record AgentRevision(long Revision, string Key, int Batch, string Translation, string Reason, string State);

internal sealed class AgentLedger : IDisposable
{
    private readonly SqliteConnection _connection;

    public AgentLedger(string directory)
    {
        _connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "ledger.db"),
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        _connection.Open();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS revision(
                id INTEGER PRIMARY KEY, entry TEXT NOT NULL, batch INTEGER NOT NULL, translation TEXT NOT NULL,
                reason TEXT NOT NULL, digest TEXT UNIQUE NOT NULL, received TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
            CREATE TABLE IF NOT EXISTS current(entry TEXT PRIMARY KEY, revision INTEGER NOT NULL, state TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS lease(batch INTEGER PRIMARY KEY,worker TEXT NOT NULL,expires INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS audit(id INTEGER PRIMARY KEY, time TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                action TEXT NOT NULL, entry TEXT NOT NULL, revision INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS revision_entry ON revision(entry);
            CREATE INDEX IF NOT EXISTS audit_revision ON audit(revision);
            """;
        command.ExecuteNonQuery();
    }

    public void Submit(IReadOnlyList<AgentResult> results, CancellationToken token)
    {
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO revision(entry,batch,translation,reason,digest) VALUES($key,$batch,$value,$reason,$digest)
            RETURNING id;
            """;
        foreach (var parameter in new[] { "$key", "$value", "$reason", "$digest" }) command.Parameters.Add(parameter, SqliteType.Text);
        command.Parameters.Add("$batch", SqliteType.Integer);
        using var advance = _connection.CreateCommand();
        advance.Transaction = transaction;
        advance.CommandText = """
            INSERT INTO current(entry,revision,state) VALUES($key,$id,'submitted')
            ON CONFLICT(entry) DO UPDATE SET revision=excluded.revision,state='submitted'
                WHERE current.revision=$base;
            INSERT INTO audit(action,entry,revision)
                SELECT CASE WHEN revision=$id THEN 'submit' ELSE 'conflict' END,$key,$id
                FROM current WHERE entry=$key;
            """;
        advance.Parameters.Add("$key", SqliteType.Text);
        advance.Parameters.Add("$id", SqliteType.Integer);
        advance.Parameters.Add("$base", SqliteType.Integer);
        foreach (var result in results)
        {
            token.ThrowIfCancellationRequested();
            command.Parameters["$key"].Value = result.Key;
            command.Parameters["$batch"].Value = result.Batch;
            command.Parameters["$value"].Value = result.Translation;
            command.Parameters["$reason"].Value = result.Reason;
            command.Parameters["$digest"].Value = TranslationIdentity.Hash(JsonSerializer.Serialize(result, AgentPackage.Json));
            // 幂等：相同内容已登记（无论来自相同或不同的幂等键）不重复计数，也不新增修订。
            if (command.ExecuteScalar() is not long revision) continue;
            advance.Parameters["$base"].Value = result.BaseRevision ?? 0;
            advance.Parameters["$key"].Value = result.Key;
            advance.Parameters["$id"].Value = revision;
            advance.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public IReadOnlyList<AgentRevision> Current(bool history = false, IReadOnlyCollection<string>? keys = null)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = (history
            ? """
                SELECT r.id,r.entry,r.batch,r.translation,r.reason,
                    COALESCE(c.state, CASE WHEN EXISTS(
                        SELECT 1 FROM audit a WHERE a.revision=r.id AND a.action='conflict'
                    ) THEN 'conflict' ELSE 'superseded' END)
                FROM revision r LEFT JOIN current c ON c.entry=r.entry AND c.revision=r.id
                """
            : """
                SELECT r.id,c.entry,r.batch,r.translation,r.reason,c.state
                FROM current c JOIN revision r ON r.id=c.revision
                """)
            + (keys is null ? "" : history ? " WHERE r.entry IN (SELECT value FROM json_each($keys))"
                : " WHERE c.entry IN (SELECT value FROM json_each($keys))")
            + " ORDER BY r.id";
        if (keys is not null) command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(keys));
        var rows = new List<AgentRevision>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2),
            reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        return rows;
    }

    public void Decide(string key, long selectedRevision, long expectedCurrent, bool accept)
    {
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE current SET revision=$id,state=$state WHERE entry=$key AND revision=$expected
            AND EXISTS(SELECT 1 FROM revision WHERE entry=$key AND id=$id)
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$id", selectedRevision);
        command.Parameters.AddWithValue("$expected", expectedCurrent);
        command.Parameters.AddWithValue("$state", accept ? "submitted" : "rejected");
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("条目已更新，请重新读取修订。");
        command.CommandText = "INSERT INTO audit(action,entry,revision) VALUES($state,$key,$id)";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void Retry(string key, long revision)
    {
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$id", revision);
        command.CommandText = "UPDATE current SET state='retry' WHERE entry=$key AND revision=$id";
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("条目版本已变化，请重新读取任务状态。");
        command.CommandText = "INSERT INTO audit(action,entry,revision) VALUES('retry',$key,$id)";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>回滚后把指定修订退回待办：当前修订回到 retry，任务进度随之重新可领取。</summary>
    public void Reopen(IEnumerable<long> revisions)
    {
        using var transaction = _connection.BeginTransaction();
        using var update = _connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE current SET state='retry' WHERE revision=$id";
        update.Parameters.AddWithValue("$id", 0L);
        using var audit = _connection.CreateCommand();
        audit.Transaction = transaction;
        audit.CommandText = "INSERT INTO audit(action,entry,revision) SELECT 'reopen', entry, id FROM revision WHERE id=$id";
        audit.Parameters.AddWithValue("$id", 0L);
        foreach (var revision in revisions)
        {
            update.Parameters["$id"].Value = revision;
            if (update.ExecuteNonQuery() != 1) continue;
            audit.Parameters["$id"].Value = revision;
            audit.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>读取全部租约（含已过期），进度统计按过期时间自行判定。</summary>
    public IReadOnlyList<LeaseRow> Leases()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT batch,worker,expires FROM lease ORDER BY batch";
        using var reader = command.ExecuteReader();
        var rows = new List<LeaseRow>();
        while (reader.Read())
            rows.Add(new(reader.GetInt32(0), reader.GetString(1), DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2))));
        return rows;
    }

    public int? Claim(IEnumerable<int> pendingBatches, string worker)
    {
        if (string.IsNullOrWhiteSpace(worker) || worker.Length > 128) throw new InvalidDataException("领取者名称须为 1 至 128 字符。");
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM lease WHERE expires <= unixepoch();";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT batch,worker FROM lease";
        var owners = new Dictionary<int, string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) owners.Add(reader.GetInt32(0), reader.GetString(1));
        var available = pendingBatches.Distinct().ToArray();
        var next = available.FirstOrDefault(batch => owners.GetValueOrDefault(batch) == worker);
        if (next == 0) next = available.FirstOrDefault(batch => !owners.ContainsKey(batch));
        if (next == 0) { transaction.Commit(); return null; }
        command.CommandText = "INSERT INTO lease VALUES($batch,$worker,unixepoch()+900) ON CONFLICT(batch) DO UPDATE SET expires=excluded.expires";
        command.Parameters.AddWithValue("$batch", next);
        command.Parameters.AddWithValue("$worker", worker);
        command.ExecuteNonQuery();
        transaction.Commit();
        return next;
    }

    public void Dispose() => _connection.Dispose();
}
