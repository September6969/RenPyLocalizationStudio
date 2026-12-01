using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.Core.Agent;

public enum AgentMode { ReadOnly, SemiAutomatic, Autonomous }
[Flags]
public enum AgentWriteScope { Translation = 1, ExtraStrings = 2, Replace = 4, StandardPatch = 8 }
public sealed record AgentFileOutcome(string File, string State);
public sealed record AgentExecutionReport(Guid Operation, IReadOnlyList<AgentFileOutcome> Files, IReadOnlyList<Diagnostic> Diagnostics)
{
    /// <summary>本次执行后本任务全部应用记录（待审核/已接受/已应用/冲突/已回滚等）。</summary>
    public IReadOnlyList<AgentApplicationEntry> Applications { get; init; } = [];
}

public sealed partial class AgentExecution
{
    private readonly AgentJob _job;
    private readonly FileSystemService _files = new();
    // 最近一次 InspectFiles 发现“回滚已写盘、记录未对账”的文件，供回滚补完对账。

    public AgentExecution(AgentJob job) => _job = job;

    /// <summary>执行实例绑定的任务登记，供宿主复用权限之外的只读信息（如应用记录与变更集）。</summary>
    public AgentJob JobInfo => _job;

    internal SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_job.DirectoryPath, "ledger.db"),
            Pooling = false
        }.ToString());
        db.Open();
        using var create = db.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS grant_session(digest TEXT PRIMARY KEY, expires INTEGER NOT NULL, revoked INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS grant_scope(digest TEXT PRIMARY KEY, scopes INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS policy(singleton INTEGER PRIMARY KEY CHECK(singleton=1),mode INTEGER NOT NULL);
            INSERT OR IGNORE INTO policy VALUES(1,1);
            CREATE TABLE IF NOT EXISTS permission_event(id INTEGER PRIMARY KEY,time TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,action TEXT NOT NULL,scopes INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS created_file(op TEXT NOT NULL,path TEXT NOT NULL,PRIMARY KEY(op,path));
            CREATE TABLE IF NOT EXISTS patch_operation(op TEXT PRIMARY KEY,proposal TEXT NOT NULL,scope INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS patch_proposal(id TEXT PRIMARY KEY, payload TEXT NOT NULL, before_hash TEXT,
                after_hash TEXT NOT NULL, received TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
            CREATE TABLE IF NOT EXISTS file_intent(op TEXT NOT NULL,path TEXT NOT NULL,before BLOB NOT NULL,
                before_hash TEXT NOT NULL,after_hash TEXT NOT NULL,rolled_back INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(op,path));
            """;
        create.ExecuteNonQuery();
        // 两阶段文件日志：committed 在替换成功后立即写入，用于崩溃后收敛“未标记但内容已更新”的中间态。
        using var alter = db.CreateCommand();
        alter.CommandText = "ALTER TABLE file_intent ADD COLUMN committed INTEGER NOT NULL DEFAULT 0";
        try { alter.ExecuteNonQuery(); }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1) { }
        using var index = db.CreateCommand();
        index.CommandText = "CREATE INDEX IF NOT EXISTS file_intent_op ON file_intent(op)";
        index.ExecuteNonQuery();
        return db;
    }

    public void SetMode(AgentMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var update = db.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE grant_session SET revoked=1 WHERE (SELECT mode FROM policy WHERE singleton=1) <> $mode;
            UPDATE policy SET mode=$mode WHERE singleton=1;
            INSERT INTO permission_event(action,scopes) VALUES('policy',$mode);
            """;
        update.Parameters.AddWithValue("$mode", (int)mode);
        update.ExecuteNonQuery();
        transaction.Commit();
    }

    public string GrantTranslationSession(TimeSpan lifetime) => GrantSession(lifetime, AgentWriteScope.Translation);

    public string GrantSession(TimeSpan lifetime, AgentWriteScope scopes)
    {
        if (scopes == 0 || ((int)scopes & ~15) != 0) throw new ArgumentOutOfRangeException(nameof(scopes));
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromHours(24)) throw new ArgumentOutOfRangeException(nameof(lifetime));
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var db = Open();
        using var command = db.CreateCommand();
        using var transaction = db.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = "SELECT mode FROM policy WHERE singleton=1";
        var mode = (AgentMode)Convert.ToInt32(command.ExecuteScalar());
        if (mode == AgentMode.ReadOnly || mode == AgentMode.SemiAutomatic && scopes != AgentWriteScope.Translation)
            throw new UnauthorizedAccessException("任务当前模式不允许签发这些写入权限。");
        command.CommandText = """
            INSERT INTO grant_session(digest,expires) VALUES($hash,$expires);
            INSERT INTO grant_scope VALUES($hash,$scopes);
            INSERT INTO permission_event(action,scopes) VALUES('grant',$scopes);
            """;
        command.Parameters.AddWithValue("$scopes", (int)scopes);
        command.Parameters.AddWithValue("$hash", TranslationIdentity.Hash(secret));
        command.Parameters.AddWithValue("$expires", DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds());
        command.ExecuteNonQuery();
        transaction.Commit();
        return secret;
    }

    public void RevokeAll()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE grant_session SET revoked=1; INSERT INTO permission_event(action,scopes) VALUES('revoke',0)";
        command.ExecuteNonQuery();
    }

    internal HashSet<string> CommittedDocuments(ProjectSnapshot snapshot)
    {
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT path,after_hash FROM file_intent WHERE rolled_back=0 AND committed=1";
        var baseline = snapshot.TlDocuments.ToDictionary(doc => Path.GetRelativePath(snapshot.GameDirectory, doc.File.FullPath),
            StringComparer.OrdinalIgnoreCase);
        var confirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = query.ExecuteReader();
        while (reader.Read())
            if (baseline.TryGetValue(reader.GetString(0), out var doc) && doc.File.Sha256 == reader.GetString(1))
                confirmed.Add(doc.File.FullPath);
        return confirmed;
    }

    public IReadOnlyList<Guid> Operations()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT op FROM file_intent GROUP BY op ORDER BY MIN(rowid) DESC";
        using var reader = command.ExecuteReader();
        var operations = new List<Guid>();
        while (reader.Read()) operations.Add(Guid.ParseExact(reader.GetString(0), "N"));
        return operations;
    }

    private void Authorize(SqliteConnection db, string? session, AgentWriteScope required = AgentWriteScope.Translation)
    {
        if (required == 0 || session?.Length != 64) throw new UnauthorizedAccessException("此操作缺少相应的任务会话授权。");
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM grant_session s JOIN grant_scope g ON s.digest=g.digest
            WHERE s.digest=$hash AND revoked=0 AND expires>$time AND (g.scopes & $required)=$required
            """;
        command.Parameters.AddWithValue("$required", (int)required);
        command.Parameters.AddWithValue("$hash", TranslationIdentity.Hash(session));
        command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (command.ExecuteScalar() == null) throw new UnauthorizedAccessException("任务会话授权已失效。");
    }

    public async Task<AgentExecutionReport> ApplyAsync(ProjectSnapshot snapshot, string? session, CancellationToken token)
    {
        var root = new ProjectRoot(snapshot.ProjectRoot);
        return await ProjectWriteCoordination.ExclusiveAsync(root, true, () => ApplyLockedAsync(snapshot, session, root, token), token).ConfigureAwait(false);
    }

    /// <summary>
    /// 在已持有项目写锁时应用：重新分析、复核任务与授权、逐文件重验路径与锁内基线，再交给现有 ProjectWriter。
    /// 磁盘已是目标译文的条目不重写；重复应用同一内容时复用最近的已提交操作编号。
    /// </summary>
    private async Task<AgentExecutionReport> ApplyLockedAsync(ProjectSnapshot snapshot, string? session, ProjectRoot root, CancellationToken token)
    {
        using var db = Open();
        AgentApplications.Create(db);
        AgentApplications.CreateAudit(db);
        Authorize(db, session);
        var fresh = await AnalyzeAsync(snapshot, token).ConfigureAwait(false);
        if (!AgentSaveReconciliation.PathEquals(root.FullPath, fresh.ProjectRoot))
            throw new InvalidDataException("项目路径在应用过程中发生变化。");
        var review = _job.PreviewSubmitted(fresh, token);
        if (review.Errors.Count > 0) throw new InvalidDataException(string.Join("\n", review.Errors.Take(20)));
        var rows = _job.ReadIndex(fresh);
        // 只有真正需要写盘的条目进入保存计划并记为已接受；其余保持待审核，避免产生“已应用”的假记录。
        var planned = review.Changes.Where(change =>
        {
            var row = rows[change.Key].Single();
            return row.Shared is not null
                ? row.Shared.Definitions.Any(definition => definition.TranslationText != change.After)
                : row.Unit!.TranslationText != change.After;
        }).ToList();
        var op = Guid.NewGuid();
        if (planned.Count == 0)
        {
            using var probe = db.CreateCommand();
            probe.CommandText = "SELECT op FROM file_intent WHERE committed=1 AND rolled_back=0 ORDER BY rowid DESC LIMIT 1";
            if (probe.ExecuteScalar() is string stored)
            {
                var existing = Guid.ParseExact(stored, "N");
                return new AgentExecutionReport(existing, InspectFiles(db, fresh, existing), []) { Applications = _job.Applications() };
            }
            return new AgentExecutionReport(op, [], []) { Applications = _job.Applications() };
        }
        _job.AcceptApplications(fresh, planned.Select(change => change.Key), "cli");
        foreach (var change in planned)
        {
            var row = rows[change.Key].Single();
            if (row.Shared != null) row.Shared.Unify(change.After);
            else { row.Unit!.TranslationText = change.After; row.Unit.IsDirty = true; }
        }
        var writer = new ProjectWriter(_files)
        {
            BeforeCommit = request =>
            {
                token.ThrowIfCancellationRequested();
                // 本进程已持项目写锁并重新分析；这里再核对授权、编辑器租约与路径仍属于当前语言 TL，磁盘基线由原子写校验。
                Authorize(db, session, AgentWriteScope.Translation);
                ProjectWriteCoordination.CheckEditors(root, token);
                var again = AllowedTarget(fresh, Path.GetRelativePath(fresh.GameDirectory, request.Target.FullPath));
                if (!AgentSaveReconciliation.PathEquals(again.FullPath, request.Target.FullPath)) throw new IOException("目标路径在提交前发生变化。");
                InsertIntent(db, fresh, op, request);
            },
            // 写盘后必须记录写后哈希与提交位，否则该文件会被永久判为“未应用”。
            AfterCommit = request => MarkCommitted(db, fresh, op, request)
        };
        var result = await writer.ExecuteAsync(new(fresh, false, false) { TrackAgentTranslations = true }, new Progress<ToolOperationProgress>(), token).ConfigureAwait(false);
        var plannedKeys = planned.Select(change => change.Key).ToArray();
        var outcome = AgentSaveReconciliation.Reconcile(fresh, _job, plannedKeys,
            AgentSaveReconciliation.FromSummary(result.Value?.Files ?? [], fresh),
            result.Status == OperationStatus.Cancelled, "cli", op);
        var diagnostics = result.Diagnostics.ToList();
        if (outcome.Status is "partial" or "failed" || outcome.Invalidated.Count > 0)
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "AGENT_APPLY_INCOMPLETE",
                $"本次应用未覆盖全部条目：成功 {outcome.Applied.Count}，失败 {outcome.Failed.Count}，失效 {outcome.Invalidated.Count}。", Category: DiagnosticCategory.FileSystem));
        var files = InspectFiles(db, fresh, op);
        if (files.Any(file => file.State == "applied")) AgentJob.AdvanceCheckpoint(AgentJob.RegistryForDirectory(_job.DirectoryPath), _job.Manifest.JobId);
        return new AgentExecutionReport(op, files, diagnostics) { Applications = outcome.Entries };
    }

    private async Task<ProjectSnapshot> AnalyzeAsync(ProjectSnapshot snapshot, CancellationToken token)
    {
        if (_job.Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || _job.Manifest.Language != snapshot.Language)
            throw new InvalidDataException("任务项目或语言不匹配。");
        var result = await new ProjectAnalysisService(_files).ExecuteAsync(new(snapshot.ProjectRoot, snapshot.Language),
            new Progress<ToolOperationProgress>(), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!result.IsSuccess || result.Value is not { } fresh || fresh.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new InvalidDataException("重新分析项目发现错误。");
        return fresh;
    }

    /// <summary>登记未提交的文件意向：写前内容与哈希必填，写后哈希在成功后补写。</summary>
    private static void InsertIntent(SqliteConnection db, ProjectSnapshot snapshot, Guid op, AtomicWriteRequest request)
    {
        var path = Path.GetRelativePath(snapshot.GameDirectory, request.Target.FullPath);
        var safe = AllowedTarget(snapshot, path);
        var exists = File.Exists(safe.FullPath);
        if (exists == request.RequireTargetMissing) throw new IOException("文件存在状态已变化。");
        var before = exists ? File.ReadAllBytes(safe.FullPath) : [];
        var hash = Convert.ToHexString(SHA256.HashData(before));
        if (exists && !string.Equals(hash, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("文件在建立写入基线之后发生变化。");
        using var insert = db.CreateCommand();
        // 提交前同时记录计划写后的哈希，重启时可从真实文件判断替换是否已经完成。
        insert.CommandText = "INSERT INTO file_intent(op,path,before,before_hash,after_hash) VALUES($op,$path,$before,$old,$after)";
        insert.Parameters.AddWithValue("$op", op.ToString("N"));
        insert.Parameters.AddWithValue("$path", path);
        insert.Parameters.AddWithValue("$before", before);
        insert.Parameters.AddWithValue("$old", hash);
        insert.Parameters.AddWithValue("$after", Convert.ToHexString(SHA256.HashData(request.Content)));
        using var transaction = db.BeginTransaction();
        insert.Transaction = transaction;
        insert.ExecuteNonQuery();
        if (!exists)
        {
            insert.CommandText = "INSERT INTO created_file(op,path) VALUES($op,$path)";
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// 写盘成功后记录真实写后哈希并置提交位；崩溃在替换与标记之间时日志仍未提交，
    /// 下一次检查只会得到“未应用”或“冲突”，不会误报已应用。
    /// </summary>
    private static void MarkCommitted(SqliteConnection db, ProjectSnapshot snapshot, Guid op, AtomicWriteRequest request)
    {
        var path = Path.GetRelativePath(snapshot.GameDirectory, request.Target.FullPath);
        var written = request.WrittenSha256 ?? Convert.ToHexString(SHA256.HashData(request.Content));
        using var update = db.CreateCommand();
        update.CommandText = "UPDATE file_intent SET after_hash=$after, committed=1 WHERE op=$op AND path=$path";
        update.Parameters.AddWithValue("$after", written.ToUpperInvariant());
        update.Parameters.AddWithValue("$op", op.ToString("N"));
        update.Parameters.AddWithValue("$path", path);
        update.ExecuteNonQuery();
    }

    /// <summary>
    /// 事务化写入：先登记未提交意向、直接替换文件，再在同一事务中记录写后哈希并置提交位。
    /// 替换失败时撤回日志并清理空的补丁操作登记，不留下幽灵操作。
    /// </summary>
    private static async Task<OperationResult<AtomicWriteSummary>> CommitAsync(AgentExecution owner, SqliteConnection db,
        ProjectSnapshot snapshot, Guid op, AtomicWriteRequest request, CancellationToken token)
    {
        var path = Path.GetRelativePath(snapshot.GameDirectory, request.Target.FullPath);
        InsertIntent(db, snapshot, op, request);
        var write = await owner._files.AtomicWriteAsync(request, new Progress<ToolOperationProgress>(), token).ConfigureAwait(false);
        using var transaction = db.BeginTransaction();
        using var update = db.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = write.IsSuccess
            ? "UPDATE file_intent SET after_hash=$after, committed=1 WHERE op=$op AND path=$path"
            : "DELETE FROM file_intent WHERE op=$op AND path=$path";
        if (write.IsSuccess) update.Parameters.AddWithValue("$after", write.Value!.Sha256.ToUpperInvariant());
        update.Parameters.AddWithValue("$op", op.ToString("N"));
        update.Parameters.AddWithValue("$path", path);
        update.ExecuteNonQuery();
        if (!write.IsSuccess)
        {
            update.CommandText = "DELETE FROM patch_operation WHERE op=$op AND NOT EXISTS(SELECT 1 FROM file_intent WHERE op=$op)";
            update.Parameters.Clear();
            update.Parameters.AddWithValue("$op", op.ToString("N"));
            update.ExecuteNonQuery();
        }
        transaction.Commit();
        return write;
    }

    /// <summary>补丁应用入口：在已持项目写锁时登记操作、固化预览内容并原子替换。</summary>
    internal static async Task<OperationResult<AtomicWriteSummary>> ReplaceAsync(AgentExecution owner, SqliteConnection db,
        ProjectSnapshot snapshot, Guid op, AtomicWriteRequest request, CancellationToken token) =>
        await CommitAsync(owner, db, snapshot, op, request, token).ConfigureAwait(false);

    private static ValidatedProjectPath AllowedTarget(ProjectSnapshot snapshot, string path)
    {
        var safe = new FileSystemService().ValidateProjectPath(new(snapshot.GameDirectory), path);
        if (safe.Value is not { } target || !path.Replace('\\', '/').StartsWith("tl/" + snapshot.Language + "/", StringComparison.OrdinalIgnoreCase) ||
            !path.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase) ||
            !(path.Replace('\\', '/').Equals($"tl/{snapshot.Language}/zzz.rpy", StringComparison.OrdinalIgnoreCase) ||
              path.Replace('\\', '/').Equals($"tl/{snapshot.Language}/{AgentExtraStrings.ModuleFile}", StringComparison.OrdinalIgnoreCase) ||
              snapshot.TlDocuments.Any(doc =>
                doc.File.FullPath.Equals(target.FullPath, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("写入路径不属于当前任务的 TL 文档。");
        ProjectWriteCoordination.CheckWritePath(target.FullPath);
        return target;
    }

    /// <summary>
    /// 按日志与磁盘实际内容判定每个文件的状态：applied（内容等于写后哈希）、
    /// rolled_back（已登记回滚且为写前状态）、original（未提交）、conflict（被后续修改）。
    /// </summary>
    private static List<AgentFileOutcome> InspectFiles(SqliteConnection db, ProjectSnapshot snapshot, Guid op)
    {
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT f.path,before_hash,after_hash,rolled_back, c.path IS NOT NULL FROM file_intent f
            LEFT JOIN created_file c ON c.op=f.op AND c.path=f.path WHERE f.op=$op ORDER BY f.path
            """;
        query.Parameters.AddWithValue("$op", op.ToString("N"));
        var files = new List<AgentFileOutcome>();
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            var path = reader.GetString(0);
            var safe = AllowedTarget(snapshot, path);
            string? hash = null;
            if (File.Exists(safe.FullPath))
            {
                using var stream = File.OpenRead(safe.FullPath);
                hash = Convert.ToHexString(SHA256.HashData(stream));
            }
            var original = reader.GetBoolean(4) ? hash is null : hash == reader.GetString(1);
            var rolledBack = reader.GetInt32(3) == 1;
            var state = rolledBack ? original ? "rolled_back" : "conflict"
                : original ? "original" : hash == reader.GetString(2) ? "applied" : "conflict";
            files.Add(new(path, state));
        }
        return files;
    }

    /// <summary>
    /// 重复应用同一内容时返回最近一次已提交且未回滚的翻译操作（排除补丁操作），
    /// 并要求其文件当前仍等于写后哈希；否则返回空，避免生成空的“操作”。
    /// </summary>
    private Guid? FindCommitted(ProjectSnapshot snapshot, Guid op)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT f.op FROM file_intent f
            WHERE f.committed=1 AND f.rolled_back=0 AND f.op<>$op
              AND NOT EXISTS(SELECT 1 FROM patch_operation p WHERE p.op=f.op)
            GROUP BY f.op ORDER BY MIN(f.rowid) DESC LIMIT 20
            """;
        command.Parameters.AddWithValue("$op", op.ToString("N"));
        using var reader = command.ExecuteReader();
        var operations = new List<Guid>();
        while (reader.Read()) operations.Add(Guid.ParseExact(reader.GetString(0), "N"));
        reader.Close();
        foreach (var candidate in operations)
        {
            var files = InspectFiles(db, snapshot, candidate);
            if (files.Count > 0 && files.All(file => file.State == "applied")) return candidate;
        }
        return null;
    }

    public Task<AgentExecutionReport> RollbackAsync(ProjectSnapshot snapshot, Guid op, string? session, bool execute, CancellationToken token) =>
        RollbackCoreAsync(snapshot, op, session, execute, false, token);

    public Task<AgentExecutionReport> RollbackHumanReviewedAsync(ProjectSnapshot snapshot, Guid op, CancellationToken token) =>
        RollbackCoreAsync(snapshot, op, null, true, true, token);

    private async Task<AgentExecutionReport> RollbackCoreAsync(ProjectSnapshot snapshot, Guid op, string? session, bool execute, bool human, CancellationToken token)
    {
        using var db = Open();
        var root = new ProjectRoot(snapshot.ProjectRoot);
        var required = OperationScope(db, op);
        if (execute && !human) Authorize(db, session, required);
        return await ProjectWriteCoordination.ExclusiveAsync(root, execute, async () =>
        {
            var fresh = await AnalyzeAsync(snapshot, token).ConfigureAwait(false);
            var files = InspectFiles(db, fresh, op);
            if (files.Count == 0) throw new InvalidDataException("找不到该操作的文件记录。");
            // 授权回滚只还原内容仍等于写后哈希的文件；人工回滚沿用既有判定，两者都不会二次处理已登记回滚的文件。
            var diagnostics = new List<Diagnostic>();
            var restored = new List<string>();
            try
            {
                foreach (var outcome in files.Where(f => execute && f.State == "applied"))
                {
                    token.ThrowIfCancellationRequested();
                    if (!human) Authorize(db, session, required);
                    ProjectWriteCoordination.CheckEditors(root);
                    using var query = db.CreateCommand();
                    query.CommandText = """
                        SELECT before,after_hash,EXISTS(SELECT 1 FROM created_file WHERE op=$op AND path=$path)
                        FROM file_intent WHERE op=$op AND path=$path
                        """;
                    query.Parameters.AddWithValue("$op", op.ToString("N"));
                    query.Parameters.AddWithValue("$path", outcome.File);
                    using var reader = query.ExecuteReader();
                    if (!reader.Read()) throw new InvalidDataException("缺少文件日志。");
                    var request = new AtomicWriteRequest(AllowedTarget(fresh, outcome.File), (byte[])reader[0], reader.GetString(1));
                    var created = reader.GetBoolean(2);
                    reader.Close();
                    if (created)
                    {
                        var backup = _files.ValidateProjectPath(request.Target.Root, request.Target.RelativePath + $".{op:N}.rls.bak");
                        if (backup.Value == null) throw new InvalidDataException("回滚备份位置无效。");
                        var moved = await _files.MoveAsync(new(request.Target, backup.Value, request.ExpectedSha256!),
                            new Progress<ToolOperationProgress>(), token).ConfigureAwait(false);
                        diagnostics.AddRange(moved.Diagnostics);
                        if (!moved.IsSuccess) continue;
                    }
                    else
                    {
                        var result = await _files.AtomicWriteAsync(request, new Progress<ToolOperationProgress>(), token).ConfigureAwait(false);
                        diagnostics.AddRange(result.Diagnostics);
                        if (!result.IsSuccess) continue;
                    }
                    query.CommandText = "UPDATE file_intent SET rolled_back=1 WHERE op=$op AND path=$path";
                    query.ExecuteNonQuery();
                    restored.Add(outcome.File);
                }
            }
            finally
            {
                // 对账已还原的文件，即使后续文件因取消或撤权未提交。
                if (execute && (restored.Count > 0 || files.Any(file => file.State == "rolled_back")))
                    MarkRolledBack(db, fresh, op, files, restored);
                if (restored.Count > 0)
                    AgentJob.AdvanceCheckpoint(AgentJob.RegistryForDirectory(_job.DirectoryPath), _job.Manifest.JobId);
            }
            var report = InspectFiles(db, fresh, op);
            return new AgentExecutionReport(op, report, diagnostics) { Applications = _job.Applications() };
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    /// 回滚后，本操作涉及的条目恢复为待审核并从账本退回待办，允许重新领取。
    /// 筛选条件：位于本次实际还原（rolled_back）的文件中，且应用记录确实由该操作写入（Operation 或审计记录一致），
    /// 因此同一文件中本次未改动、或属于后续操作的条目不受影响；人工校对与拒绝条目保持原状态。
    /// 只改写应用记录：回滚已实际写盘后不再复核会话，也不发起任何文件写入。
    /// </summary>
    private void MarkRolledBack(SqliteConnection db, ProjectSnapshot snapshot, Guid op, IReadOnlyList<AgentFileOutcome> report,
        IReadOnlyList<string> restoredFiles)
    {
        AgentApplications.Create(db);
        AgentApplications.CreateAudit(db);
        var records = new AgentApplications(db);
        var operation = op.ToString("N");
        // 还原前定位的本次涉及文件、还原后状态为 rolled_back 的文件取并集，覆盖还原过程中才收敛的文件。
        var files = restoredFiles.Concat(report.Where(file => file.State == "rolled_back").Select(file => file.File))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
            foreach (var key in KeysIn(snapshot, file)) restored.Add(key);
        var candidates = records.List().Where(entry => restored.Contains(entry.Key) &&
            entry.State is not (AgentApplicationState.Proofread or AgentApplicationState.Rejected)).ToArray();
        if (candidates.Length == 0) return;
        var written = WrittenBy(db, op);
        var reverted = new List<string>();
        foreach (var entry in candidates.Where(entry => written.Contains(entry.Key)))
        {
            records.Set(new AgentApplyCondition(entry.Key, entry.Original, entry.Baseline, TranslationIdentity.Hash(entry.Original),
                _job.Manifest.JobId, _job.Manifest.Language, entry.Revision), entry.Translation, "rollback", AgentApplicationState.Pending,
                $"操作 {op:N} 已回滚，可重新领取。");
            records.Audit(entry.Key, "rolled_back", operation);
            reverted.Add(entry.Key);
        }
        if (reverted.Count == 0) return;
        using var ledger = new AgentLedger(_job.DirectoryPath);
        ledger.Reopen(_job.Revisions().Where(row => reverted.Contains(row.Key)).Select(row => row.Revision));
    }

    /// <summary>
    /// 应用记录明确归属该操作的条目：记录中的操作编号为本次操作，或该条目的 applied/partial 审计详情就是本次操作。
    /// 随后被其他操作改写、或从未由本操作写入的条目不在其中，因此不会被回退。
    /// </summary>
    private static HashSet<string> WrittenBy(SqliteConnection db, Guid op)
    {
        var operation = op.ToString("N");
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in new AgentApplications(db).List())
        {
            if (string.Equals(entry.Operation, operation, StringComparison.OrdinalIgnoreCase)) written.Add(entry.Key);
        }
        using var audit = db.CreateCommand();
        audit.CommandText = "SELECT DISTINCT entry FROM application_audit WHERE action IN ('applied','partial') AND detail=$op";
        audit.Parameters.AddWithValue("$op", operation);
        using var reader = audit.ExecuteReader();
        while (reader.Read()) written.Add(reader.GetString(0));
        return written;
    }

    /// <summary>当前快照中任何定义位于该文件（相对游戏目录）的条目：对话条目与共享字符串共用同一位置推导。</summary>
    internal static IReadOnlyList<string> KeysIn(ProjectSnapshot snapshot, string relativePath) =>
        AgentSaveReconciliation.TargetPaths(snapshot)
            .Where(entry => entry.Value.Any(path => AgentSaveReconciliation.PathEquals(path, relativePath)))
            .Select(entry => entry.Key)
            .ToArray();
}
