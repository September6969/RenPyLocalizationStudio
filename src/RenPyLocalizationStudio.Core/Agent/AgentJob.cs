using System.Text;
using System.Text.Json;

namespace RenPyLocalizationStudio.Core.Agent;

public sealed record AgentChange(string Key, string Original, string Before, string After, string Reason, string Evidence);
public sealed record AgentReview(IReadOnlyList<AgentChange> Changes, IReadOnlyList<string> Errors);

public sealed class AgentJob
{
    /// <summary>
    /// 桌面、CLI、MCP 共用的任务登记根目录：缺省在用户本地应用数据，
    /// 可由环境变量 RLS_AGENT_REGISTRY 指向便携或测试目录。
    /// </summary>
    public static string DefaultRegistry => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RLS_AGENT_REGISTRY"))
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RenPyLocalizationStudio", "Agent", "jobs")
        : Path.GetFullPath(Environment.GetEnvironmentVariable("RLS_AGENT_REGISTRY")!);
    private readonly string _directory;
    private readonly Lazy<Dictionary<string, AgentPackage.TrustedTarget>> _targets;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProjectSnapshot, ILookup<string, TranslationReadEntry>> _indices = new();
    internal string DirectoryPath => _directory;
    public AgentManifest Manifest { get; }

    /// <summary>
    /// 任务绑定的项目根目录。旧任务登记只保存 game 目录：若目录名为 game 则取其父目录作为项目根。
    /// </summary>
    public string ProjectRoot
    {
        get
        {
            var path = File.Exists(Path.Combine(_directory, "project.json"))
                ? JsonSerializer.Deserialize<TrustedProject>(File.ReadAllText(Path.Combine(_directory, "project.json")), AgentPackage.Json)?.ProjectRoot
                : null;
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("任务登记缺少项目路径，请重新导出任务。");
            var full = Path.GetFullPath(path);
            return Path.GetFileName(full).Equals("game", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(full)! : full;
        }
    }

    private sealed record TrustedProject(string ProjectRoot);

    public AgentJob(string registry, Guid job)
    {
        _directory = Path.Combine(registry, job.ToString("N"));
        _targets = new(LoadTargets);
        Manifest = JsonSerializer.Deserialize<AgentManifest>(File.ReadAllText(Path.Combine(_directory, "manifest.json")), AgentPackage.Json)
            ?? throw new InvalidDataException("任务登记损坏。");
        // 协议向后兼容：接受既有 v1 任务包与当前 v2；更高版本说明任务由更新程序生成，拒绝读取以免误写。
        if (Manifest.JobId != job || Manifest.SchemaVersion is < 1 or > AgentPackage.SchemaVersion)
            throw new InvalidDataException("任务协议或标识不匹配；请用当前版本的 RenPy Localization Studio 重新导出任务。");
    }

    /// <summary>由任务登记目录（registry &lt;job&gt;）反推注册表根目录，用于在提交前重新加载任务登记。</summary>
    public static string RegistryForDirectory(string directory) => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory))
        ?? throw new InvalidDataException("任务登记目录无效。");

    private Dictionary<string, AgentPackage.TrustedTarget> LoadTargets() =>
        File.ReadLines(Path.Combine(_directory, "targets.jsonl")).Select(line =>
            JsonSerializer.Deserialize<AgentPackage.TrustedTarget>(line, AgentPackage.Json) ?? throw new InvalidDataException("任务基线损坏。"))
            .ToDictionary(entry => entry.Target.Key, StringComparer.Ordinal);

    public AgentReview Review(ProjectSnapshot snapshot, string resultPath, bool submit, CancellationToken token)
    {
        using var stream = new FileStream(resultPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Review(snapshot, stream, submit, token);
    }

    public AgentReview Review(ProjectSnapshot snapshot, Stream stream, bool submit, CancellationToken token)
        => ValidateRows(snapshot, ReadResults(stream), submit, token);

    internal AgentReview ImportValidRows(ProjectSnapshot snapshot, IReadOnlyList<AgentResult> rows, CancellationToken token) =>
        ValidateRows(snapshot, rows, true, token, allowPartial: true);

    private static IEnumerable<AgentResult> ReadResults(Stream stream)
    {
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("单次提交上限为 8 MiB，请分批提交。");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false, leaveOpen: true);
        var count = 0;
        while (reader.ReadLine() is { } line)
        {
            if (++count > 100_000 || line.Length > 128 * 1024) throw new InvalidDataException("结果行数或单行长度超限。");
            yield return JsonSerializer.Deserialize<AgentResult>(line.TrimStart('\uFEFF'), AgentPackage.Json)
                ?? throw new InvalidDataException($"第 {count} 行无效。");
        }
    }

    private AgentReview ValidateRows(ProjectSnapshot snapshot, IEnumerable<AgentResult> incoming, bool submit, CancellationToken token,
        HashSet<string>? committed = null, bool allowPartial = false)
    {
        if (AgentPackage.ProjectId(snapshot) != Manifest.ProjectId || snapshot.Language != Manifest.Language)
            throw new InvalidDataException("项目或目标语言不匹配。");
        var sources = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(_directory, "sources.json")), AgentPackage.Json)
            ?? throw new InvalidDataException("任务源码基线损坏。");
        if (sources.Count != snapshot.Sources.Count || snapshot.Sources.Any(source => sources.GetValueOrDefault(source.RelativePath) != source.File.Sha256))
            throw new InvalidDataException("任务创建后项目源码已变化，请重新导出任务。");
        var targets = _targets.Value;
        var current = _indices.GetValue(snapshot, project => TranslationReadSnapshot.Capture(project).ToLookup(TranslationIdentity.Key, StringComparer.Ordinal));
        var changes = new List<AgentChange>();
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var accepted = new List<AgentResult>();
        var lineNumber = 0;
        foreach (var result in incoming)
        {
            lineNumber++;
            token.ThrowIfCancellationRequested();
            if (result.JobId != Manifest.JobId || result.Language != Manifest.Language || string.IsNullOrWhiteSpace(result.Key) ||
                !targets.TryGetValue(result.Key, out var entry) || result.Batch != entry.Batch || !seen.Add(result.Key))
            {
                errors.Add($"第 {lineNumber} 行的任务、语言、批次或条目标识无效或重复。");
                continue;
            }
            var rows = current[result.Key].Take(2).Select(row => row with
            {
                Translation = row.Shared?.Translation ?? row.Unit!.TranslationText,
                Conflict = row.Shared?.HasConflict == true
            }).ToArray();
            if (committed is not null && rows.Length == 1 && rows[0].Original == entry.Target.Original)
            {
                var row = rows[0];
                IEnumerable<TranslationUnit> definitions = row.Shared is { } shared ? shared.Definitions : [row.Unit!];
                var states = definitions.Select(unit => (Current: unit.TranslationText,
                    Applied: unit.TranslationText == result.Translation && committed.Contains(unit.FilePath))).ToArray();
                if (states.Length > 0 && states.All(state => state.Applied)) continue;
                if (row.Shared is not null && states.Any(state => state.Applied) &&
                    states.All(state => state.Applied || state.Current == entry.Target.Baseline))
                    rows[0] = row with { Conflict = false, Translation = entry.Target.Baseline };
                // 未落盘但已登记（待审核/已接受/已回滚，回滚已恢复原基线）：按登记的译文复核。
                else if (row.Shared is null && row.Translation == entry.Target.Baseline && committed.Contains(row.Unit!.FilePath))
                    rows[0] = row with { Translation = result.Translation };
            }
            if (rows.Length != 1 || !rows[0].Writable || rows[0].Conflict || rows[0].Raw ||
                rows[0].Original != entry.Target.Original || rows[0].Translation != entry.Target.Baseline ||
                string.IsNullOrWhiteSpace(result.Translation) || string.IsNullOrWhiteSpace(result.Reason))
            {
                errors.Add($"{result.Key}：条目基线已变化、不可编辑或缺少译文与理由。");
                continue;
            }
            var proposal = TranslationEditPlanner.Proposal(rows[0], result.Translation, result.Reason);
            if (!proposal.CanApply)
            {
                errors.Add($"{result.Key}：{proposal.SkipReason}");
                continue;
            }
            changes.Add(new(result.Key, entry.Target.Original, entry.Target.Baseline, result.Translation, result.Reason, entry.Target.Location));
            accepted.Add(result);
        }
        if (lineNumber == 0) errors.Add("提交文件为空。");
        if (submit && accepted.Count > 0 && (allowPartial || errors.Count == 0))
        {
            using (var ledger = new AgentLedger(_directory))
                ledger.Submit(accepted, token);
            // 事务已结束：立即登记待审核，提交后统计即有 Pending 与待审核。
            RegisterApplications(snapshot, accepted.Select(result => result.Key).ToArray());
        }
        return new(changes, errors);
    }

    public IReadOnlyList<AgentRevision> Revisions(bool history = false)
    {
        using var ledger = new AgentLedger(_directory);
        return ledger.Current(history);
    }

    /// <summary>任务登记目录（内部测试与诊断使用）。</summary>
    internal string RegistryDirectory => _directory;

    /// <summary>可信目标基线（任务创建时的原文、译文基线、批次与出处）。</summary>
    internal IReadOnlyDictionary<string, AgentPackage.TrustedTarget> TrustedTargets => _targets.Value;

    /// <summary>条目是否属于本任务的受信基线。</summary>
    public bool IsTrustedTarget(string key) => _targets.Value.ContainsKey(key);

    /// <summary>条目所属批次（领取与进度统计共用）。</summary>
    public int? BatchOf(string key) => _targets.Value.TryGetValue(key, out var target) ? target.Batch : null;

    /// <summary>
    /// 依据磁盘当前状态重算本任务目标：基线已变（他人已填、原文变化、不再可写）的条目标为失效，以免再次应用覆盖。
    /// 不写账本修订，只更新应用记录。
    /// </summary>
    public int InvalidateStale(ProjectSnapshot snapshot)
    {
        if (Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || Manifest.Language != snapshot.Language)
            throw new InvalidDataException("任务项目或语言不符。");
        var rows = TranslationReadSnapshot.Capture(snapshot).ToLookup(TranslationIdentity.Key, StringComparer.Ordinal);
        var existing = Applications();
        var stale = new List<string>();
        foreach (var entry in existing.Where(entry => entry.State is AgentApplicationState.Pending or AgentApplicationState.Accepted or AgentApplicationState.Conflict or AgentApplicationState.Invalidated))
        {
            if (!_targets.Value.TryGetValue(entry.Key, out var trusted)) { stale.Add(entry.Key); continue; }
            var candidates = rows[entry.Key].Take(2).ToArray();
            var current = candidates.Length == 1 ? candidates[0].Shared?.Translation ?? candidates[0].Unit!.TranslationText : null;
            if (candidates.Length != 1 || !candidates[0].Writable || candidates[0].Conflict || candidates[0].Original != trusted.Target.Original ||
                (current != trusted.Target.Baseline && current != entry.Translation)) stale.Add(entry.Key);
        }
        InvalidateApplications(snapshot.Language, stale);
        return stale.Count;
    }

    /// <summary>
    /// 任务进度的唯一统计入口：GUI、CLI、MCP 共用。与项目覆盖率无关，按目标条目分别计数。
    /// </summary>
    public AgentTaskProgress Progress()
    {
        using var ledger = new AgentLedger(_directory);
        return AgentTaskStats.Compute(this, ledger.Leases(), DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<AgentLeaseInfo> Leases()
    {
        using var ledger = new AgentLedger(_directory);
        return ledger.Leases().Select(row => new AgentLeaseInfo(row.Batch, row.Worker, row.Expires)).ToArray();
    }

    /// <summary>
    /// 任一外部写入（CLI 应用、CLI 回滚、补丁应用）后推进的修订号。
    /// 桌面据此判断当前内存基线与磁盘不一致，提示重新加载，避免后续保存覆盖外部结果。
    /// </summary>
    public long WriteCheckpoint()
    {
        using var db = new AgentExecution(this).Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT MAX(seq) FROM write_epoch";
        try
        {
            return command.ExecuteScalar() is long value ? value : 0;
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { return 0; }
    }

    /// <summary>在本任务登记中记录一次外部写入完成（递增修订号）。</summary>
    public static void AdvanceCheckpoint(string registry, Guid job)
    {
        var directory = Path.Combine(registry, job.ToString("N"));
        if (!File.Exists(Path.Combine(directory, "manifest.json"))) return;
        try
        {
            using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "ledger.db"),
                Pooling = false,
                DefaultTimeout = 10
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS write_epoch(seq INTEGER PRIMARY KEY AUTOINCREMENT, time TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, reason TEXT NOT NULL);
                INSERT INTO write_epoch(reason) VALUES($reason);
                """;
            command.Parameters.AddWithValue("$reason", "external");
            command.ExecuteNonQuery();
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // 并发占用只影响提示时机：下一次桌面保存仍会用文件哈希发现外部修改，因此不阻断已完成的外部写入。
        }
    }

    /// <summary>
    /// 把提交的修订登记为应用生命周期中的待审核条目，并附带应用条件（任务、语言、原文哈希与译文基线）。
    /// 同一修订重复登记保持幂等；已应用、部分应用与人工校对的条目不会被改回待审核。
    /// 回滚后修订存储标签为 retry 的条目只重新登记为待审核，可再次领取，但不改写修订标签。
    /// </summary>
    public int RegisterApplications(ProjectSnapshot snapshot) => RegisterApplications(snapshot, null);

    private int RegisterApplications(ProjectSnapshot snapshot, IReadOnlyCollection<string>? keys)
    {
        using var ledger = new AgentLedger(_directory);
        var revisions = ledger.Current(keys: keys);
        using var db = new AgentExecution(this).Open();
        AgentApplications.Create(db);
        AgentApplications.CreateAudit(db);
        var records = new AgentApplications(db);
        var added = 0;
        using var transaction = db.BeginTransaction();
        var recordsByKey = records.List(keys: keys).ToDictionary(entry => entry.Key, StringComparer.Ordinal);
        foreach (var revision in revisions)
        {
            if (!_targets.Value.TryGetValue(revision.Key, out var trusted)) continue;
            var condition = new AgentApplyCondition(revision.Key, trusted.Target.Original, trusted.Target.Baseline,
                trusted.Target.OriginalHash, Manifest.JobId, Manifest.Language, revision.Revision);
            switch (revision.State)
            {
                case "submitted":
                case "conflict":
                    // 当前修订没有变化时，保留已审核或已应用的状态。
                    if (recordsByKey.TryGetValue(revision.Key, out var current) && current.Revision == revision.Revision)
                        continue;
                    records.Set(condition, revision.Translation, "submitted", AgentApplicationState.Pending);
                    added++;
                    break;
                case "retry":
                    // 回滚后重领：只把已回滚（仍在应用记录中）的条目重新登记为已提交，不改写修订存储中的标签。
                    if (!recordsByKey.TryGetValue(revision.Key, out var rolled) || rolled.State != AgentApplicationState.RolledBack) continue;
                    records.Set(condition, revision.Translation, "submitted", AgentApplicationState.Pending);
                    added++;
                    break;
            }
        }
        transaction.Commit();
        return added;
    }

    /// <summary>
    /// 统一变更集查询：译文修订（按应用状态）、补丁/额外字符串/Replace 提案（按提案/应用状态）合并为一个列表。
    /// CLI 与 MCP 使用同一实现，按 State 过滤；筛选不改变持久状态。
    /// </summary>
    public IReadOnlyList<AgentChangeItem> Changes(string? state = null)
    {
        var revisions = Revisions().ToDictionary(row => row.Revision);
        var applications = Applications().Select(entry => new AgentChangeItem(entry.Key, "Translation",
            revisions.GetValueOrDefault(entry.Revision)?.Reason ?? "", entry.Source,
            TranslationIdentity.Hash(entry.Original), entry.State.ToString(), entry.Operation)
        {
            Job = Manifest.JobId,
            Before = entry.Baseline,
            After = entry.Translation,
            Evidence = _targets.Value.GetValueOrDefault(entry.Key)?.Target.Location
        }).ToList();
        applications.AddRange(new AgentExecution(this).ChangeItems());
        var memory = new AgentMemory(RegistryForDirectory(_directory), Manifest.ProjectId, Manifest.Language).List();
        var values = memory.ToDictionary(item => item.Revision, item => item.Proposal.Value);
        applications.AddRange(memory.Where(item => item.Job == Manifest.JobId).Select(item =>
            new AgentChangeItem($"memory:{item.Revision}", item.Proposal.Kind.ToString(), item.Proposal.Reason, "memory",
                item.Proposal.BaseRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                item.Current ? "applied" : item.Confirmed ? "superseded" : "proposed", null)
            {
                Job = item.Job,
                Before = values.GetValueOrDefault(item.Proposal.BaseRevision),
                After = item.Proposal.Value,
                Evidence = $"{item.Proposal.SourcePath}:{item.Proposal.SourceLine}"
            }));
        return state is null ? applications : applications.Where(item => item.State.Equals(state, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public IReadOnlyList<AgentApplicationEntry> Applications(AgentApplicationState? state = null)
    {
        using var db = new AgentExecution(this).Open();
        AgentApplications.Create(db);
        return new AgentApplications(db).List(state);
    }

    /// <summary>人工校对标记：用户在工作区改写并确认后调用；不会把未写出文件的条目当作已校对。</summary>
    public void MarkProofread(IEnumerable<string> keys, string note = "人工校对")
    {
        using var db = new AgentExecution(this).Open();
        AgentApplications.Create(db);
        AgentApplications.CreateAudit(db);
        var records = new AgentApplications(db);
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            records.MarkProofread([key]);
            records.Audit(key, "proofread", note);
        }
    }

    internal void RecordApplicationOutcome(string key, AgentApplicationEntry entry, AgentApplicationState state, string action, string source, string? detail, Guid? operation = null)
        => RecordApplicationOutcomes([(entry, state, action, detail)], source, operation);

    internal void RecordApplicationOutcomes(IReadOnlyList<(AgentApplicationEntry Entry, AgentApplicationState State, string Action, string? Detail)> outcomes,
        string source, Guid? operation = null)
    {
        if (outcomes.Count == 0) return;
        using var db = new AgentExecution(this).Open();
        AgentApplications.Create(db);
        AgentApplications.CreateAudit(db);
        var records = new AgentApplications(db);
        using var transaction = db.BeginTransaction();
        foreach (var (entry, state, action, detail) in outcomes)
        {
            records.Set(new AgentApplyCondition(entry.Key, entry.Original, entry.Baseline, TranslationIdentity.Hash(entry.Original), Manifest.JobId,
                Manifest.Language, entry.Revision), entry.Translation, source, state, detail, operation?.ToString("N"));
            records.Audit(entry.Key, action, detail ?? source);
        }
        transaction.Commit();
    }

    internal void InvalidateApplications(string language, IEnumerable<string> keys)
    {
        var entries = keys.Distinct(StringComparer.Ordinal).ToArray();
        if (entries.Length == 0) return;
        using var db = new AgentExecution(this).Open();
        AgentApplications.Create(db);
        var records = new AgentApplications(db);
        const string reason = "项目重新分析后未随本次保存写入，需重新预览再应用。";
        foreach (var entry in entries)
        {
            if (records.List().FirstOrDefault(row => row.Key == entry) is not { } current) continue;
            records.Set(new AgentApplyCondition(entry, current.Original, current.Baseline, TranslationIdentity.Hash(current.Original), Manifest.JobId,
                language, current.Revision), current.Translation, current.Source, AgentApplicationState.Invalidated, reason);
            records.Audit(entry, "invalidated", reason);
        }
    }

    /// <summary>GUI 接受人工选定的修订：记为已接受待保存；随后由保存结果推进到已应用或失败。</summary>
    public void AcceptApplications(ProjectSnapshot snapshot, IEnumerable<string> keys, string source)
    {
        var selected = keys.Distinct(StringComparer.Ordinal).ToArray();
        RegisterApplications(snapshot, selected);
        using var db = new AgentExecution(this).Open();
        var records = new AgentApplications(db);
        var entries = records.List(keys: selected).ToDictionary(entry => entry.Key, StringComparer.Ordinal);
        using var transaction = db.BeginTransaction();
        var accepted = new List<string>();
        foreach (var key in selected)
        {
            if (!entries.TryGetValue(key, out var entry) || !_targets.Value.TryGetValue(key, out var trusted)) continue;
            if (entry.State is AgentApplicationState.Applied or AgentApplicationState.Partial or AgentApplicationState.Proofread)
            {
                records.Audit(key, "accept", $"已有应用记录：{AgentApplicationText.Describe(entry.State)}");
                continue;
            }
            records.Set(new AgentApplyCondition(key, trusted.Target.Original, trusted.Target.Baseline, trusted.Target.OriginalHash,
                Manifest.JobId, Manifest.Language, entry.Revision), entry.Translation, source, AgentApplicationState.Accepted);
            records.Audit(key, "accept", source);
            accepted.Add(key);
        }
        if (accepted.Count > 0) records.Audit(string.Join(",", accepted), "accept", source);
        transaction.Commit();
    }

    public AgentReview PreviewSubmitted(ProjectSnapshot snapshot, CancellationToken token)
    {
        RegisterApplications(snapshot);
        var current = Revisions().Where(row => row.State == "submitted").ToArray();
        if (current.Length == 0) return new([], []);
        var incoming = current.Select(row => new AgentResult(Manifest.JobId, Manifest.Language, row.Batch,
            row.Key, row.Translation, row.Reason));
        return ValidateRows(snapshot, incoming, false, token, new AgentExecution(this).CommittedDocuments(snapshot));
    }

    public void Decide(string key, long selectedRevision, long expectedCurrent, bool accept)
    {
        using (var ledger = new AgentLedger(_directory))
            ledger.Decide(key, selectedRevision, expectedCurrent, accept);
        var state = Applications().SingleOrDefault(entry => entry.Key == key);
        if (state is null) return;
        RecordApplicationOutcome(key, state,
            accept ? AgentApplicationState.Pending : AgentApplicationState.Rejected, accept ? "accepted-revision" : "rejected", "desktop",
            accept ? "总览页选择了其他修订，等待重新预览。" : "总览页拒绝了该修订。");
    }

    public void Retry(string key, long revision)
    {
        using (var ledger = new AgentLedger(_directory))
            ledger.Retry(key, revision);
        var state = Applications().SingleOrDefault(entry => entry.Key == key);
        if (state is null) return;
        RecordApplicationOutcome(key, state, AgentApplicationState.Pending, "retry", "desktop", "已退回待办，等待新的译文。");
    }

    public IReadOnlySet<string> ChangedKeys(ProjectSnapshot snapshot, CancellationToken token)
    {
        if (Manifest.Language != snapshot.Language || Manifest.ProjectId != AgentPackage.ProjectId(snapshot))
            throw new InvalidDataException("增量基准来自其他项目或语言。");
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(_directory, "sources.json")), AgentPackage.Json)!;
        var changed = snapshot.Sources.Where(file => files.GetValueOrDefault(file.RelativePath) != file.File.Sha256)
            .Select(file => file.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in AgentContext.Batches(snapshot, 6000, true, token).SelectMany(batch => batch.Targets))
            if (!_targets.Value.TryGetValue(target.Key, out var old) || old.Target.Baseline != target.Baseline ||
                old.Target.Original != target.Original || old.Target.Group != target.Group || !target.References.SequenceEqual(old.Target.References) ||
                target.References.Any(reference => changed.Contains(reference.Path))) keys.Add(target.Key);
        return keys;
    }

    /// <summary>
    /// 任务领取状态。已实际接受（GUI 已接受、CLI 已应用、人工校对）的条目不再重复领取；
    /// 待审核、冲突、失效、拒绝、重试与回滚后的条目仍可重新领取。
    /// </summary>
    public object Status(bool nextOnly, string? worker = null)
    {
        var ledger = Revisions();
        var states = Applications().ToDictionary(entry => entry.Key, entry => entry.State, StringComparer.Ordinal);
        // 已提交的修订交给审阅流程处理；明确退回、失效或回滚的目标重新开放领取。
        var completed = ledger.Where(row => states.GetValueOrDefault(row.Key) is AgentApplicationState.Applied or AgentApplicationState.Proofread ||
            row.State is "submitted" or "conflict" &&
            states.GetValueOrDefault(row.Key) is not (AgentApplicationState.Rejected or AgentApplicationState.Invalidated or AgentApplicationState.RolledBack))
            .Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        var pending = _targets.Value.Values.Where(entry => !completed.Contains(entry.Target.Key)).OrderBy(entry => entry.Batch);
        var next = pending.FirstOrDefault()?.Batch;
        if (nextOnly && worker != null)
        {
            using var claims = new AgentLedger(_directory);
            next = claims.Claim(pending.Select(entry => entry.Batch), worker);
        }
        var progress = Progress();
        return nextOnly
            ? new { Manifest.JobId, batch = next, targets = pending.Where(entry => entry.Batch == next).Select(entry => entry.Target), progress }
            : new { Manifest.JobId, Manifest.TargetCount, submitted = completed.Count, remaining = Manifest.TargetCount - completed.Count, next, progress };
    }
}
