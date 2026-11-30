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
    public IAsyncRelayCommand ApplyPatchCommand { get; }

    private AgentExecution CurrentExecution(ProjectSnapshot snapshot)
    {
        if (!Guid.TryParse(Job, out var id)) throw new InvalidOperationException("请填写任务 ID。");
        var job = new AgentJob(AgentJob.DefaultRegistry, id);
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

    private Task InspectPatchAsync() => _session.Tasks.RunAsync("正在生成补丁差异", async token =>
    {
        var snapshot = _session.Snapshot ?? throw new InvalidOperationException("请先分析项目。");
        var execution = CurrentExecution(snapshot);
        var id = PatchId ?? throw new InvalidOperationException("请选择补丁提案。");
        var change = await execution.PreviewPatchAsync(snapshot, id, token);
        if (id == PatchId && snapshot == _session.Snapshot) PatchChange = change;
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
