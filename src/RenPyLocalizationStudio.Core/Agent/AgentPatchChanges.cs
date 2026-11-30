using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.Core.Agent;

public sealed record AgentPatchChange(string Id, AgentPatchInput Proposal, ManagedPatchPreview Preview);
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
        if (proposal.Kind == PatchModuleKind.ExtraStrings && proposal.Strings is { } strings)
        {
            var scan = await tools.ExtraAsync(fresh, token).ConfigureAwait(false);
            var evidence = scan.Candidates.Where(c => !c.AlreadyTranslated).Select(c => c.Text).ToHashSet(StringComparer.Ordinal);
            if (strings.Keys.Any(key => !evidence.Contains(key))) throw new InvalidDataException("额外字符串缺少当前源码候选证据或已有 TL 译文。");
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

    public Task<AgentExecutionReport> ApplyPatchAsync(ProjectSnapshot snapshot, string id, string? session, CancellationToken token) =>
        ApplyPatchCoreAsync(snapshot, id, session, false, token);

    public Task<AgentExecutionReport> ApplyHumanReviewedPatchAsync(ProjectSnapshot snapshot, string reviewedId, CancellationToken token) =>
        ApplyPatchCoreAsync(snapshot, reviewedId, null, true, token);

    private async Task<AgentExecutionReport> ApplyPatchCoreAsync(ProjectSnapshot snapshot, string id, string? session, bool human, CancellationToken token)
    {
        var root = new ProjectRoot(snapshot.ProjectRoot);
        using var db = Open();
        return await ProjectWriteCoordination.ExclusiveAsync(root, true, async () =>
        {
            var fresh = await AnalyzeAsync(snapshot, token).ConfigureAwait(false);
            var change = await PreviewPatchAsync(fresh, id, token).ConfigureAwait(false);
            var scope = PatchScope(change.Proposal.Kind);
            var tools = new AgentProjectTools();
            if (!human)
            {
                if (scope == 0) throw new UnauthorizedAccessException("自定义代码需要逐项人工确认。");
                Authorize(db, session, scope);
                if (change.Proposal.Rules is { } rules && tools.ValidateRules(fresh, rules).Diagnostics.Count > 0)
                    throw new InvalidDataException("规则含诊断，请人工审阅后应用。");
            }
            if (change.Proposal.Kind == PatchModuleKind.ExtraStrings && change.Proposal.Strings is { } strings)
            {
                var current = await tools.ExtraAsync(fresh, token).ConfigureAwait(false);
                var eligible = current.Candidates.Where(c => !c.AlreadyTranslated).Select(c => c.Text).ToHashSet(StringComparer.Ordinal);
                if (strings.Keys.Any(key => !eligible.Contains(key))) throw new InvalidDataException("额外文本来源已变化。");
            }
            var patch = tools.BuildPatch(fresh, change.Proposal) with
            { ExpectedSha256 = change.Preview.OriginalSha256, RequireTargetMissing = !change.Preview.TargetExists };
            var target = _files.ValidateProjectPath(root, patch.RelativePath).Value ?? throw new InvalidDataException("补丁路径无效。");
            var bytes = new UTF8Encoding(false, true).GetBytes(change.Preview.UpdatedText);
            if (change.Preview.HasBom) bytes = Encoding.UTF8.GetPreamble().Concat(bytes).ToArray();
            var op = Guid.NewGuid();
            using var register = db.CreateCommand();
            register.CommandText = "INSERT INTO patch_operation VALUES($op,$id,$scope)";
            register.Parameters.AddWithValue("$op", op.ToString("N"));
            register.Parameters.AddWithValue("$id", id);
            register.Parameters.AddWithValue("$scope", (int)scope);
            register.ExecuteNonQuery();
            if (!human) Authorize(db, session, scope);
            ProjectWriteCoordination.CheckEditors(root);
            RecordIntent(db, fresh, op, new(target, bytes, patch.ExpectedSha256, RequireTargetMissing: patch.RequireTargetMissing));
            var saved = await new ManagedPatchService(_files).ExecuteAsync(new(patch, true), new Progress<ToolOperationProgress>(), token).ConfigureAwait(false);
            return new AgentExecutionReport(op, InspectFiles(db, fresh, op), saved.Diagnostics);
        }, token).ConfigureAwait(false);
    }
}
