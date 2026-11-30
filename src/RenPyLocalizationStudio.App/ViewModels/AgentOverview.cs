using System.IO;
using CommunityToolkit.Mvvm.Input;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Agent;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.App.ViewModels;

public sealed partial class AgentDocument
{
    private IReadOnlyList<AgentManifest> _known = [];
    private AgentManifest? _knownJob;
    private IReadOnlyList<MemoryRevision> _memory = [];
    private MemoryRevision? _memoryItem;
    private string _overview = "";
    private IReadOnlyList<AgentRevision> _revisions = [];
    private IReadOnlyList<ExtraTextCandidate> _extra = [];
    public IReadOnlyList<AgentManifest> Known { get => _known; private set => SetProperty(ref _known, value); }
    public AgentManifest? KnownJob { get => _knownJob; set { if (SetProperty(ref _knownJob, value) && value != null) Job = value.JobId.ToString(); } }
    public IReadOnlyList<MemoryRevision> Memory { get => _memory; private set => SetProperty(ref _memory, value); }
    public MemoryRevision? MemoryItem { get => _memoryItem; set => SetProperty(ref _memoryItem, value); }
    public string Overview { get => _overview; private set => SetProperty(ref _overview, value); }
    public IReadOnlyList<AgentRevision> Revisions { get => _revisions; private set => SetProperty(ref _revisions, value); }
    public IReadOnlyList<ExtraTextCandidate> Extra { get => _extra; private set => SetProperty(ref _extra, value); }
    private IReadOnlyList<Guid> _operations = [];
    private Guid? _operation;
    private AgentExecutionReport? _rollback;
    public IReadOnlyList<Guid> Operations { get => _operations; private set => SetProperty(ref _operations, value); }
    public Guid? Operation { get => _operation; set { if (SetProperty(ref _operation, value)) Rollback = null; } }
    public AgentExecutionReport? Rollback { get => _rollback; private set => SetProperty(ref _rollback, value); }
    public IAsyncRelayCommand RollbackPreviewCommand { get; }
    public IAsyncRelayCommand RollbackCommand { get; }
    public AgentRevision? SelectedRevision { get; set; }
    public IAsyncRelayCommand AcceptRevisionCommand { get; }
    public IAsyncRelayCommand RejectRevisionCommand { get; }
    public IAsyncRelayCommand OverviewCommand { get; }

    private async Task DecideRevisionAsync(bool accept)
    {
        if (SelectedRevision is not { } selected || _session.Snapshot is not { } snapshot || !Guid.TryParse(Job, out var id)) return;
        var current = Revisions.SingleOrDefault(row => row.Key == selected.Key && row.State != "superseded");
        if (current == null) return;
        var registered = new AgentJob(AgentJob.DefaultRegistry, id);
        if (registered.Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || registered.Manifest.Language != snapshot.Language) return;
        await _session.Tasks.RunAsync("正在记录审阅决定", token => Task.Run(() =>
            registered.Decide(selected.Key, selected.Revision, current.Revision, accept), token));
        await RefreshOverviewAsync();
    }

    private async Task RollbackAsync(bool execute)
    {
        if (_session.Snapshot is not { } snapshot || Operation is not { } op) return;
        if (execute && (Rollback?.Operation != op || _session.HasUnsavedChanges)) { Message = "请先保存编辑并预览本次回滚。"; return; }
        if (execute && !new RenPyLocalizationStudio.App.Services.ConfirmationService().Confirm("回滚当前操作", "恢复可回滚文件的原始内容？有后续修改的文件将保留并列出冲突。")) return;
        var service = CurrentExecution(snapshot);
        await _session.Tasks.RunAsync(execute ? "正在回滚已审阅操作" : "正在核对文件状态", async token =>
        {
            var report = execute ? await service.RollbackHumanReviewedAsync(snapshot, op, token)
                : await service.RollbackAsync(snapshot, op, null, false, token);
            if (Operation != op || snapshot != _session.Snapshot) return;
            Rollback = report;
            Message = string.Join("，", report.Files.Select(file => file.File + " " + file.State));
            _session.Tasks.StatusMessage = Message;
        });
    }
    public IAsyncRelayCommand ConfirmMemoryCommand { get; }

    private Task RefreshOverviewAsync() => _session.Tasks.RunAsync("正在汇总项目与任务", async token =>
    {
        if (_session.Snapshot is not { } snapshot) throw new InvalidOperationException("请先分析项目。");
        var project = AgentPackage.ProjectId(snapshot);
        var language = snapshot.Language;
        var jobId = Job;
        var reg = AgentJob.DefaultRegistry;
        var rows = TranslationReadSnapshot.Capture(snapshot);
        var ready = rows.Count(row => !string.IsNullOrWhiteSpace(row.Translation) && !row.Conflict);
        var scan = await new AgentProjectTools().ExtraAsync(snapshot, token);
        var data = await Task.Run(() =>
        {
            var jobs = new List<AgentManifest>();
            if (Directory.Exists(reg))
                foreach (var directory in Directory.EnumerateDirectories(reg))
                {
                    token.ThrowIfCancellationRequested();
                    if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id) || !File.Exists(Path.Combine(directory, "manifest.json"))) continue;
                    var existing = new AgentJob(reg, id);
                    if (existing.Manifest.ProjectId == project && existing.Manifest.Language == language) jobs.Add(existing.Manifest);
                }
            var active = jobs.FirstOrDefault(job => job.JobId.ToString() == jobId);
            var revisions = active == null ? [] : new AgentJob(reg, active.JobId).Revisions(true);
            var operations = active == null ? [] : new AgentExecution(new AgentJob(reg, active.JobId)).Operations();
            return (jobs, revisions, operations, memory: new AgentMemory(reg, project, language).List());
        }, token);
        if (snapshot != _session.Snapshot || Job != jobId) return;
        Known = data.jobs;
        Revisions = data.revisions;
        Operations = data.operations;
        Memory = data.memory;
        Extra = scan.Candidates;
        Overview = $"翻译覆盖 {ready:N0}/{rows.Count:N0} · 待处理 {rows.Count - ready:N0} · 额外候选 {Extra.Count:N0} · 本语言任务 {Known.Count}";
    });

    private async Task ConfirmMemoryAsync()
    {
        if (_session.Snapshot is not { } snapshot || MemoryItem is not { } item) return;
        var memory = new AgentMemory(AgentJob.DefaultRegistry, AgentPackage.ProjectId(snapshot), snapshot.Language);
        await _session.Tasks.RunAsync("正在确认记忆修订", token => Task.Run(() => memory.Confirm(item.Revision), token));
        await RefreshOverviewAsync();
    }
}
