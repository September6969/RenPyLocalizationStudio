using System.IO;
using System.Text;
using System.Text.Json;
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
        ProofreadCommand = new AsyncRelayCommand(ProofreadAsync);
        RefreshPatchesCommand = new AsyncRelayCommand(RefreshPatchesAsync);
        InspectPatchCommand = new AsyncRelayCommand(() => InspectPatchAsync(refresh: false));
        RefreshPatchPreviewCommand = new AsyncRelayCommand(() => InspectPatchAsync(refresh: true));
        ApplyPatchCommand = new AsyncRelayCommand(ApplyPatchAsync);
        ChooseImportCommand = new AsyncRelayCommand(() => ChooseImportAsync(folder: false));
        ChooseImportFolderCommand = new AsyncRelayCommand(() => ChooseImportAsync(folder: true));
        ImportCommand = new AsyncRelayCommand(ImportAsync);
        GrantCommand = new RelayCommand(() => SetGrant(true));
        RevokeCommand = new RelayCommand(() => SetGrant(false));
        _session.SnapshotChanged += (_, _) =>
        {
            Invalidate();
            // 保存后的重新分析会产生新快照；保留任务号但清空与旧快照绑定的审阅状态，并重新绑定任务。
            Known = [];
            KnownJob = null;
            Memory = [];
            MemoryItem = null;
            Extra = [];
            Overview = "";
            SetChangeSet([]);
            BindActiveJob();
        };
    }
    public string Job
    {
        get => _job;
        set
        {
            if (string.Equals(_job, value, StringComparison.Ordinal)) return;
            if (!SetProperty(ref _job, value)) return;
            Invalidate();
            SetChangeSet([]);
            BindActiveJob();
        }
    }

    /// <summary>把当前任务号绑定到会话，保存对账与外部写入检测都只看这个任务。</summary>
    private void BindActiveJob()
    {
        if (_session.Snapshot is not { } snapshot) return;
        _session.ActiveAgentJob = _session.AgentRegistry.Find(snapshot, Job);
    }

    private void EnsureBound()
    {
        if (_session.Snapshot is { } snapshot && _session.ActiveAgentJob is null) _session.ActiveAgentJob = _session.AgentRegistry.Find(snapshot, Job);
    }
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
    public IReadOnlyList<string> ContextRanges { get; } = ["精简", "标准", "完整"];
    private int _contextRangeIndex = 1;
    /// <summary>上下文范围与翻译目标相互独立：精简、标准（默认）、完整。导出前在消息中显示内容与预算。</summary>
    public int ContextRangeIndex
    {
        get => _contextRangeIndex;
        set => SetProperty(ref _contextRangeIndex, Math.Clamp(value, 0, 2));
    }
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
            var job = new AgentJob(_session.AgentRegistry.Directory, id);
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

    /// <summary>包的实际字节数：ZIP 取文件长度，文件夹取全部成员之和。</summary>
    private static long PackageBytes(string path) => File.Exists(path) ? new FileInfo(path).Length
        : Directory.Exists(path) ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length) : 0;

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
        var range = ContextRangeIndex switch { 0 => AgentContextRange.Minimal, 2 => AgentContextRange.Full, _ => AgentContextRange.Standard };
        var scope = new AgentExportScope(Field(FileScope), Field(LabelScope), Field(SceneScope), QualityScope, keys, range);
        Invalidate();
        return _session.Tasks.RunAsync(export ? "正在导出 Agent 任务" : "正在校验 Agent 结果", async token =>
        {
            var analyzed = await _analysis.ExecuteAsync(new(project, language), _session.Tasks.CreateProgress(), token);
            if (!analyzed.IsSuccess || analyzed.Value is not { } snapshot)
                throw new InvalidOperationException(string.Join(Environment.NewLine, analyzed.Diagnostics.Select(d => d.Message)));
            if (export)
            {
                var manifest = await Task.Run(() => AgentPackage.Export(snapshot, destination, _session.AgentRegistry.Directory, budget, revise, sourceLanguage, token, scope), token);
                if (!ReferenceEquals(sessionSnapshot, _session.Snapshot)) return;
                Job = manifest.JobId.ToString();
                // 导出前展示：上下文范围、目标数量、实际文件字节数与标为估算的 token 预算。
                var packSize = await Task.Run(() => PackageBytes(destination), token);
                Message = $"已导出 {manifest.BatchCount} 个批次，包含 {manifest.TargetCount} 条翻译目标；上下文 {ContextRanges[ContextRangeIndex]}，" +
                    $"包内实际 {packSize:N0} 字节。token 预算为估算值（预算 {Budget}），请以实际文件字节数为准。";
            }
            else
            {
                var review = await Task.Run(() =>
                {
                    var registered = new AgentJob(_session.AgentRegistry.Directory, Guid.Parse(job));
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
        if (_session.HasExternalChange) { Message = "磁盘上已有外部写入，请先重新加载后再接受。"; return; }
        // 默认只接受当前选中项；“全部接受”必须由用户显式点击对应命令。
        var chosen = all ? Changes : Selected is { } selected ? [selected] : Array.Empty<AgentChange>();
        if (chosen.Count == 0) return;
        var rows = chosen.Select(change => new ReviewExchangeRow(snapshot.Language, change.Key, change.Original, change.Before,
            change.After, "待校对", change.Reason)).ToArray();
        try
        {
            var plan = await _translation.PreviewEditorialAsync("import", "", "", new(), rows, true, CancellationToken.None);
            var ready = plan.Where(change => change.CanApply).ToArray();
            var keys = chosen.Select(change => change.Key).ToArray();
            if (!ReferenceEquals(_reviewSnapshot, snapshot) || ready.Length != rows.Length)
            {
                Message = "译文或任务已变化，请重新预览。";
                return;
            }
            var job = _session.AgentRegistry.Find(snapshot, Job) ?? throw new InvalidOperationException("任务无法读取，请重新预览。");
            if (!string.IsNullOrWhiteSpace(Results))
            {
                // 文件预览只校验；用户接受时登记选中的结果，使它们和在线提交共享保存记录。
                var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                var lines = chosen.Select(change => JsonSerializer.Serialize(new AgentResult(
                    job.Manifest.JobId, snapshot.Language, job.BatchOf(change.Key) ?? throw new InvalidDataException("条目不在当前任务中。"),
                    change.Key, change.After, change.Reason), options));
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines)));
                var review = await Task.Run(() => job.Review(snapshot, stream, true, CancellationToken.None));
                if (review.Errors.Count > 0) throw new InvalidDataException(string.Join(Environment.NewLine, review.Errors.Take(20)));
            }
            if (!ReferenceEquals(_reviewSnapshot, snapshot) || !_translation.ApplyAgentChanges(ready, keys))
            {
                Message = "译文或任务已变化，请重新预览。";
                return;
            }
            await Task.Run(() => job.AcceptApplications(snapshot, keys, "desktop"));
            Changes = Changes.Where(change => !keys.Contains(change.Key, StringComparer.Ordinal)).ToArray();
            Selected = null;
            Message = _session.HasUnsavedChanges
                ? $"已接受 {ready.Length} 项，记为“已接受待保存”。保存或自动保存后按文件结果更新。"
                : $"已接受 {ready.Length} 项（因自动保存已开启，已写入文件）。";
            await RefreshOverviewAsync();
            await RefreshApplicationsAsync();
        }
        catch (InvalidOperationException ex) { Message = ex.Message; }
        catch (InvalidDataException ex) { Message = ex.Message; }
    }
}
