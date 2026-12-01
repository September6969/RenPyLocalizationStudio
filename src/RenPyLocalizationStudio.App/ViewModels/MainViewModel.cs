using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using RenPyLocalizationStudio.App.Services;
using RenPyLocalizationStudio.Core;

namespace RenPyLocalizationStudio.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IRecipient<NavigateToSourceRequestMessage>, IDisposable
{
    private readonly IThemeService _theme;
    private readonly WorkspaceTaskCoordinator _taskCoordinator;
    private readonly IMessenger _messenger;
    private bool _disposed;
    private IDisposable? _editLease;
    private WorkspaceViewModelBase? _currentWorkspace;
    private string _accentColor;
    private Brush _accentPreviewBrush;
    private Task<bool>? _shutdownTask;

    public MainViewModel(
        ProjectSessionViewModel session,
        TaskCenterViewModel tasks,
        IThemeService theme,
        WorkspaceTaskCoordinator taskCoordinator,
        IMessenger messenger,
        TranslationWorkspaceViewModel translation,
        TlWorkspaceViewModel tl,
        ExtraTextWorkspaceViewModel extra,
        PatchWorkspaceViewModel patch,
        ArchiveWorkspaceViewModel archive,
        DiagnosticsWorkspaceViewModel diagnostics)
    {
        Session = session;
        Tasks = tasks;
        _theme = theme;
        _taskCoordinator = taskCoordinator;
        _messenger = messenger;
        TranslationWorkspace = translation;
        Workspaces = [translation, new AgentWorkspaceViewModel(session, translation), tl, extra, patch, archive, diagnostics];
        _currentWorkspace = translation;
        _accentColor = theme.AccentColor;
        _accentPreviewBrush = CreateAccentBrush(_accentColor);
        ApplyAccentCommand = new AsyncRelayCommand<string?>(ApplyAccentAsync);
        MovePreviousTranslationCommand = translation.MovePreviousCommand;
        MoveNextTranslationCommand = translation.MoveNextCommand;
        messenger.Register(this);
        session.PropertyChanged += OnSessionPropertyChanged;
        translation.PositionChanged += OnTranslationPositionChanged;
    }

    public ProjectSessionViewModel Session { get; }
    public TaskCenterViewModel Tasks { get; }
    public TranslationWorkspaceViewModel TranslationWorkspace { get; }
    public ObservableCollection<WorkspaceViewModelBase> Workspaces { get; }
    public IAsyncRelayCommand<string?> ApplyAccentCommand { get; }
    public IRelayCommand MovePreviousTranslationCommand { get; }
    public IRelayCommand MoveNextTranslationCommand { get; }

    public WorkspaceViewModelBase? CurrentWorkspace
    {
        get => _currentWorkspace;
        set
        {
            if (value is null || ReferenceEquals(_currentWorkspace, value)) return;
            var previous = _currentWorkspace;
            if (!SetProperty(ref _currentWorkspace, value)) return;
            _taskCoordinator.StartLatest("workspace-activation", token => ChangeWorkspaceAsync(previous, value, token));
        }
    }

    public string AccentColor
    {
        get => _accentColor;
        set
        {
            if (!SetProperty(ref _accentColor, value)) return;
            if (TryCreateAccentBrush(value, out var brush)) AccentPreviewBrush = brush;
        }
    }
    public Brush AccentPreviewBrush { get => _accentPreviewBrush; private set => SetProperty(ref _accentPreviewBrush, value); }
    public string WindowTitle => $"RenPy Localization Studio · {Session.ProjectName}";

    public async Task InitializeAsync()
    {
        await Session.InitializeAsync();
        AccentColor = _theme.AccentColor;
        OnPropertyChanged(nameof(WindowTitle));
    }

    public void Receive(NavigateToSourceRequestMessage message)
    {
        CurrentWorkspace = TranslationWorkspace;
        if (!TranslationWorkspace.Navigate(message.Value)) Tasks.StatusMessage = "未能在当前剧情流中定位该诊断来源。";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Session.PropertyChanged -= OnSessionPropertyChanged;
        Session.StopExternalChangeWatch();
        _editLease?.Dispose();
        TranslationWorkspace.PositionChanged -= OnTranslationPositionChanged;
        _messenger.UnregisterAll(this);
        TranslationWorkspace.Dispose();
        _taskCoordinator.Dispose();
    }

    /// <summary>在窗口真正关闭前冲刷自动保存和最后访问位置，避免同步等待 UI 死锁。</summary>
    public async Task<bool> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        _shutdownTask ??= ShutdownCoreAsync(cancellationToken);
        try
        {
            var canClose = await _shutdownTask;
            if (!canClose) _shutdownTask = null;
            return canClose;
        }
        catch
        {
            _shutdownTask = null;
            throw;
        }
    }

    private void OnSessionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ProjectSessionViewModel.ProjectName)) OnPropertyChanged(nameof(WindowTitle));
        if (args.PropertyName == nameof(ProjectSessionViewModel.HasUnsavedChanges))
        {
            if (Session.HasUnsavedChanges && Session.Snapshot is { } snapshot)
                _editLease ??= RenPyLocalizationStudio.Core.Services.ProjectWriteCoordination.MarkEditing(new(snapshot.ProjectRoot));
            else
            {
                _editLease?.Dispose();
                _editLease = null;
            }
        }
        if (args.PropertyName is nameof(ProjectSessionViewModel.AutoSaveEnabled) or nameof(ProjectSessionViewModel.UiLayout) or nameof(ProjectSessionViewModel.LightAppearance) &&
            !string.IsNullOrWhiteSpace(Session.ProjectPath))
            ScheduleSettingsPersistence();
    }

    private void OnTranslationPositionChanged(object? sender, EventArgs args)
    {
        Session.UpdateLastTranslationPosition(
            TranslationWorkspace.SelectedItem?.Key ?? TranslationWorkspace.ScrollAnchor?.ItemId,
            TranslationWorkspace.ViewMode.ToString(),
            TranslationWorkspace.GroupingMode.ToString());
        ScheduleSettingsPersistence();
    }

    private void ScheduleSettingsPersistence() =>
        _ = _taskCoordinator.RunLatestOnContextAsync("settings-save", async token =>
        {
            await Task.Delay(180, token);
            await Session.PersistSettingsAsync(token);
        });

    private async Task<bool> ShutdownCoreAsync(CancellationToken cancellationToken)
    {
        Session.StopExternalChangeWatch();
        await Tasks.CancelAndWaitAsync(cancellationToken);
        Session.UpdateLastTranslationPosition(
            TranslationWorkspace.SelectedItem?.Key ?? TranslationWorkspace.ScrollAnchor?.ItemId,
            TranslationWorkspace.ViewMode.ToString(),
            TranslationWorkspace.GroupingMode.ToString());
        await _taskCoordinator.CancelAsync("settings-save", cancellationToken);
        var saved = await Session.FlushAutoSaveAsync(cancellationToken);
        if (!saved && !Session.ConfirmDiscardUnsavedChanges("关闭程序")) return false;
        TranslationWorkspace.RememberWorkspaceState();
        await Session.PersistSettingsAsync(cancellationToken);
        await _taskCoordinator.CancelAsync("workspace-activation", cancellationToken);
        await TranslationWorkspace.StopPreviewAsync(cancellationToken);
        await _taskCoordinator.CancelAllAsync(cancellationToken);
        return true;
    }

    private static async Task ChangeWorkspaceAsync(WorkspaceViewModelBase? previous, WorkspaceViewModelBase current, CancellationToken cancellationToken)
    {
        if (previous is not null) await previous.DeactivateAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await current.ActivateAsync(cancellationToken);
    }

    private async Task ApplyAccentAsync(string? color)
    {
        color = string.IsNullOrWhiteSpace(color) ? AccentColor : color;
        if (!_theme.TryApplyAccent(color!, out var error))
        {
            Tasks.StatusMessage = error ?? "强调色无效。";
            return;
        }
        AccentColor = _theme.AccentColor;
        await Session.PersistSettingsAsync();
    }

    private static Brush CreateAccentBrush(string color) =>
        TryCreateAccentBrush(color, out var brush) ? brush : Brushes.Transparent;

    private static bool TryCreateAccentBrush(string? color, out Brush brush)
    {
        brush = Brushes.Transparent;
        if (!ThemeService.TryParseAccentColor(color, out var parsed)) return false;
        var result = new SolidColorBrush(parsed);
        result.Freeze();
        brush = result;
        return true;
    }
}
