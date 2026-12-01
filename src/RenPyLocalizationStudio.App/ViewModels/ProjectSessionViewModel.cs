using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RenPyLocalizationStudio.App.Services;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Agent;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.App.ViewModels;

public sealed record SavedTranslationPosition(
    string? ItemId,
    string? ViewMode,
    string? GroupingMode);

public sealed partial class ProjectSessionViewModel : ObservableObject
{
    private readonly IProjectAnalysisService _analysisService;
    private readonly IProjectCatalogService _catalogService;
    private readonly IProjectSaveService _writer;
    private readonly IFileDialogService _fileDialog;
    private readonly IConfirmationService _confirmation;
    private readonly AppSettingsStore _settings;
    private readonly IThemeService _theme;
    private readonly WorkspaceTaskCoordinator? _taskCoordinator;
    private string _projectPath = string.Empty;
    private string _language = string.Empty;
    private string _sdkPath = string.Empty;
    private bool _autoSaveEnabled;
    private string? _lastTranslationItemId;
    private string? _lastTranslationViewMode;
    private string? _lastTranslationGroupingMode;
    private string? _lastTranslationProjectPath;
    private string? _lastTranslationLanguage;
    private readonly Dictionary<string, TranslationWorkspaceState> _workspaceStates = new(StringComparer.Ordinal);
    public TranslationWorkspaceState? GetWorkspaceState(string project, string language) =>
        _workspaceStates.GetValueOrDefault(WorkspaceStateIdentity.Key(project, language));
    public void RememberWorkspaceState(TranslationWorkspaceState state) =>
        _workspaceStates[WorkspaceStateIdentity.Key(state.ProjectPath, state.Language)] = state;
    public void AdoptComparedSnapshot(ProjectSnapshot snapshot)
    {
        if (Tasks.IsBusy || !IsSnapshotForScope(snapshot, ProjectPath, Language)) throw new InvalidOperationException("项目已变化，请重新对比。");
        Snapshot = snapshot;
    }
    private ProjectSnapshot? _snapshot;
    private IDisposable? _translationEditLease;
    private long _languageRequestVersion;
    private long _scopeVersion;
    private long _autoSaveRevision;
    private long _persistedAutoSaveRevision;
    private readonly AgentJobRegistry _agentRegistry;

    /// <summary>Agent 任务登记；构造时可注入自定义目录，测试无需访问真实用户目录。</summary>
    public AgentJobRegistry AgentRegistry => _agentRegistry;
    public IFileDialogService FileDialog => _fileDialog;

    public ProjectSessionViewModel(
        IProjectAnalysisService analysisService,
        IProjectCatalogService catalogService,
        IProjectSaveService writer,
        IFileDialogService fileDialog,
        IConfirmationService confirmation,
        AppSettingsStore settings,
        IThemeService theme,
        TaskCenterViewModel tasks,
        WorkspaceTaskCoordinator? taskCoordinator = null,
        AgentJobRegistry? agentRegistry = null)
    {
        _agentRegistry = agentRegistry ?? AgentJobRegistry.Default;
        _analysisService = analysisService;
        _catalogService = catalogService;
        _writer = writer;
        _fileDialog = fileDialog;
        _confirmation = confirmation;
        _settings = settings;
        _theme = theme;
        _taskCoordinator = taskCoordinator;
        Tasks = tasks;
        ChooseProjectCommand = new AsyncRelayCommand(ChooseProjectAsync);
        AnalyzeCommand = new AsyncRelayCommand(AnalyzeAsync, () => CanAnalyze);
        SaveCommand = new AsyncRelayCommand(() => SaveAsync(false), () => Snapshot is not null && !Tasks.IsBusy);
        SaveWithAnnotationsCommand = new AsyncRelayCommand(() => SaveAsync(true), () => Snapshot is not null && !Tasks.IsBusy);
        ForceSaveCommand = new AsyncRelayCommand(() => SaveAsync(false, forceOverwrite: true), () => Snapshot is not null && !Tasks.IsBusy);
        ReloadExternalCommand = new AsyncRelayCommand(() => ReloadExternalAsync(), () => Snapshot is not null && !Tasks.IsBusy);
        Tasks.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(TaskCenterViewModel.IsBusy)) NotifyCommandStates();
        };
    }

    public TaskCenterViewModel Tasks { get; }
    public ObservableCollection<string> Languages { get; } = [];
    public IRelayCommand ChooseProjectCommand { get; }
    public IAsyncRelayCommand AnalyzeCommand { get; }
    public IAsyncRelayCommand SaveCommand { get; }
    public IAsyncRelayCommand SaveWithAnnotationsCommand { get; }
    public IAsyncRelayCommand ForceSaveCommand { get; }
    public event EventHandler<ProjectSnapshot?>? SnapshotChanged;
    public event EventHandler? SaveCompleted;
    public bool IsReloadingAfterSave { get; private set; }

    /// <summary>控制译文停止输入后是否自动写入项目。</summary>
    public bool AutoSaveEnabled
    {
        get => _autoSaveEnabled;
        set
        {
            if (!SetProperty(ref _autoSaveEnabled, value)) return;
            OnPropertyChanged(nameof(AutoSaveDescription));
        }
    }

    public string AutoSaveDescription => AutoSaveEnabled ? "译文停止输入后自动保存" : "自动保存已关闭";

    public SavedTranslationPosition? LastTranslationPosition => IsLastTranslationPositionInCurrentScope()
        ? new(_lastTranslationItemId, _lastTranslationViewMode, _lastTranslationGroupingMode)
        : null;

    public string ProjectPath
    {
        get => _projectPath;
        set
        {
            value ??= string.Empty;
            if (string.Equals(_projectPath, value, StringComparison.OrdinalIgnoreCase)) return;
            if (!ConfirmScopeChange("切换项目", "切换项目将丢弃当前尚未保存的译文，仍要继续吗？")) return;
            if (!SetProperty(ref _projectPath, value)) return;
            Languages.Clear();
            if (_language.Length > 0)
            {
                _language = string.Empty;
                OnPropertyChanged(nameof(Language));
            }
            InvalidateSnapshot();
            OnPropertyChanged(nameof(ProjectName));
            OnPropertyChanged(nameof(CanAnalyze));
            NotifyCommandStates();
        }
    }

    public string ProjectName => string.IsNullOrWhiteSpace(ProjectPath) ? "未选择项目" : Path.GetFileName(Path.TrimEndingDirectorySeparator(ProjectPath));

    public string Language
    {
        get => _language;
        set
        {
            value ??= string.Empty;
            if (string.Equals(_language, value, StringComparison.OrdinalIgnoreCase)) return;
            if (!ConfirmScopeChange("切换语言", "切换目标语言将丢弃当前尚未保存的译文，仍要继续吗？")) return;
            if (!SetProperty(ref _language, value)) return;
            InvalidateSnapshot();
            OnPropertyChanged(nameof(CanAnalyze));
            NotifyCommandStates();
        }
    }

    public ProjectSnapshot? Snapshot
    {
        get => _snapshot;
        private set
        {
            if (!SetProperty(ref _snapshot, value)) return;
            // 新快照以磁盘当前内容为基线：之前的任务绑定失效，外部写入与未保存状态重新计算。
            _activeAgentJob = null;
            _externalChange = null;
            OnPropertyChanged(nameof(ActiveAgentJob));
            OnPropertyChanged(nameof(ExternalChange));
            OnPropertyChanged(nameof(ExternalChangeNotice));
            OnPropertyChanged(nameof(HasExternalChange));
            SnapshotChanged?.Invoke(this, value);
            NotifyTranslationDirtiness();
            NotifyCommandStates();
        }
    }

    public bool CanAnalyze => !string.IsNullOrWhiteSpace(ProjectPath) && !string.IsNullOrWhiteSpace(Language) && !Tasks.IsBusy;
    private UiLayoutSettings _uiLayout = new();
    public UiLayoutSettings UiLayout { get => _uiLayout; private set => SetProperty(ref _uiLayout, value); }
    public void UpdateUiLayout(UiLayoutSettings layout) => UiLayout = layout.Normalize();
    private bool _lightAppearance;
    public bool LightAppearance
    {
        get => _lightAppearance;
        set { if (SetProperty(ref _lightAppearance, value)) _theme.SetLight(value); }
    }
    public bool HasUnsavedChanges => Snapshot?.TranslationUnits.Any(unit => unit.IsDirty) == true;

    internal bool TryBeginTranslationEdit(bool mergingExternalChanges = false)
    {
        if (Snapshot is not { } snapshot || Tasks.IsBusy) return false;
        if (_translationEditLease is not null) return true;
        try
        {
            _translationEditLease = ProjectWriteCoordination.TryMarkEditing(new(snapshot.ProjectRoot));
            if (_translationEditLease is null)
            {
                Tasks.StatusMessage = "另一个进程正在写入，请在写入结束后重试。";
                return false;
            }

            if (mergingExternalChanges) return true;
            CheckExternalChange();
            if (!HasExternalChange) return true;

            EndTranslationEdit();
            Tasks.StatusMessage = ExternalChangeNotice;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EndTranslationEdit();
            Tasks.StatusMessage = $"无法开启编辑：{ex.Message}";
            return false;
        }
    }

    internal void EndTranslationEdit()
    {
        _translationEditLease?.Dispose();
        _translationEditLease = null;
    }

    internal void NotifyTranslationDirtiness()
    {
        if (!HasUnsavedChanges) EndTranslationEdit();
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    public string SdkPath
    {
        get => _sdkPath;
        set => SetProperty(ref _sdkPath, value);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var load = await _settings.LoadAsync(cancellationToken);
        var saved = load.Value ?? new AppSettings(null, null, "#D16BA5");
        foreach (var diagnostic in load.Diagnostics)
            Tasks.Logs.Add(new ToolLogEntry(diagnostic.Message, diagnostic.Severity == DiagnosticSeverity.Error ? "Error" : "Warning"));
        if (load.Status == OperationStatus.Failed)
            Tasks.StatusMessage = load.Diagnostics.FirstOrDefault()?.Message ?? "设置读取失败，已使用默认设置。";
        UiLayout = (saved.UiLayout ?? new()).Normalize();
        LightAppearance = saved.LightAppearance;
        _theme.TryApplyAccent(saved.AccentColor, out _);
        if (!string.IsNullOrWhiteSpace(saved.SdkPath)) _sdkPath = saved.SdkPath;
        AutoSaveEnabled = saved.AutoSaveEnabled;
        _lastTranslationItemId = saved.LastTranslationItemId;
        _lastTranslationViewMode = saved.LastTranslationViewMode;
        _lastTranslationGroupingMode = saved.LastTranslationGroupingMode;
        _lastTranslationProjectPath = saved.LastProject;
        _lastTranslationLanguage = saved.LastLanguage;
        foreach (var state in saved.TranslationWorkspaces ?? [])
        {
            if (state is null || string.IsNullOrWhiteSpace(state.ProjectPath) || string.IsNullOrWhiteSpace(state.Language)) continue;
            try { RememberWorkspaceState(state); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        if (!string.IsNullOrWhiteSpace(saved.LastProject) && !string.IsNullOrWhiteSpace(saved.LastLanguage))
        {
            try
            {
                if (GetWorkspaceState(saved.LastProject, saved.LastLanguage) is null)
                    RememberWorkspaceState(new(saved.LastProject, saved.LastLanguage, saved.LastTranslationItemId,
                        saved.LastTranslationViewMode ?? "Flow", saved.LastTranslationGroupingMode ?? "StoryPath"));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        // 项目路径验证统一交给目录发现服务；这里不直接访问磁盘，避免绕过文件系统 seam。
        if (!string.IsNullOrWhiteSpace(saved.LastProject))
        {
            ProjectPath = saved.LastProject!;
            await LoadLanguagesAsync(saved.LastLanguage, cancellationToken);
        }
    }

    public async Task LoadLanguagesAsync(string? preferredLanguage = null, CancellationToken cancellationToken = default)
    {
        var requestVersion = Interlocked.Increment(ref _languageRequestVersion);
        var projectPath = ProjectPath;
        var result = await _catalogService.ExecuteAsync(
            new ProjectLanguageDiscoveryRequest(projectPath),
            Tasks.CreateProgress(),
            cancellationToken);
        if (requestVersion != Volatile.Read(ref _languageRequestVersion) ||
            !string.Equals(projectPath, ProjectPath, StringComparison.OrdinalIgnoreCase)) return;
        if (!result.IsSuccess || result.Value is null)
        {
            Tasks.StatusMessage = result.Diagnostics.FirstOrDefault()?.Message ?? "语言发现失败。";
            return;
        }

        Languages.Clear();
        foreach (var language in result.Value) Languages.Add(language);
        Language = preferredLanguage is not null && Languages.Contains(preferredLanguage)
            ? preferredLanguage
            : Languages.FirstOrDefault() ?? preferredLanguage ?? string.Empty;
        Tasks.StatusMessage = Languages.Count == 0 ? "未找到 game/tl/<language>。" : $"发现 {Languages.Count} 个翻译语言。";
    }

    public async Task AnalyzeAsync()
    {
        if (!CanAnalyze) return;
        await Tasks.RunAsync("正在后台分析源码和翻译文件……", AnalyzeCoreAsync);
    }

    public Task ReloadAsync(CancellationToken cancellationToken) => AnalyzeCoreAsync(cancellationToken);

    public async Task SaveAsync(bool refreshAnnotations, bool forceOverwrite = false)
    {
        if (Snapshot is null) return;
        if (!IsSnapshotForScope(Snapshot, ProjectPath, Language))
        {
            Snapshot = null;
            Tasks.StatusMessage = "项目或语言已切换，请重新分析后再保存。";
            return;
        }
        var snapshot = Snapshot;
        if (_taskCoordinator is not null)
            await _taskCoordinator.CancelAsync("translation-auto-save");
        if (forceOverwrite && !_confirmation.Confirm(
                "强制覆盖外部修改",
                "将忽略文件自上次分析后的外部修改并覆盖写入当前译文。\n\n" +
                "保存前仍会执行译文结构校验，并会保留最近一次 .rls.bak 备份。此操作无法自动合并外部修改，仍要继续吗？",
                MessageBoxImage.Warning))
        {
            return;
        }
        var warnings = _writer.Validate(snapshot).Where(x => x.Severity == DiagnosticSeverity.Warning).ToArray();
        if (warnings.Length > 0)
        {
            var message = string.Join(Environment.NewLine, warnings.Take(8).Select(x => "• " + x.Message));
            if (!_confirmation.Confirm("译文结构警告", message + Environment.NewLine + Environment.NewLine + "仍要保存吗？", MessageBoxImage.Warning)) return;
        }

        var saveRevision = Volatile.Read(ref _autoSaveRevision);
        var saved = false;
        await Tasks.RunAsync(forceOverwrite ? "正在强制覆盖保存……" : "正在安全保存……", async token =>
        {
            saved = await SaveCoreAsync(snapshot, refreshAnnotations, allowWarnings: true, reloadAfterSave: true, showDiagnostics: true, forceOverwrite, token);
        });
        if (saved) MarkAutoSaveRevisionPersisted(saveRevision);
    }

    /// <summary>更新下次启动要恢复的翻译位置；实际写入由调用方负责合并调度。</summary>
    public void UpdateLastTranslationPosition(string? itemId, string? viewMode, string? groupingMode)
    {
        _lastTranslationItemId = itemId;
        _lastTranslationViewMode = viewMode;
        _lastTranslationGroupingMode = groupingMode;
        _lastTranslationProjectPath = ProjectPath;
        _lastTranslationLanguage = Language;
    }

    /// <summary>译文发生变化时启动可取消的防抖自动保存。</summary>
    public void ScheduleAutoSave()
    {
        NotifyTranslationDirtiness();
        if (!AutoSaveEnabled || Snapshot is null || _taskCoordinator is null) return;
        var revision = Interlocked.Increment(ref _autoSaveRevision);
        _taskCoordinator.StartLatestAfterDelay(
            "translation-auto-save",
            TimeSpan.FromMilliseconds(900),
            cancellationToken => AutoSaveAsync(revision, cancellationToken));
    }

    /// <summary>窗口关闭前保存仍处于防抖等待中的最新译文。</summary>
    public async Task<bool> FlushAutoSaveAsync(CancellationToken cancellationToken)
    {
        if (!HasUnsavedChanges) return true;
        if (!AutoSaveEnabled || Snapshot is null || _taskCoordinator is null) return false;
        await _taskCoordinator.CancelAsync("translation-auto-save", cancellationToken);
        var revision = Volatile.Read(ref _autoSaveRevision);
        if (revision <= Volatile.Read(ref _persistedAutoSaveRevision)) return !HasUnsavedChanges;
        await AutoSaveAsync(revision, cancellationToken);
        return !HasUnsavedChanges;
    }

    public async Task<bool> PersistSettingsAsync(CancellationToken cancellationToken = default)
    {
        var positionIsCurrent = IsLastTranslationPositionInCurrentScope();
        try
        {
            await _settings.SaveAsync(new AppSettings(
                ProjectPath,
                Language,
                _theme.AccentColor,
                _sdkPath,
                AutoSaveEnabled,
                positionIsCurrent ? _lastTranslationItemId : null,
                positionIsCurrent ? _lastTranslationViewMode : null,
                positionIsCurrent ? _lastTranslationGroupingMode : null, _workspaceStates.Values.ToArray(), UiLayout, LightAppearance), cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           System.Security.SecurityException or ArgumentException or
                                           NotSupportedException or InvalidOperationException)
        {
            Tasks.StatusMessage = $"设置保存失败：{exception.Message}";
            Tasks.Logs.Add(new ToolLogEntry(Tasks.StatusMessage, "Error"));
            return false;
        }
    }

    private async Task<bool> AutoSaveAsync(long revision, CancellationToken cancellationToken)
    {
        if (!AutoSaveEnabled || Snapshot is null) return !HasUnsavedChanges;
        while (Tasks.IsBusy)
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);

        var snapshot = Snapshot;
        var warnings = _writer.Validate(snapshot).Where(x => x.Severity == DiagnosticSeverity.Warning).ToArray();
        if (warnings.Length > 0)
        {
            Tasks.StatusMessage = "自动保存已跳过：存在译文结构警告，请使用手动保存确认。";
            return false;
        }

        var saved = false;
        await Tasks.RunAsync("正在自动保存译文……", async taskToken =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, taskToken);
            saved = await SaveCoreAsync(snapshot, refreshAnnotations: false, allowWarnings: false, reloadAfterSave: false, showDiagnostics: false, forceOverwrite: false, linked.Token);
        });
        if (saved && revision == Volatile.Read(ref _autoSaveRevision))
            MarkAutoSaveRevisionPersisted(revision);
        return saved;
    }

    private async Task<bool> SaveCoreAsync(
        ProjectSnapshot snapshot,
        bool refreshAnnotations,
        bool allowWarnings,
        bool reloadAfterSave,
        bool showDiagnostics,
        bool forceOverwrite,
        CancellationToken cancellationToken)
    {
        var agentTargets = AgentTargets(snapshot);
        var result = await _writer.ExecuteAsync(
            new ProjectSaveRequest(snapshot, refreshAnnotations, allowWarnings, forceOverwrite) { TrackAgentTranslations = agentTargets is not null },
            Tasks.CreateProgress(),
            cancellationToken);
        ReconcileAgentSave(snapshot, agentTargets, result);
        var errors = result.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error).ToArray();
        if (!result.IsSuccess || errors.Length > 0)
        {
            // 部分文件已提交时，也要让筛选与脏状态反映实际落盘结果。
            if (result.Value?.Files.Any(file => file.Status == SaveFileStatus.Saved) == true)
            {
                NotifyTranslationDirtiness();
                SaveCompleted?.Invoke(this, EventArgs.Empty);
            }
            if (result.Status != OperationStatus.Cancelled && showDiagnostics)
            {
                var diagnostics = result.Diagnostics.Count > 0
                    ? result.Diagnostics
                    : [new Diagnostic(DiagnosticSeverity.Error, "SAVE_FAILED", "保存未完成。")];
                _confirmation.ShowDiagnostics("保存失败", diagnostics);
            }
            else if (result.Status != OperationStatus.Cancelled)
            {
                var first = result.Diagnostics.FirstOrDefault()?.Message ?? "文件可能已被外部修改。";
                Tasks.StatusMessage = $"自动保存失败：{first}";
                foreach (var diagnostic in result.Diagnostics.Take(3))
                    Tasks.Logs.Add(new ToolLogEntry(diagnostic.Message, diagnostic.Severity == DiagnosticSeverity.Error ? "Error" : "Warning"));
            }
            else
            {
                Tasks.StatusMessage = "保存已取消。";
            }
            return false;
        }

        Tasks.StatusMessage = reloadAfterSave
            ? $"已{(forceOverwrite ? "强制覆盖" : "安全")}保存 {result.Value?.SavedFiles ?? 0} 个文件；正在重新加载。"
            : $"自动保存完成：{result.Value?.SavedFiles ?? 0} 个文件。";
        NotifyTranslationDirtiness();
        SaveCompleted?.Invoke(this, EventArgs.Empty);
        if (reloadAfterSave)
        {
            IsReloadingAfterSave = true;
            try { await AnalyzeCoreAsync(cancellationToken); }
            finally { IsReloadingAfterSave = false; }
        }
        return true;
    }

    private bool IsLastTranslationPositionInCurrentScope() =>
        string.Equals(_lastTranslationProjectPath, ProjectPath, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(_lastTranslationLanguage, Language, StringComparison.OrdinalIgnoreCase);

    private void MarkAutoSaveRevisionPersisted(long revision)
    {
        long persisted;
        do
        {
            persisted = Volatile.Read(ref _persistedAutoSaveRevision);
            if (revision <= persisted) return;
        }
        while (Interlocked.CompareExchange(ref _persistedAutoSaveRevision, revision, persisted) != persisted);
    }

    private async Task ChooseProjectAsync()
    {
        var selected = _fileDialog.SelectProjectFolder(ProjectPath);
        if (selected is null) return;
        ProjectPath = selected;
        await LoadLanguagesAsync();
    }

    private async Task AnalyzeCoreAsync(CancellationToken token)
    {
        var scopeVersion = Volatile.Read(ref _scopeVersion);
        var projectPath = ProjectPath;
        var language = Language;
        var result = await _analysisService.ExecuteAsync(
            new ProjectAnalysisRequest(projectPath, language), Tasks.CreateProgress(), token);
        if (scopeVersion != Volatile.Read(ref _scopeVersion) ||
            !string.Equals(projectPath, ProjectPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(language, Language, StringComparison.OrdinalIgnoreCase))
        {
            Tasks.StatusMessage = "项目或语言已切换，已丢弃旧分析结果。";
            return;
        }
        if (!result.IsSuccess || result.Value is null)
        {
            if (result.Status == OperationStatus.Cancelled) Tasks.StatusMessage = "项目分析已取消。";
            else _confirmation.ShowDiagnostics("分析失败", result.Diagnostics);
            return;
        }
        Snapshot = result.Value;
        await PersistSettingsAsync(token);
        Tasks.StatusMessage = $"完成：{Snapshot.Graph.Nodes.Count:N0} 个流程节点，{Snapshot.TranslationUnits.Count():N0} 个翻译条目，{Snapshot.Diagnostics.Count:N0} 条诊断。";
    }

    internal static bool IsSnapshotForScope(ProjectSnapshot snapshot, string projectPath, string language)
    {
        try
        {
            return string.Equals(
                       Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot.ProjectRoot)),
                       Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath)),
                       StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(snapshot.Language, language, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void InvalidateSnapshot()
    {
        Interlocked.Increment(ref _scopeVersion);
        if (Tasks.CancelCommand.CanExecute(null)) Tasks.CancelCommand.Execute(null);
        Snapshot = null;
        Interlocked.Exchange(ref _autoSaveRevision, 0);
        Interlocked.Exchange(ref _persistedAutoSaveRevision, 0);
        _taskCoordinator?.StartLatest("translation-auto-save", _ => Task.CompletedTask);
    }

    /// <summary>关闭时若自动保存无法完成，由用户明确决定是否放弃未保存译文。</summary>
    public bool ConfirmDiscardUnsavedChanges(string action)
    {
        if (!HasUnsavedChanges) return true;
        return _confirmation.Confirm(
            "存在未保存译文",
            $"{action}前仍有未保存译文。继续将放弃这些修改，是否继续？",
            MessageBoxImage.Warning);
    }

    private bool ConfirmScopeChange(string title, string message)
    {
        if (!HasUnsavedChanges) return true;
        return _confirmation.Confirm(title, message, MessageBoxImage.Warning);
    }

    private void NotifyCommandStates()
    {
        AnalyzeCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        SaveWithAnnotationsCommand.NotifyCanExecuteChanged();
        ForceSaveCommand.NotifyCanExecuteChanged();
        ReloadExternalCommand?.NotifyCanExecuteChanged();
    }
}

/// <summary>Agent 交互点：应用记录状态、任务绑定与重新核对。</summary>
public sealed partial class ProjectSessionViewModel
{
    private AgentJob? _activeAgentJob;
    private AgentExternalChange? _externalChange;

    /// <summary>当前在 Agent 工作区选中的本机任务；为空表示只监控普通项目文件。</summary>
    public AgentJob? ActiveAgentJob
    {
        get => _activeAgentJob;
        set
        {
            if (ReferenceEquals(_activeAgentJob, value)) return;
            _activeAgentJob = value;
            _externalChange = null;
            OnPropertyChanged(nameof(ActiveAgentJob));
            OnPropertyChanged(nameof(ExternalChangeNotice));
            OnPropertyChanged(nameof(HasExternalChange));
        }
    }

    /// <summary>最近一次外部写入检测结果。存在时保存与接受会被阻止，避免覆盖 CLI/MCP 的结果。</summary>
    public AgentExternalChange? ExternalChange
    {
        get => _externalChange;
        private set
        {
            if (Equals(_externalChange, value)) return;
            _externalChange = value;
            OnPropertyChanged(nameof(ExternalChange));
            OnPropertyChanged(nameof(ExternalChangeNotice));
            OnPropertyChanged(nameof(HasExternalChange));
        }
    }

    public bool HasExternalChange => _externalChange is not null;
    public string ExternalChangeNotice => _externalChange is { } change
        ? $"自分析以来检测到外部写入（{change.Files.Count} 个文件，修订 {change.Checkpoint}）。请重新加载后再保存。"
        : string.Empty;

    /// <summary>立即重新加载（外部写入提示中的按钮）。</summary>
    public IAsyncRelayCommand ReloadExternalCommand { get; set; } = null!;

    /// <summary>后台轮询间隔；测试可缩短。</summary>
    public TimeSpan ExternalChangePollInterval { get; set; } = TimeSpan.FromSeconds(1.5);
    private CancellationTokenSource? _watch;

    /// <summary>开始轮询外部写入；重复调用不会产生多个观察者。</summary>
    public void StartExternalChangeWatch()
    {
        if (_watch is not null) return;
        _watch = new CancellationTokenSource();
        _ = WatchAsync(_watch.Token);
    }

    public void StopExternalChangeWatch()
    {
        _watch?.Cancel();
        _watch?.Dispose();
        _watch = null;
    }

    private async Task WatchAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(ExternalChangePollInterval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try { CheckExternalChange(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }
    }

    /// <summary>立即探测一次。探测只读磁盘，不持写锁；外部写入进行中时由保存时的哈希校验兜底。</summary>
    public void CheckExternalChange()
    {
        if (Snapshot is not { } snapshot || Tasks.IsBusy) return;
        if (_activeAgentJob is { } job && job.Manifest.ProjectId == AgentPackage.ProjectId(snapshot) && job.Manifest.Language == snapshot.Language)
            ExternalChange = _agentRegistry.Probe(snapshot, job);
        else
        {
            var files = _agentRegistry.Probe(snapshot);
            ExternalChange = files.Count == 0 ? null : new AgentExternalChange(0, files, DateTime.UtcNow);
        }
    }

    /// <summary>外部写入存在时重新分析项目；丢弃的内存编辑必须先得到用户确认。</summary>
    public async Task<bool> ReloadExternalAsync(CancellationToken token = default)
    {
        if (Snapshot is null) return false;
        if (HasUnsavedChanges && !_confirmation.Confirm("外部写入", "磁盘上的译文已被其他程序更新。重新加载将放弃未保存的编辑，是否继续？", MessageBoxImage.Warning))
            return false;
        await AnalyzeCoreAsync(token);
        if (Snapshot is not null) ExternalChange = null;
        return true;
    }

    /// <summary>
    /// 收集已接受的修订和本次人工修改的条目；只有可核对的写盘证据才能推动状态。
    /// </summary>
    private AgentSaveTargets? AgentTargets(ProjectSnapshot snapshot)
    {
        if (_activeAgentJob is not { } job) return null;
        if (job.Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || job.Manifest.Language != snapshot.Language) return null;
        var suspended = job.Applications().Where(entry => entry.State is AgentApplicationState.Accepted or AgentApplicationState.Partial)
            .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        var keys = new List<string>();
        foreach (var row in TranslationReadSnapshot.Capture(snapshot))
        {
            var key = TranslationIdentity.Key(row);
            var dirty = row.Unit is { IsDirty: true } || row.Shared?.Definitions.Any(definition => definition.IsDirty) == true;
            if (dirty || suspended.Contains(key)) keys.Add(key);
        }
        return keys.Count == 0 ? null : new AgentSaveTargets(job, keys.Distinct(StringComparer.Ordinal).ToArray());
    }

    private sealed record AgentSaveTargets(AgentJob Job, IReadOnlyList<string> Keys);

    /// <summary>保存后把逐文件结果对账到共享应用记录；异常只记录日志，不掩盖保存本身的成功结果。</summary>
    private void ReconcileAgentSave(ProjectSnapshot snapshot, AgentSaveTargets? targets, OperationResult<SaveSummary> result)
    {
        if (targets is null || targets.Keys.Count == 0) return;
        try
        {
            var files = AgentSaveReconciliation.FromSummary(result.Value?.Files ?? [], snapshot);
            var outcome = AgentSaveReconciliation.Reconcile(snapshot, targets.Job, targets.Keys, files, result.Status == OperationStatus.Cancelled, "desktop");
            // 只有实际落盘的文件才算已应用；部分写入、未触达与失败的条目分别计数，避免把“接受/尝试”当成“已应用”。
            if (outcome.Status is not ("noop" or "applied"))
                Tasks.StatusMessage = $"Agent 应用记录：已应用 {outcome.Applied.Count}，部分应用 {outcome.Partial.Count}，" +
                    $"未写入 {outcome.Failed.Count - outcome.Partial.Count}，待审核 {outcome.Unchanged.Count}，失效 {outcome.Invalidated.Count}。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            Tasks.Logs.Add(new ToolLogEntry($"Agent 应用记录更新失败：{ex.Message}", "Error"));
        }
    }
}
