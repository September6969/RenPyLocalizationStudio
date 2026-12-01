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
        var registered = new AgentJob(_session.AgentRegistry.Directory, id);
        if (registered.Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || registered.Manifest.Language != snapshot.Language) return;
        await _session.Tasks.RunAsync("正在记录审阅决定", token => Task.Run(() =>
        {
            var current = registered.Revisions().SingleOrDefault(row => row.Key == selected.Key);
            if (current is not null) registered.Decide(selected.Key, selected.Revision, current.Revision, accept);
        }, token));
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
    private IReadOnlyList<AgentApplicationEntry> _applications = [];
    private AgentApplicationState? _applicationFilter;
    private AgentApplicationEntry? _selectedApplication;
    private string _applicationSummary = "";
    public IReadOnlyList<AgentApplicationEntry> Applications { get => _applications; private set => SetProperty(ref _applications, value); }
    /// <summary>状态筛选项：首项“全部”对应 null，其余按 AgentApplicationState 枚举生成中文标签。</summary>
    public IReadOnlyList<string> Filters { get; } = new[] { "全部" }
        .Concat(Enum.GetValues<AgentApplicationState>().Select(AgentApplicationText.Describe)).ToArray();
    private string _filterText = "全部";
    public string FilterText
    {
        get => _filterText;
        set
        {
            if (!SetProperty(ref _filterText, value ?? "全部")) return;
            ApplicationFilter = Enum.GetValues<AgentApplicationState>().Select(state => (AgentApplicationState?)state)
                .FirstOrDefault(state => state is { } known && AgentApplicationText.Describe(known) == _filterText);
        }
    }
    public AgentApplicationState? ApplicationFilter { get => _applicationFilter; set { if (SetProperty(ref _applicationFilter, value)) _ = RefreshApplicationsAsync(); } }
    public AgentApplicationEntry? SelectedApplication { get => _selectedApplication; set => SetProperty(ref _selectedApplication, value); }
    public string ApplicationSummary { get => _applicationSummary; private set => SetProperty(ref _applicationSummary, value); }
    public IAsyncRelayCommand ProofreadCommand { get; }
    private IReadOnlyList<AgentChangeItem> _changeSet = [];
    private string _changeFilter = "";
    public string ChangeFilter
    {
        get => _changeFilter;
        set { if (SetProperty(ref _changeFilter, value)) OnPropertyChanged(nameof(VisibleChanges)); }
    }
    public IReadOnlyList<AgentChangeItem> VisibleChanges => string.IsNullOrWhiteSpace(ChangeFilter) ? _changeSet :
        _changeSet.Where(item => item.Kind.Contains(ChangeFilter, StringComparison.OrdinalIgnoreCase) ||
            item.State.Contains(ChangeFilter, StringComparison.OrdinalIgnoreCase) ||
            item.Risk.Contains(ChangeFilter, StringComparison.OrdinalIgnoreCase)).ToArray();
    private AgentChangeItem? _selectedChange;
    public AgentChangeItem? SelectedChange { get => _selectedChange; set => SetProperty(ref _selectedChange, value); }

    private void SetChangeSet(IReadOnlyList<AgentChangeItem> items)
    {
        _changeSet = items;
        SelectedChange = null;
        OnPropertyChanged(nameof(VisibleChanges));
    }

    /// <summary>供 UiProbe 等待应用记录刷新；正常界面通过“刷新项目任务”或接受/校对动作触发。</summary>
    internal Task RefreshApplicationsForProbe() => RefreshApplicationsAsync();

    /// <summary>读取本任务的应用记录；筛选只影响显示，不改变持久状态。</summary>
    private async Task RefreshApplicationsAsync()
    {
        var job = Job;
        var filter = ApplicationFilter;
        var registered = _session.Snapshot is { } snapshot ? _session.AgentRegistry.Find(snapshot, job) : null;
        if (registered is null) { Applications = []; ApplicationSummary = string.IsNullOrEmpty(job) ? "" : "任务不属于当前项目或语言。"; return; }
        var rows = await Task.Run(() => registered.Applications());
        if (Job != job || filter != ApplicationFilter) return;
        Applications = filter is { } state ? rows.Where(row => row.State == state).ToArray() : rows;
        ApplicationSummary = string.Join(" · ", Enum.GetValues<AgentApplicationState>()
            .Select(state => (state, count: rows.Count(row => row.State == state))).Where(pair => pair.count > 0)
            .Select(pair => $"{AgentApplicationText.Describe(pair.state)} {pair.count}"));
    }

    private async Task ProofreadAsync()
    {
        if (_session.Snapshot is not { } snapshot || SelectedApplication is not { } entry) return;
        var registered = _session.AgentRegistry.Find(snapshot, Job);
        if (registered is null) { Message = "任务不属于当前项目或语言。"; return; }
        await _session.Tasks.RunAsync("正在记录人工校对", token => Task.Run(() => registered.MarkProofread([entry.Key]), token));
        Message = "已标记人工校对。";
        await RefreshApplicationsAsync();
    }

    private Task RefreshOverviewAsync() => _session.Tasks.RunAsync("正在汇总项目与任务", async token =>
    {
        if (_session.Snapshot is not { } snapshot) throw new InvalidOperationException("请先分析项目。");
        var project = AgentPackage.ProjectId(snapshot);
        var language = snapshot.Language;
        var jobId = Job;
        var reg = _session.AgentRegistry.Directory;
        var rows = TranslationReadSnapshot.Capture(snapshot);
        var ready = rows.Count(row => !string.IsNullOrWhiteSpace(row.Translation) && !row.Conflict);
        var scan = await new AgentProjectTools().ExtraAsync(snapshot, token);
        var data = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var known = _session.AgentRegistry.Jobs(snapshot);
            var jobs = known.Select(job => job.Manifest).ToArray();
            var active = known.FirstOrDefault(job => job.Manifest.JobId.ToString() == jobId);
            // 刷新即重新核对：基线已变的悬挂条目标为失效，避免后续保存把旧内存值当成当前译文。
            active?.InvalidateStale(snapshot);
            var revisions = active?.Revisions(true) ?? [];
            var operations = active is null ? [] : new AgentExecution(active).Operations();
            return (jobs, revisions, operations, memory: new AgentMemory(reg, project, language).List(), changes: active?.Changes() ?? []);
        }, token);
        if (snapshot != _session.Snapshot || Job != jobId) return;
        Known = data.jobs;
        Revisions = data.revisions;
        Operations = data.operations;
        Memory = data.memory;
        SetChangeSet(data.changes);
        Extra = scan.Candidates;
        Overview = $"翻译覆盖 {ready:N0}/{rows.Count:N0} · 待处理 {rows.Count - ready:N0} · 额外候选 {Extra.Count:N0} · 本语言任务 {Known.Count}";
    });

    private async Task ConfirmMemoryAsync()
    {
        if (_session.Snapshot is not { } snapshot || MemoryItem is not { } item) return;
        var memory = new AgentMemory(_session.AgentRegistry.Directory, AgentPackage.ProjectId(snapshot), snapshot.Language);
        await _session.Tasks.RunAsync("正在确认记忆修订", token => Task.Run(() => memory.Confirm(item.Revision), token));
        await RefreshOverviewAsync();
    }
}
