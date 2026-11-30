using CommunityToolkit.Mvvm.Input;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Agent;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.App.ViewModels;

public sealed class AgentWorkspaceViewModel : WorkspaceViewModelBase
{
    public AgentWorkspaceViewModel(ProjectSessionViewModel session, TranslationWorkspaceViewModel translation)
        : base("agent", "Agent", "\uE943")
    {
        SidebarContent = new AgentSidebar(session);
        var document = new AgentDocument(session, translation);
        MainContent = document;
        InspectorContent = new AgentInspector(document);
        IsInspectorOpen = false;
    }
    public override WorkspaceSidebarViewModelBase SidebarContent { get; }
    public override WorkspaceMainContentViewModelBase MainContent { get; }
    public override WorkspaceInspectorViewModelBase InspectorContent { get; }
}

public sealed class AgentInspector(AgentDocument document) : WorkspaceInspectorViewModelBase
{
    public AgentDocument Document { get; } = document;
}

public sealed class AgentSidebar(ProjectSessionViewModel session) : WorkspaceSidebarViewModelBase
{
    public ProjectSessionViewModel Session { get; } = session;
}

public sealed partial class AgentDocument : WorkspaceMainContentViewModelBase
{
    private readonly ProjectSessionViewModel _session;
    private readonly TranslationWorkspaceViewModel _translation;
    private readonly ProjectAnalysisService _analysis = new(new FileSystemService());
    private string _job = "";
    private string _path = "";
    private string _results = "";
    private bool _revise;
    private IReadOnlyList<AgentChange> _changes = [];
    private string _message = "";
    private AgentChange? _selected;
    private ProjectSnapshot? _reviewSnapshot;

    public AgentDocument(ProjectSessionViewModel session, TranslationWorkspaceViewModel translation)
    {
        _session = session;
        _translation = translation;
        ExportCommand = new AsyncRelayCommand(() => WorkAsync(true));
        PreviewCommand = new AsyncRelayCommand(() => WorkAsync(false));
        AcceptCommand = new AsyncRelayCommand(() => AcceptAsync(false));
        AcceptAllCommand = new AsyncRelayCommand(() => AcceptAsync(true));
        OverviewCommand = new AsyncRelayCommand(RefreshOverviewAsync);
        AcceptRevisionCommand = new AsyncRelayCommand(() => DecideRevisionAsync(true));
        RejectRevisionCommand = new AsyncRelayCommand(() => DecideRevisionAsync(false));
        RollbackPreviewCommand = new AsyncRelayCommand(() => RollbackAsync(false));
        RollbackCommand = new AsyncRelayCommand(() => RollbackAsync(true));
        ConfirmMemoryCommand = new AsyncRelayCommand(ConfirmMemoryAsync);
        RefreshPatchesCommand = new AsyncRelayCommand(RefreshPatchesAsync);
        InspectPatchCommand = new AsyncRelayCommand(InspectPatchAsync);
        ApplyPatchCommand = new AsyncRelayCommand(ApplyPatchAsync);
        GrantCommand = new RelayCommand(() => SetGrant(true));
        RevokeCommand = new RelayCommand(() => SetGrant(false));
        _session.SnapshotChanged += (_, _) =>
        {
            Invalidate();
            Job = "";
            Known = [];
            KnownJob = null;
            Memory = [];
            MemoryItem = null;
            Extra = [];
            Overview = "";
        };
    }
    public string Job { get => _job; set { if (SetProperty(ref _job, value)) Invalidate(); } }
    public string Destination { get => _path; set => SetProperty(ref _path, value); }
    public string Results { get => _results; set { if (SetProperty(ref _results, value)) Invalidate(); } }
    public bool Revise { get => _revise; set => SetProperty(ref _revise, value); }
    public string SourceLanguage { get; set; } = "und";
    public int Budget { get; set; } = 6000;
    public string? FileScope { get; set; }
    public string? LabelScope { get; set; }
    public string? SceneScope { get; set; }
    public bool QualityScope { get; set; }
    public bool FilterScope { get; set; }
    public IReadOnlyList<AgentChange> Changes { get => _changes; private set => SetProperty(ref _changes, value); }
    public AgentChange? Selected { get => _selected; set => SetProperty(ref _selected, value); }
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public IAsyncRelayCommand ExportCommand { get; }
    public IAsyncRelayCommand PreviewCommand { get; }
    public IAsyncRelayCommand AcceptCommand { get; }
    public IAsyncRelayCommand AcceptAllCommand { get; }

    public IRelayCommand GrantCommand { get; }
    public IRelayCommand RevokeCommand { get; }

    private void SetGrant(bool grant)
    {
        try
        {
            if (_session.Snapshot is not { } snapshot || !Guid.TryParse(Job, out var id))
                throw new InvalidOperationException("请先分析项目并填写任务 ID。");
            var job = new AgentJob(AgentJob.DefaultRegistry, id);
            if (job.Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || job.Manifest.Language != snapshot.Language)
                throw new InvalidOperationException("任务与当前项目或语言不匹配。");
            var execution = new AgentExecution(job);
            if (grant)
            {
                if (ModeIndex is < 0 or > 2) throw new InvalidOperationException("请选择权限模式。");
                var mode = (AgentMode)ModeIndex;
                execution.SetMode(mode);
                if (mode == AgentMode.ReadOnly)
                {
                    execution.RevokeAll();
                    Message = "只读模式已生效，已有写入授权均已撤销。";
                    return;
                }
                var scopes = GrantTranslation ? AgentWriteScope.Translation : 0;
                if (GrantExtra) scopes |= AgentWriteScope.ExtraStrings;
                if (GrantReplace) scopes |= AgentWriteScope.Replace;
                if (GrantPatch) scopes |= AgentWriteScope.StandardPatch;
                if (scopes == 0) throw new InvalidOperationException("请选择授权类型，或启用只读模式。");
                var session = execution.GrantSession(TimeSpan.FromHours(5), scopes);
                try { System.Windows.Clipboard.SetText(session); }
                catch { execution.RevokeAll(); throw; }
                Message = $"本任务授权已复制（{scopes}），有效期五小时。请将它设为 Agent 进程的 RLS_AGENT_SESSION。";
            }
            else
            {
                execution.RevokeAll();
                Message = "本任务的所有普通译文写入授权已撤销。";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        { Message = ex.Message; }
    }

    private void Invalidate()
    {
        Changes = [];
        Selected = null;
        _reviewSnapshot = null;
        Revisions = [];
        Operations = [];
        Operation = null;
        PatchIds = [];
        PatchId = null;
        PatchChange = null;
        Message = "";
    }

    private Task WorkAsync(bool export)
    {
        var sessionSnapshot = _session.Snapshot;
        if (sessionSnapshot is null || _session.HasUnsavedChanges)
        {
            Message = "请先分析项目，并保存当前编辑后再导出或预览。";
            return Task.CompletedTask;
        }
        var project = sessionSnapshot.ProjectRoot;
        var language = sessionSnapshot.Language;
        var job = Job;
        var resultPath = Results;
        var destination = Destination;
        var revise = Revise;
        var budget = Budget;
        var sourceLanguage = string.IsNullOrWhiteSpace(SourceLanguage) ? "und" : SourceLanguage.Trim();
        IReadOnlySet<string>? keys = null;
        if (export && FilterScope)
        {
            if (_translation.IsComputing || _translation.NeedsResultsRefresh)
            {
                Message = "请先在翻译工作区刷新筛选结果。";
                return Task.CompletedTask;
            }
            var units = _translation.VisibleItems.Select(item => item.Unit).ToHashSet();
            var shared = _translation.VisibleItems.Select(item => item.SharedString).ToHashSet();
            keys = TranslationReadSnapshot.Capture(sessionSnapshot).Where(row => row.Unit != null ? units.Contains(row.Unit) : shared.Contains(row.Shared))
                .Select(TranslationIdentity.Key).ToHashSet(StringComparer.Ordinal);
        }
        static string? Field(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var scope = new AgentExportScope(Field(FileScope), Field(LabelScope), Field(SceneScope), QualityScope, keys);
        Invalidate();
        return _session.Tasks.RunAsync(export ? "正在导出 Agent 任务" : "正在校验 Agent 结果", async token =>
        {
            var analyzed = await _analysis.ExecuteAsync(new(project, language), _session.Tasks.CreateProgress(), token);
            if (!analyzed.IsSuccess || analyzed.Value is not { } snapshot)
                throw new InvalidOperationException(string.Join(Environment.NewLine, analyzed.Diagnostics.Select(d => d.Message)));
            if (export)
            {
                var manifest = await Task.Run(() => AgentPackage.Export(snapshot, destination, AgentJob.DefaultRegistry, budget, revise, sourceLanguage, token, scope), token);
                if (!ReferenceEquals(sessionSnapshot, _session.Snapshot)) return;
                Job = manifest.JobId.ToString();
                Message = $"已导出 {manifest.BatchCount} 个批次，包含 {manifest.TargetCount} 条翻译目标。";
            }
            else
            {
                var review = await Task.Run(() =>
                {
                    var registered = new AgentJob(AgentJob.DefaultRegistry, Guid.Parse(job));
                    return string.IsNullOrWhiteSpace(resultPath) ? registered.PreviewSubmitted(snapshot, token)
                        : registered.Review(snapshot, resultPath, false, token);
                }, token);
                if (!ReferenceEquals(sessionSnapshot, _session.Snapshot) || Job != job || Results != resultPath) return;
                if (review.Errors.Count > 0) Message = string.Join(Environment.NewLine, review.Errors.Take(20));
                else
                {
                    Changes = review.Changes;
                    _reviewSnapshot = sessionSnapshot;
                    Message = $"已校验 {Changes.Count} 项，等待人工审阅。";
                }
            }
            _session.Tasks.StatusMessage = Message;
        });
    }

    private async Task AcceptAsync(bool all)
    {
        if (_session.Snapshot is not { } snapshot || !ReferenceEquals(_reviewSnapshot, snapshot)) return;
        var chosen = all ? Changes : Selected is { } selected ? [selected] : Array.Empty<AgentChange>();
        if (chosen.Count == 0) return;
        var rows = chosen.Select(change => new ReviewExchangeRow(snapshot.Language, change.Key, change.Original, change.Before,
            change.After, "待校对", change.Reason)).ToArray();
        try
        {
            var plan = await _translation.PreviewEditorialAsync("import", "", "", new(), rows, true, CancellationToken.None);
            var ready = plan.Where(change => change.CanApply).ToArray();
            if (!ReferenceEquals(_reviewSnapshot, snapshot) || ready.Length != rows.Length || !_translation.ApplyBulk(ready))
            {
                Message = "译文或任务已变化，请重新预览。";
                return;
            }
            var keys = chosen.Select(change => change.Key).ToHashSet(StringComparer.Ordinal);
            Changes = Changes.Where(change => !keys.Contains(change.Key)).ToArray();
            Selected = null;
            Message = $"已接受 {ready.Length} 项。使用翻译工作区的保存或批量撤销处理本次编辑。";
        }
        catch (InvalidOperationException ex) { Message = ex.Message; }
    }
}
