using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.Core.Agent;

public enum AgentMode { ReadOnly, SemiAutomatic, Autonomous }
[Flags]
public enum AgentWriteScope { Translation = 1, ExtraStrings = 2, Replace = 4, StandardPatch = 8 }
public sealed record AgentFileOutcome(string File, string State);
public sealed record AgentExecutionReport(Guid Operation, IReadOnlyList<AgentFileOutcome> Files, IReadOnlyList<Diagnostic> Diagnostics);

public sealed partial class AgentExecution
{
    private readonly AgentJob _job;
    private readonly FileSystemService _files = new();

    public AgentExecution(AgentJob job) => _job = job;

    private SqliteConnection Open()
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
        query.CommandText = "SELECT path,after_hash FROM file_intent WHERE rolled_back=0";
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
        using var db = Open();
        Authorize(db, session);
        var root = new ProjectRoot(snapshot.ProjectRoot);
        return await ProjectWriteCoordination.ExclusiveAsync(root, true, async () =>
        {
            var fresh = await AnalyzeAsync(snapshot, token).ConfigureAwait(false);
            var review = _job.PreviewSubmitted(fresh, token);
            if (review.Errors.Count > 0) throw new InvalidDataException(string.Join("\n", review.Errors.Take(20)));
            var rows = TranslationReadSnapshot.Capture(fresh).ToDictionary(TranslationIdentity.Key, StringComparer.Ordinal);
            foreach (var change in review.Changes)
            {
                var row = rows[change.Key];
                if (row.Shared != null) row.Shared.Unify(change.After);
                else { row.Unit!.TranslationText = change.After; row.Unit.IsDirty = true; }
            }
            var op = Guid.NewGuid();
            var writer = new ProjectWriter(_files)
            {
                BeforeCommit = request =>
                {
                    token.ThrowIfCancellationRequested();
                    Authorize(db, session);
                    ProjectWriteCoordination.CheckEditors(root);
                    RecordIntent(db, fresh, op, request);
                }
            };
            var result = await writer.ExecuteAsync(new(fresh, false, false), new Progress<ToolOperationProgress>(), token).ConfigureAwait(false);
            return new AgentExecutionReport(op, InspectFiles(db, fresh, op), result.Diagnostics);
        }, token).ConfigureAwait(false);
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

    private static void RecordIntent(SqliteConnection db, ProjectSnapshot snapshot, Guid op, AtomicWriteRequest request)
    {
        var path = Path.GetRelativePath(snapshot.GameDirectory, request.Target.FullPath);
        var safe = AllowedTarget(snapshot, path);
        var exists = File.Exists(safe.FullPath);
        if (exists == request.RequireTargetMissing) throw new IOException("文件存在状态已变化。");
        var before = exists ? File.ReadAllBytes(safe.FullPath) : [];
        var hash = Convert.ToHexString(SHA256.HashData(before));
        if (exists && !string.Equals(hash, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase)) throw new IOException("文件基线已变化。");
        using var insert = db.CreateCommand();
        insert.CommandText = "INSERT INTO file_intent(op,path,before,before_hash,after_hash) VALUES($op,$path,$before,$old,$new)";
        insert.Parameters.AddWithValue("$op", op.ToString("N"));
        insert.Parameters.AddWithValue("$path", path);
        insert.Parameters.AddWithValue("$before", before);
        insert.Parameters.AddWithValue("$old", hash);
        insert.Parameters.AddWithValue("$new", Convert.ToHexString(SHA256.HashData(request.Content)));
        using var transaction = db.BeginTransaction();
        insert.Transaction = transaction;
        insert.ExecuteNonQuery();
        if (!exists)
        {
            insert.CommandText = "INSERT INTO created_file VALUES($op,$path)";
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static ValidatedProjectPath AllowedTarget(ProjectSnapshot snapshot, string path)
    {
        var safe = new FileSystemService().ValidateProjectPath(new(snapshot.GameDirectory), path);
        if (safe.Value is not { } target || !path.Replace('\\', '/').StartsWith("tl/" + snapshot.Language + "/", StringComparison.OrdinalIgnoreCase) ||
            !path.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase) ||
            !(path.Replace('\\', '/').Equals($"tl/{snapshot.Language}/zzz.rpy", StringComparison.OrdinalIgnoreCase) || snapshot.TlDocuments.Any(doc =>
                doc.File.FullPath.Equals(target.FullPath, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("写入路径不属于当前任务的 TL 文档。");
        ProjectWriteCoordination.CheckWritePath(target.FullPath);
        return target;
    }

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
            var wasOriginal = reader.GetBoolean(4) ? hash is null : hash == reader.GetString(1);
            var state = wasOriginal ? reader.GetInt32(3) == 1 ? "rolled_back" : "original"
                : hash == reader.GetString(2) ? "applied" : "conflict";
            files.Add(new(path, state));
        }
        return files;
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
            var diagnostics = new List<Diagnostic>();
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
            }
            return new AgentExecutionReport(op, InspectFiles(db, fresh, op), diagnostics);
        }, token).ConfigureAwait(false);
    }
}
