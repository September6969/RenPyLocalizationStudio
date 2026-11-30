using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace RenPyLocalizationStudio.Core.Agent;

public sealed record AgentRevision(long Revision, string Key, int Batch, string Translation, string Reason, string State);

internal sealed class AgentLedger : IDisposable
{
    private readonly SqliteConnection _connection;

    public AgentLedger(string directory)
    {
        _connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "ledger.db"), Pooling = false, DefaultTimeout = 5
        }.ToString());
        _connection.Open();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS revision(
                id INTEGER PRIMARY KEY, entry TEXT NOT NULL, batch INTEGER NOT NULL, translation TEXT NOT NULL,
                reason TEXT NOT NULL, digest TEXT UNIQUE NOT NULL, received TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
            CREATE TABLE IF NOT EXISTS current(entry TEXT PRIMARY KEY, revision INTEGER NOT NULL, state TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS audit(id INTEGER PRIMARY KEY, time TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                action TEXT NOT NULL, entry TEXT NOT NULL, revision INTEGER NOT NULL);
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
            ON CONFLICT(entry) DO UPDATE SET revision=excluded.revision,state='submitted';
            INSERT INTO audit(action,entry,revision) VALUES('submit',$key,$id);
            """;
        advance.Parameters.Add("$key", SqliteType.Text);
        advance.Parameters.Add("$id", SqliteType.Integer);
        foreach (var result in results)
        {
            token.ThrowIfCancellationRequested();
            command.Parameters["$key"].Value = result.Key;
            command.Parameters["$batch"].Value = result.Batch;
            command.Parameters["$value"].Value = result.Translation;
            command.Parameters["$reason"].Value = result.Reason;
            command.Parameters["$digest"].Value = TranslationIdentity.Hash(JsonSerializer.Serialize(result, AgentPackage.Json));
            if (command.ExecuteScalar() is not long revision) continue;
            advance.Parameters["$key"].Value = result.Key;
            advance.Parameters["$id"].Value = revision;
            advance.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public IReadOnlyList<AgentRevision> Current(bool history = false)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT r.id,r.entry,r.batch,r.translation,r.reason,COALESCE(c.state,'superseded')
            FROM revision r LEFT JOIN current c ON c.revision=r.id
            """ + (history ? "" : " WHERE c.revision IS NOT NULL") + " ORDER BY r.id";
        var rows = new List<AgentRevision>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2),
            reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        return rows;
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

    public void Dispose() => _connection.Dispose();
}
