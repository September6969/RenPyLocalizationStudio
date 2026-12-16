using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RenPyLocalizationStudio.Core.Agent;

/// <summary>
/// 应用生命周期状态。一个条目在一次任务内只有一个当前应用记录；历史全部保留在 audit 中。
/// pending 待审核 · accepted GUI 已接受待保存 · applied 实际落盘 · partial 部分文件成功 ·
/// conflict 冲突 · rejected 拒绝 · invalidated 失效 · rolled_back 已回滚 · proofread 人工校对。
/// </summary>
public enum AgentApplicationState { Pending, Accepted, Applied, Partial, Conflict, Rejected, Invalidated, RolledBack, Proofread }

/// <summary>应用条件与可信基线：提交时的原文哈希、译文基线、任务与语言。</summary>
public sealed record AgentApplyCondition(string Key, string Original, string Baseline, string OriginalHash, Guid JobId, string Language, long Revision);

public sealed record AgentApplicationEntry(
    string Key, string Original, string Baseline, string Translation, string Source, long Revision,
    AgentApplicationState State, long StateRevision, int Attempts, string? Operation, string? Detail, string Updated);

internal sealed record AgentApplicationUpdate(AgentApplicationEntry Entry, AgentApplicationState State, string Action, string? Detail);

internal sealed class AgentApplications
{
    private readonly SqliteConnection _connection;

    public AgentApplications(SqliteConnection connection) => _connection = connection;

    public int RegisterPending(Guid job, string language, IReadOnlyList<(AgentApplyCondition Condition, string Translation)> pending)
    {
        if (pending.Count == 0) return 0;
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO application(entry,job,language,original,baseline,original_hash,translation,source,revision,state)
            SELECT item.value->>'key',$job,$language,item.value->>'original',item.value->>'baseline',item.value->>'hash',
                item.value->>'translation','submitted',item.value->>'revision',$pending
            FROM json_each($items) AS item
            WHERE EXISTS (SELECT 1 FROM current c WHERE c.entry=item.value->>'key' AND c.revision=item.value->>'revision')
            ON CONFLICT(entry) DO UPDATE SET original=excluded.original, baseline=excluded.baseline, original_hash=excluded.original_hash,
                translation=excluded.translation, source=excluded.source, revision=excluded.revision, state=excluded.state,
                detail=NULL, operation=NULL, updated=CURRENT_TIMESTAMP, state_revision=application.state_revision+1
            WHERE application.revision<>excluded.revision OR application.state=$rolledBack
            """;
        command.Parameters.AddWithValue("$job", job.ToString("N"));
        command.Parameters.AddWithValue("$language", language);
        command.Parameters.AddWithValue("$pending", (int)AgentApplicationState.Pending);
        command.Parameters.AddWithValue("$rolledBack", (int)AgentApplicationState.RolledBack);
        command.Parameters.AddWithValue("$items", JsonSerializer.Serialize(pending.Select(item => new
        {
            key = item.Condition.Key,
            original = item.Condition.Original,
            baseline = item.Condition.Baseline,
            hash = item.Condition.OriginalHash,
            revision = item.Condition.Revision,
            translation = item.Translation
        })));
        return command.ExecuteNonQuery();
    }

    public void Update(IReadOnlyList<AgentApplicationUpdate> outcomes, string source, string? operation)
    {
        if (outcomes.Count == 0) return;
        using var transaction = _connection.BeginTransaction();
        using var update = _connection.CreateCommand();
        update.Transaction = transaction;
        // 状态回写只针对本次已处理的修订，避免覆盖运行期间到达的新修订。
        update.CommandText = """
            UPDATE application SET state=$state, state_revision=state_revision+1, source=$source, detail=$detail,
                operation=COALESCE($operation,operation), updated=CURRENT_TIMESTAMP
            WHERE entry=$key AND revision=$revision AND state_revision=$version
            """;
        var key = update.Parameters.Add("$key", SqliteType.Text);
        var revision = update.Parameters.Add("$revision", SqliteType.Integer);
        var version = update.Parameters.Add("$version", SqliteType.Integer);
        var state = update.Parameters.Add("$state", SqliteType.Integer);
        var detail = update.Parameters.Add("$detail", SqliteType.Text);
        update.Parameters.AddWithValue("$source", source);
        update.Parameters.AddWithValue("$operation", (object?)operation ?? DBNull.Value);
        update.Prepare();
        using var audit = _connection.CreateCommand();
        audit.Transaction = transaction;
        audit.CommandText = "INSERT INTO application_audit(entry,action,detail) VALUES($key,$action,$detail)";
        var auditKey = audit.Parameters.Add("$key", SqliteType.Text);
        var action = audit.Parameters.Add("$action", SqliteType.Text);
        var auditDetail = audit.Parameters.Add("$detail", SqliteType.Text);
        audit.Prepare();
        foreach (var outcome in outcomes)
        {
            key.Value = outcome.Entry.Key;
            revision.Value = outcome.Entry.Revision;
            version.Value = outcome.Entry.StateRevision;
            state.Value = (int)outcome.State;
            detail.Value = (object?)outcome.Detail ?? DBNull.Value;
            if (update.ExecuteNonQuery() != 1) continue;
            auditKey.Value = outcome.Entry.Key;
            action.Value = outcome.Action;
            auditDetail.Value = outcome.Detail ?? source;
            audit.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public static void Create(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS application(
                entry TEXT PRIMARY KEY,
                job TEXT NOT NULL,
                language TEXT NOT NULL,
                original TEXT NOT NULL,
                baseline TEXT NOT NULL,
                original_hash TEXT NOT NULL,
                translation TEXT NOT NULL,
                source TEXT NOT NULL,
                revision INTEGER NOT NULL DEFAULT 0,
                state INTEGER NOT NULL DEFAULT 0,
                state_revision INTEGER NOT NULL DEFAULT 0,
                attempts INTEGER NOT NULL DEFAULT 0,
                operation TEXT,
                detail TEXT,
                quantifier TEXT,
                updated TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
            CREATE TABLE IF NOT EXISTS application_file(entry TEXT NOT NULL, path TEXT NOT NULL, state TEXT NOT NULL,
                PRIMARY KEY(entry,path));
            CREATE INDEX IF NOT EXISTS application_state ON application(state);
            """;
        command.ExecuteNonQuery();
    }

    public void Set(AgentApplyCondition condition, string translation, string source, AgentApplicationState state, string? detail = null, string? operation = null)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO application(entry,job,language,original,baseline,original_hash,translation,source,revision,state,state_revision,detail,operation)
            VALUES($entry,$job,$language,$original,$baseline,$hash,$translation,$source,$revision,$state,0,$detail,$operation)
            ON CONFLICT(entry) DO UPDATE SET
                original=excluded.original, baseline=excluded.baseline, original_hash=excluded.original_hash,
                translation=excluded.translation, source=excluded.source, revision=excluded.revision,
                detail=excluded.detail, updated=CURRENT_TIMESTAMP, state_revision=application.state_revision+1,
                operation=CASE WHEN excluded.operation IS NOT NULL OR application.revision<>excluded.revision
                    THEN excluded.operation ELSE application.operation END,
                state=CASE
                    WHEN application.state=$proofread THEN $proofread
                    WHEN application.state=$applied AND excluded.state=$pending THEN excluded.state
                    WHEN application.state=$partial AND excluded.state IN ($pending,$accepted) THEN excluded.state
                    WHEN application.state=$rolled_back AND excluded.state=$pending THEN $invalidated
                    WHEN application.state=$invalidated AND excluded.state=$pending THEN $invalidated
                    ELSE excluded.state END;
            """;
        Bind(command, condition, translation, source, state);
        command.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
        command.Parameters.AddWithValue("$operation", (object?)operation ?? DBNull.Value);
        command.Parameters.AddWithValue("$proofread", (int)AgentApplicationState.Proofread);
        command.Parameters.AddWithValue("$applied", (int)AgentApplicationState.Applied);
        command.Parameters.AddWithValue("$partial", (int)AgentApplicationState.Partial);
        command.Parameters.AddWithValue("$rolled_back", (int)AgentApplicationState.RolledBack);
        command.Parameters.AddWithValue("$invalidated", (int)AgentApplicationState.Invalidated);
        command.Parameters.AddWithValue("$pending", (int)AgentApplicationState.Pending);
        command.Parameters.AddWithValue("$accepted", (int)AgentApplicationState.Accepted);
        command.ExecuteNonQuery();
    }

    private static void Bind(SqliteCommand command, AgentApplyCondition condition, string translation, string source, AgentApplicationState state)
    {
        command.Parameters.AddWithValue("$entry", condition.Key);
        command.Parameters.AddWithValue("$job", condition.JobId.ToString("N"));
        command.Parameters.AddWithValue("$language", condition.Language);
        command.Parameters.AddWithValue("$original", condition.Original);
        command.Parameters.AddWithValue("$baseline", condition.Baseline);
        command.Parameters.AddWithValue("$hash", condition.OriginalHash);
        command.Parameters.AddWithValue("$translation", translation);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$revision", condition.Revision);
        command.Parameters.AddWithValue("$state", (int)state);
    }

    /// <summary>原子地将若干条从预期状态迁移到新状态；任一不匹配则整体不生效，返回未迁移的条目。</summary>
    public IReadOnlyList<string> Transition(IEnumerable<string> entries, AgentApplicationState expected, AgentApplicationState next,
        string? operation = null, string? detail = null, bool countAttempt = false)
    {
        var skipped = new List<string>();
        using var command = _connection.CreateCommand();
        command.CommandText = "UPDATE application SET state=$next, operation=COALESCE($operation,operation), detail=COALESCE($detail,detail), updated=CURRENT_TIMESTAMP, attempts=attempts+$attempt WHERE entry=$entry AND state=$expected";
        command.Parameters.AddWithValue("$next", (int)next);
        command.Parameters.AddWithValue("$expected", (int)expected);
        command.Parameters.AddWithValue("$operation", (object?)operation ?? DBNull.Value);
        command.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
        command.Parameters.AddWithValue("$attempt", countAttempt ? 1 : 0);
        var entryParameter = command.Parameters.Add("$entry", SqliteType.Text);
        foreach (var entry in entries)
        {
            entryParameter.Value = entry;
            if (command.ExecuteNonQuery() != 1) skipped.Add(entry);
        }
        return skipped;
    }

    /// <summary>写入应用记录并同步条目来源，例如 GUI 保存后把提交时的行号替换为当前落盘位置。</summary>
    public void MarkProofread(IEnumerable<string> entries)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "UPDATE application SET state=$state, detail='人工校对', updated=CURRENT_TIMESTAMP WHERE entry=$entry AND state IN ($applied,$accepted,$pending)";
        command.Parameters.AddWithValue("$state", (int)AgentApplicationState.Proofread);
        command.Parameters.AddWithValue("$applied", (int)AgentApplicationState.Applied);
        command.Parameters.AddWithValue("$accepted", (int)AgentApplicationState.Accepted);
        command.Parameters.AddWithValue("$pending", (int)AgentApplicationState.Pending);
        var entryParameter = command.Parameters.Add("$entry", SqliteType.Text);
        foreach (var entry in entries) { entryParameter.Value = entry; command.ExecuteNonQuery(); }
    }

    public string? Detail(string entry)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT detail FROM application WHERE entry=$entry";
        command.Parameters.AddWithValue("$entry", entry);
        return command.ExecuteScalar() as string;
    }

    /// <summary>按条目写入逐文件结果；一个条目可能分布在多个 TL 文件中。</summary>
    public void RecordFiles(string entry, IEnumerable<(string Path, string State)> files, bool reset = true)
    {
        if (reset)
        {
            using var clear = _connection.CreateCommand();
            clear.CommandText = "DELETE FROM application_file WHERE entry=$entry";
            clear.Parameters.AddWithValue("$entry", entry);
            clear.ExecuteNonQuery();
        }
        using var command = _connection.CreateCommand();
        command.CommandText = "INSERT INTO application_file(entry,path,state) VALUES($entry,$path,$state) ON CONFLICT(entry,path) DO UPDATE SET state=excluded.state";
        foreach (var (path, state) in files)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$entry", entry);
            command.Parameters.AddWithValue("$path", path);
            command.Parameters.AddWithValue("$state", state);
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<AgentApplicationEntry> List(AgentApplicationState? state = null, IReadOnlyCollection<string>? keys = null,
        AgentApplicationState? alternateState = null)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT entry,original,baseline,translation,source,revision,state,state_revision,attempts,operation,detail,updated
            FROM application WHERE 1=1
            """ + (state is null ? "" : " AND state IN ($state,$alternate)")
            + (keys is null ? "" : " AND entry IN (SELECT value FROM json_each($keys))") + " ORDER BY updated, entry";
        if (state is not null)
        {
            command.Parameters.AddWithValue("$state", (int)state.Value);
            command.Parameters.AddWithValue("$alternate", (int)(alternateState ?? state.Value));
        }
        if (keys is not null) command.Parameters.AddWithValue("$keys", System.Text.Json.JsonSerializer.Serialize(keys));
        using var reader = command.ExecuteReader();
        var result = new List<AgentApplicationEntry>();
        while (reader.Read())
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetInt64(5), (AgentApplicationState)reader.GetInt32(6), reader.GetInt64(7), reader.GetInt32(8),
                reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetString(11)));
        return result;
    }

    public IReadOnlyDictionary<string, IReadOnlyList<(string Path, string State)>> Files()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT entry,path,state FROM application_file ORDER BY entry,path";
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, List<(string Path, string State)>>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (!result.TryGetValue(reader.GetString(0), out var files)) result[reader.GetString(0)] = files = [];
            files.Add((reader.GetString(1), reader.GetString(2)));
        }
        return result.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<(string Path, string State)>)pair.Value, StringComparer.Ordinal);
    }

    public void Audit(string entry, string action, string detail)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "INSERT INTO application_audit(entry,action,detail) VALUES($entry,$action,$detail)";
        command.Parameters.AddWithValue("$entry", entry);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$detail", detail);
        command.ExecuteNonQuery();
    }

    public static void CreateAudit(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS application_audit(id INTEGER PRIMARY KEY, time TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, entry TEXT NOT NULL, action TEXT NOT NULL, detail TEXT NOT NULL)";
        command.ExecuteNonQuery();
    }
}

public static class AgentApplicationText
{
    /// <summary>解析 CLI/MCP 传入的状态名（大小写不敏感），非法值抛出参数错误。</summary>
    public static AgentApplicationState Parse(string value) =>
        Enum.TryParse<AgentApplicationState>(value, ignoreCase: true, out var state) && Enum.IsDefined(state)
            ? state
            : throw new ArgumentException("未知的应用状态：" + value, nameof(value));

    public static string Describe(AgentApplicationState state) => state switch
    {
        AgentApplicationState.Pending => "待审核",
        AgentApplicationState.Accepted => "已接受待保存",
        AgentApplicationState.Applied => "已应用",
        AgentApplicationState.Partial => "部分应用",
        AgentApplicationState.Conflict => "冲突",
        AgentApplicationState.Rejected => "已拒绝",
        AgentApplicationState.Invalidated => "已失效",
        AgentApplicationState.RolledBack => "已回滚",
        AgentApplicationState.Proofread => "人工校对",
        _ => state.ToString()
    };

    public static string Json(AgentApplicationEntry entry) => JsonSerializer.Serialize(new
    {
        entry.Key,
        entry.Original,
        entry.Baseline,
        entry.Translation,
        entry.Source,
        entry.Revision,
        state = entry.State.ToString(),
        text = Describe(entry.State),
        entry.Attempts,
        entry.Operation,
        entry.Detail,
        entry.Updated
    }, AgentPackage.Json);
}
