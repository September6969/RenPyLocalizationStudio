using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.Core.Agent;

public sealed record AgentPatchChange(string Id, AgentPatchInput Proposal, ManagedPatchPreview Preview);

/// <summary>
/// 统一变更集条目：译文修订与补丁/额外字符串/Replace 提案用同一形状描述。
/// Kind 为 module 类型或 Translation；State 为 proposed/applied；Operation 为实际写入操作编号。
/// </summary>
public sealed record AgentChangeItem(string Id, string Kind, string Reason, string Source, string? Baseline,
    string State, string? Operation, AgentPatchInput? Proposal = null)
{
    public string? Before { get; init; }
    public string? After { get; init; }
    public string? Evidence { get; init; }
    public string Risk { get; init; } = "普通";
    public Guid Job { get; init; }
}
public sealed partial class AgentExecution
{
    private static AgentWriteScope PatchScope(PatchModuleKind kind) => kind switch
    {
        PatchModuleKind.ReplacementRules => AgentWriteScope.Replace,
        PatchModuleKind.ExtraStrings => AgentWriteScope.ExtraStrings,
        PatchModuleKind.CustomCode => 0,
        _ => AgentWriteScope.StandardPatch
    };

    private static AgentWriteScope OperationScope(SqliteConnection db, Guid op)
    {
        using var query = db.CreateCommand();
        query.CommandText = "SELECT scope FROM patch_operation WHERE op=$op";
        query.Parameters.AddWithValue("$op", op.ToString("N"));
        return query.ExecuteScalar() is long stored ? (AgentWriteScope)stored : AgentWriteScope.Translation;
    }

    public async Task<AgentPatchChange> ProposePatchAsync(ProjectSnapshot snapshot, AgentPatchInput proposal, CancellationToken token)
    {
        var fresh = await AnalyzeAsync(snapshot, token).ConfigureAwait(false);
        var tools = new AgentProjectTools();
        if (proposal.Kind == PatchModuleKind.ExtraStrings)
        {
            var additions = AgentProjectTools.ExtraOperations(proposal).Where(entry => entry.Operation == AgentExtraOperation.Add).Select(entry => entry.Old).ToArray();
            if (additions.Length > 0)
            {
                var scan = await tools.ExtraAsync(fresh, token).ConfigureAwait(false);
                var candidates = scan.Candidates.GroupBy(candidate => candidate.Text, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
                // 官方 TL 的空译文是首选回填位置：同一原文在受管区块中已有条目（Update/Remove 的预期基线）仍可维护，
                // 但新增必须回到翻译任务；有效译文或受管区块已有条目则拒绝重复定义。
                var empty = candidates.Where(pair => pair.Value.Any(candidate => candidate.EmptyNative)).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
                var managed = tools.ReadExtraStrings(fresh).Entries.Select(entry => entry.Old).ToHashSet(StringComparer.Ordinal);
                var emptyNative = additions.Where(key => empty.Contains(key) && !managed.Contains(key)).ToArray();
                if (emptyNative.Length > 0)
                    throw new InvalidDataException($"官方 TL 已存在空译文，请优先在翻译任务中回填：{string.Join("、", emptyNative.Take(5))}。");
                var translated = additions.Where(key => candidates.TryGetValue(key, out var found) && found.All(candidate => candidate.AlreadyTranslated)).ToArray();
                if (translated.Length > 0)
                    throw new InvalidDataException($"官方 TL 已有有效译文，不应再写额外字符串：{string.Join("、", translated.Take(5))}。");
                if (additions.Any(key => !candidates.ContainsKey(key)))
                    throw new InvalidDataException("额外字符串缺少当前源码候选证据或已有 TL 译文。");
            }
        }
        var preview = await tools.PatchAsync(fresh, proposal, token).ConfigureAwait(false);
        if (!preview.IsSuccess || preview.Value is not { } diff) throw new InvalidDataException(string.Join("\n", preview.Diagnostics.Select(d => d.Message)));
        var payload = JsonSerializer.Serialize(proposal, AgentPackage.Json);
        var after = TranslationIdentity.Hash(diff.UpdatedText);
        var id = TranslationIdentity.Hash(JsonSerializer.Serialize(new { payload, diff.OriginalSha256, after }));
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO patch_proposal(id,payload,before_hash,after_hash) VALUES($id,$p,$b,$a)";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$p", payload);
        command.Parameters.AddWithValue("$b", (object?)diff.OriginalSha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$a", after);
        command.ExecuteNonQuery();
        return new(id, proposal, diff);
    }

    /// <summary>待审核的统一变更集：每个提案附带类型、理由与相对生成时的状态（可应用/已过期/已应用）。</summary>
    public IReadOnlyList<AgentChangeItem> ChangeItems()
    {
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT id,payload,before_hash FROM patch_proposal ORDER BY rowid";
        using var reader = query.ExecuteReader();
        var rows = new List<(string Id, string Payload, string? Before)>();
        while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        reader.Close();
        var items = new List<AgentChangeItem>();
        foreach (var (id, payload, before) in rows)
        {
            var proposal = JsonSerializer.Deserialize<AgentPatchInput>(payload, AgentPackage.Json)!;
            using var applied = db.CreateCommand();
            applied.CommandText = "SELECT op FROM patch_operation WHERE proposal=$id";
            applied.Parameters.AddWithValue("$id", id);
            var operation = applied.ExecuteScalar() as string;
            items.Add(new AgentChangeItem(id, proposal.Kind.ToString(), proposal.Reason, "patch_proposal", before,
                operation is null ? "proposed" : "applied", operation, proposal)
            {
                Job = _job.Manifest.JobId,
                Risk = proposal.Kind == PatchModuleKind.CustomCode ? "须人工确认" : "补丁",
                Evidence = proposal.Evidence is { Count: > 0 } evidence
                    ? string.Join(", ", evidence.Select(item => $"{item.Path}:{item.Line}")) : null
            });
        }
        return items;
    }

    public IReadOnlyList<string> PatchIds()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id FROM patch_proposal ORDER BY rowid";
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    public async Task<AgentPatchChange> PreviewPatchAsync(ProjectSnapshot snapshot, string id, CancellationToken token)
    {
        if (_job.Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || snapshot.Language != _job.Manifest.Language)
            throw new InvalidDataException("任务项目或语言不符。");
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT payload,before_hash,after_hash FROM patch_proposal WHERE id=$id";
        query.Parameters.AddWithValue("$id", id);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("找不到补丁提案。");
        var proposal = JsonSerializer.Deserialize<AgentPatchInput>(reader.GetString(0), AgentPackage.Json)!;
        var before = reader.IsDBNull(1) ? null : reader.GetString(1);
        var after = reader.GetString(2);
        var preview = await new AgentProjectTools().PatchAsync(snapshot, proposal, token).ConfigureAwait(false);
        if (!preview.IsSuccess || preview.Value is not { } diff || diff.OriginalSha256 != before || TranslationIdentity.Hash(diff.UpdatedText) != after)
            throw new InvalidDataException("补丁已变化，请生成新的提案并复核差异。");
        return new(id, proposal, diff);
    }

    /// <summary>用当前项目重新生成明确待审阅的提案，旧预览及其审批历史保留。</summary>
    public Task<AgentPatchChange> RefreshPatchProposalAsync(ProjectSnapshot snapshot, string id, CancellationToken token)
    {
        using var db = Open();
        return ProposePatchAsync(snapshot, ReadPatchProposal(db, id), token);
    }

    public Task<AgentExecutionReport> ApplyPatchAsync(ProjectSnapshot snapshot, string id, string? session, CancellationToken token) =>
        ApplyPatchCoreAsync(snapshot, id, session, false, token);

    /// <summary>读取当前额外字符串受管文件的真实状态（不存在、条目与诊断）。三个入口共用这一读取。</summary>
    public ExtraStringsState ExtraState(ProjectSnapshot snapshot)
    {
        if (_job.Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || snapshot.Language != _job.Manifest.Language)
            throw new InvalidDataException("任务项目或语言不符。");
        return new AgentProjectTools().ReadExtraStrings(snapshot);
    }

    /// <summary>按结构化条目增量登记额外字符串提案；Apply 与 Propose 使用相同的合并与基线规则。</summary>
    public Task<AgentPatchChange> ProposeExtraStringsAsync(ProjectSnapshot snapshot, IReadOnlyList<AgentExtraEntry> entries,
        string reason, bool replaceAll, IReadOnlyList<string>? scope, CancellationToken token)
    {
        if (entries is null || entries.Count == 0) throw new InvalidDataException("额外字符串提案缺少条目。");
        if (replaceAll && (scope is null || scope.Count == 0)) throw new InvalidDataException("替换全部必须给出明确范围。");
        var proposal = new AgentPatchInput(PatchModuleKind.ExtraStrings, null, null, null, reason)
        { Entry = entries.ToArray(), ReplaceAll = replaceAll, ReplaceScope = scope?.ToArray() };
        return ProposePatchAsync(snapshot, proposal, token);
    }

    public Task<AgentExecutionReport> ApplyHumanReviewedPatchAsync(ProjectSnapshot snapshot, string reviewedId, CancellationToken token) =>
        ApplyPatchCoreAsync(snapshot, reviewedId, null, true, token);

    private async Task<AgentExecutionReport> ApplyPatchCoreAsync(ProjectSnapshot snapshot, string id, string? session, bool human, CancellationToken token)
    {
        var root = new ProjectRoot(snapshot.ProjectRoot);
        using var db = Open();
        return await ProjectWriteCoordination.ExclusiveAsync(root, true, async () =>
        {
            var fresh = await AnalyzeAsync(snapshot, token).ConfigureAwait(false);
            var tools = new AgentProjectTools();
            // 同一提案若已落盘，重新分析后的旧基线必然与其生成时不同：先在 Preview 之前读取原操作与写入范围，授权后按写后内容判定能否复用。
            var applied = TryFindAppliedPatch(db, id, out var existing, out var appliedScope) ? existing : Guid.Empty;
            if (!human)
            {
                // 非人工入口始终复核授权：已落盘时按原操作范围（自定义代码为 0，仍需人工），否则按提案类型。
                if (applied == Guid.Empty) Authorize(db, session, PatchScope(ReadPatchProposal(db, id).Kind));
                else if (appliedScope == 0) throw new UnauthorizedAccessException("自定义代码需要逐项人工确认。");
                else Authorize(db, session, appliedScope);
            }
            if (ReusablePatchOperation(db, fresh, applied) is { } reused)
                return new AgentExecutionReport(reused, InspectFiles(db, fresh, reused), []) { Applications = _job.Applications() };
            var change = await PreviewPatchAsync(fresh, id, token).ConfigureAwait(false);
            var scope = PatchScope(change.Proposal.Kind);
            if (!human)
            {
                if (change.Proposal.Rules is { } rules && change.Proposal.Replace is null)
                {
                    // 只有错误级诊断阻断应用；链式、未命中与子串重叠属于审阅提示，但仍保留在报告诊断中。
                    var validation = tools.ValidateRules(fresh, rules);
                    if (validation.Value?.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) == true || validation.Value is null)
                        throw new InvalidDataException("Replace 规则含错误级诊断，请人工审阅后应用。");
                }
            }
            if (change.Proposal.Kind == PatchModuleKind.ExtraStrings)
            {
                // 应用前重新核对源码证据与官方 TL，避免基线变化后覆盖人工新增内容。
                var scan = await tools.ExtraAsync(fresh, token).ConfigureAwait(false);
                var translated = scan.Candidates.Where(candidate => candidate.AlreadyTranslated).Select(candidate => candidate.Text).ToHashSet(StringComparer.Ordinal);
                var empty = scan.Candidates.Where(candidate => candidate.EmptyNative).Select(candidate => candidate.Text).ToHashSet(StringComparer.Ordinal);
                var current = tools.ReadExtraStrings(fresh).Entries.Select(entry => entry.Old).ToHashSet(StringComparer.Ordinal);
                var operations = AgentProjectTools.ExtraOperations(change.Proposal);
                var additions = operations.Where(entry => entry.Operation == AgentExtraOperation.Add).Select(entry => entry.Old).ToArray();
                var proposed = (change.Preview.ModuleEntries.GetValueOrDefault("EXTRASTRINGS") ?? []).Where(additions.Contains).ToArray();
                // 提案之后有人填了官方译文或新增了空译文条目：两者都会让受管区块产生重复定义或抢占回填位置。
                var vanished = proposed.Where(key => !current.Contains(key) && (translated.Contains(key) || empty.Contains(key))).ToArray();
                if (vanished.Length > 0)
                    throw new InvalidDataException($"额外文本来源已变化：{string.Join("、", vanished.Take(5))} 已有官方译文或空译文条目，请改用翻译任务。");
            }
            var patch = tools.BuildPatch(fresh, change.Proposal) with
            { ExpectedSha256 = change.Preview.OriginalSha256, RequireTargetMissing = !change.Preview.TargetExists };
            var target = _files.ValidateProjectPath(root, patch.RelativePath).Value ?? throw new InvalidDataException("补丁路径无效。");
            var bytes = new UTF8Encoding(false, true).GetBytes(change.Preview.UpdatedText);
            if (change.Preview.HasBom) bytes = Encoding.UTF8.GetPreamble().Concat(bytes).ToArray();
            // 幂等：同一提案的已提交操作，只在每个日志文件都已提交且当前哈希等于写后内容时复用，不重复写入。
            var op = Guid.NewGuid();
            using var register = db.CreateCommand();
            register.CommandText = "INSERT INTO patch_operation(op,proposal,scope) VALUES($op,$id,$scope)";
            register.Parameters.AddWithValue("$op", op.ToString("N"));
            register.Parameters.AddWithValue("$id", id);
            register.Parameters.AddWithValue("$scope", (int)scope);
            register.ExecuteNonQuery();
            if (!human) Authorize(db, session, scope);
            ProjectWriteCoordination.CheckEditors(root);
            // 复用已固化到磁盘的预览文本；不再重新预览，避免文件状态在两次预览之间分叉。
            var request = new AtomicWriteRequest(target, bytes, patch.ExpectedSha256, RequireTargetMissing: patch.RequireTargetMissing);
            var saved = await ReplaceAsync(this, db, fresh, op, request, token).ConfigureAwait(false);
            if (saved.IsSuccess) AgentJob.AdvanceCheckpoint(AgentJob.RegistryForDirectory(_job.DirectoryPath), _job.Manifest.JobId);
            return new AgentExecutionReport(op, InspectFiles(db, fresh, op), saved.Diagnostics) { Applications = _job.Applications() };
        }, token).ConfigureAwait(false);
    }

    /// <summary>读取提案以便在 Preview 前判定写入范围；找不到时交由 Preview 报告。</summary>
    private static AgentPatchInput ReadPatchProposal(SqliteConnection db, string id)
    {
        using var query = db.CreateCommand();
        query.CommandText = "SELECT payload FROM patch_proposal WHERE id=$id";
        query.Parameters.AddWithValue("$id", id);
        return query.ExecuteScalar() is string payload
            ? JsonSerializer.Deserialize<AgentPatchInput>(payload, AgentPackage.Json)!
            : throw new InvalidDataException("找不到补丁提案。");
    }

    /// <summary>同一提案最近的未回滚补丁操作及其写入范围；只用于 Preview 前的授权。</summary>
    private static bool TryFindAppliedPatch(SqliteConnection db, string id, out Guid operation, out AgentWriteScope scope)
    {
        operation = Guid.Empty;
        scope = AgentWriteScope.Translation;
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT p.op,p.scope FROM patch_operation p JOIN file_intent f ON f.op=p.op
            WHERE p.proposal=$id AND f.committed=1 AND f.rolled_back=0 ORDER BY p.rowid DESC LIMIT 1
            """;
        query.Parameters.AddWithValue("$id", id);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return false;
        operation = Guid.ParseExact(reader.GetString(0), "N");
        scope = (AgentWriteScope)reader.GetInt32(1);
        return true;
    }

    /// <summary>
    /// 只接受“同一提案 + 全部日志已提交且未回滚 + 当前文件仍等于写后哈希”的已提交操作；
    /// 任一文件未提交、已回滚或被外部修改时返回空，交由旧基线验证照常拒绝，防止把过期差异当作幂等重放。
    /// </summary>
    private static Guid? ReusablePatchOperation(SqliteConnection db, ProjectSnapshot snapshot, Guid operation)
    {
        if (operation == Guid.Empty) return null;
        var files = InspectFiles(db, snapshot, operation);
        return files.Count > 0 && files.All(file => file.State == "applied") ? operation : null;
    }
}
