using System.IO;
using CommunityToolkit.Mvvm.Input;
using RenPyLocalizationStudio.App.Services;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Agent;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.App.ViewModels;

public sealed partial class AgentDocument
{
    private string? _patchId;
    private AgentPatchChange? _patchChange;
    private IReadOnlyList<string> _patchIds = [];
    private string _importPath = "";
    private AgentImportOutcome? _import;
    public string ImportPath { get => _importPath; set => SetProperty(ref _importPath, value); }
    public AgentImportOutcome? ImportOutcome { get => _import; private set => SetProperty(ref _import, value); }
    public IAsyncRelayCommand ChooseImportCommand { get; }
    public IAsyncRelayCommand ChooseImportFolderCommand { get; }
    public IAsyncRelayCommand ImportCommand { get; }
    public IReadOnlyList<string> Modes { get; } = ["只读", "半自动", "高度自主"];
    public int ModeIndex { get; set; } = 1;
    public bool GrantTranslation { get; set; } = true;
    public bool GrantExtra { get; set; }
    public bool GrantReplace { get; set; }
    public bool GrantPatch { get; set; }
    public string? PatchId { get => _patchId; set { if (SetProperty(ref _patchId, value)) PatchChange = null; } }
    public AgentPatchChange? PatchChange { get => _patchChange; private set => SetProperty(ref _patchChange, value); }
    public IReadOnlyList<string> PatchIds { get => _patchIds; private set => SetProperty(ref _patchIds, value); }
    public IAsyncRelayCommand RefreshPatchesCommand { get; }
    public IAsyncRelayCommand InspectPatchCommand { get; }
    public IAsyncRelayCommand RefreshPatchPreviewCommand { get; }
    public IAsyncRelayCommand ApplyPatchCommand { get; }

    /// <summary>选择离线任务文件夹、ZIP 或结果 JSONL；导入后合法条目进入待审核，损坏条目仅记录在结果中。</summary>
    private Task ChooseImportAsync(bool folder)
    {
        var selected = folder ? _session.FileDialog.SelectAgentPackageFolder(ImportPath) : _session.FileDialog.SelectAgentPackage(ImportPath);
        if (selected is null) return Task.CompletedTask;
        ImportPath = selected;
        // 选择 ZIP/文件夹后立即导入；选择单个 JSONL 时只填写路径，由用户点击“导入”再预览，避免误提交。
        return selected.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ? Task.CompletedTask : ImportAsync();
    }

    private Task ImportAsync() => _session.Tasks.RunAsync("正在导入离线任务包", async token =>
    {
        var snapshot = _session.Snapshot ?? throw new InvalidOperationException("请先分析项目。");
        var execution = CurrentExecution(snapshot);
        var job = execution.JobInfo;
        var package = ImportPath.Trim();
        if (package.Length == 0) throw new InvalidOperationException("请选择任务文件夹、ZIP 或结果 JSONL。");
        var outcome = await Task.Run(async () =>
        {
            if (!package.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            {
                var (translations, proposals) = await AgentResultPackage.ImportCompleteAsync(snapshot, job, package, token);
                var errors = translations.Errors.Concat(proposals.Items.Where(item => item.State == AgentProposalState.Rejected)
                    .Select(item => $"{item.File}：{item.Message}")).ToArray();
                return new AgentImportOutcome(package, translations.Accepted + proposals.Registered,
                    translations.Rejected + proposals.Rejected, errors, $"{translations.Summary} {proposals.Summary}");
            }
            // 单个 JSONL：合法行登记，非法行只报告，不阻塞其他条目。
            var review = AgentResultPackage.ImportResultFile(snapshot, job, package, token);
            if (review.Errors.Count == 0) return new AgentImportOutcome(package, review.Changes.Count, 0, [], $"从 JSONL 导入 {review.Changes.Count} 条合法结果。");
            return new AgentImportOutcome(package, review.Changes.Count, review.Errors.Count, review.Errors, $"JSONL：导入 {review.Changes.Count} 条，拒绝 {review.Errors.Count} 条。");
        }, token);
        if (snapshot != _session.Snapshot) return;
        ImportOutcome = outcome;
        Message = outcome.Summary + (outcome.Errors.Count > 0 ? "详情见导入结果。" : "");
        _session.Tasks.StatusMessage = Message;
        await RefreshApplicationsAsync();
    });

    private AgentExecution CurrentExecution(ProjectSnapshot snapshot)
    {
        if (!Guid.TryParse(Job, out var id)) throw new InvalidOperationException("请填写任务 ID。");
        var job = new AgentJob(_session.AgentRegistry.Directory, id);
        if (job.Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || job.Manifest.Language != snapshot.Language)
            throw new InvalidOperationException("任务与当前项目或语言不匹配。");
        return new(job);
    }

    private Task RefreshPatchesAsync() => _session.Tasks.RunAsync("正在读取补丁提案", async token =>
    {
        var snapshot = _session.Snapshot ?? throw new InvalidOperationException("请先分析项目。");
        var job = Job;
        var execution = CurrentExecution(snapshot);
        var ids = await Task.Run(execution.PatchIds, token);
        if (job != Job || snapshot != _session.Snapshot) return;
        PatchIds = ids;
        PatchId = ids.LastOrDefault();
        Message = ids.Count == 0 ? "本任务暂无补丁提案。" : $"本任务有 {ids.Count} 项补丁提案。";
    });

    private Task InspectPatchAsync(bool refresh) => _session.Tasks.RunAsync("正在生成补丁差异", async token =>
    {
        var snapshot = _session.Snapshot ?? throw new InvalidOperationException("请先分析项目。");
        var execution = CurrentExecution(snapshot);
        var id = PatchId ?? throw new InvalidOperationException("请选择补丁提案。");
        var job = Job;
        var change = refresh ? await execution.RefreshPatchProposalAsync(snapshot, id, token)
            : await execution.PreviewPatchAsync(snapshot, id, token);
        if (id != PatchId || snapshot != _session.Snapshot || job != Job) return;
        if (refresh)
        {
            if (!PatchIds.Contains(change.Id, StringComparer.Ordinal)) PatchIds = [.. PatchIds, change.Id];
            PatchId = change.Id;
            Message = "差异已按当前文件重新生成，请审阅。";
        }
        PatchChange = change;
    });

    private async Task ApplyPatchAsync()
    {
        var change = PatchChange;
        var snapshot = _session.Snapshot;
        if (change == null || snapshot == null || _session.HasUnsavedChanges) { Message = "请先保存译文并审阅补丁差异。"; return; }
        var custom = change.Proposal.Kind == PatchModuleKind.CustomCode;
        if (!new ConfirmationService().Confirm(custom ? "确认写入可执行自定义代码" : "应用受管模块",
            custom ? "该提案包含可执行的 Ren’Py 或 Python 代码。确认已阅读当前差异并批准这一版本？" :
            $"确认应用 {change.Proposal.Kind} 的当前差异？")) return;
        var execution = CurrentExecution(snapshot);
        await _session.Tasks.RunAsync("正在写入受管补丁", async token =>
        {
            var report = await execution.ApplyHumanReviewedPatchAsync(snapshot, change.Id, token);
            PatchChange = null;
            Message = $"操作 {report.Operation} · " + string.Join("，", report.Files.Select(file => file.State));
            _session.Tasks.StatusMessage = Message;
        });
    }
}
