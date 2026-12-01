using System.Windows;
using CommunityToolkit.Mvvm.Messaging;
using RenPyLocalizationStudio.App.Services;
using RenPyLocalizationStudio.App.ViewModels;
using RenPyLocalizationStudio.Core;
using RenPyLocalizationStudio.Core.Services;

namespace RenPyLocalizationStudio.App;

/// <summary>应用程序组合根。</summary>
public partial class App : Application
{
    private ThemeService? _theme;
    protected override void OnExit(ExitEventArgs e) { _theme?.Dispose(); base.OnExit(e); }
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var fileSystem = new FileSystemService();
        var processRunner = new ProcessRunnerService();
        var confirmation = new ConfirmationService();
        var dialogs = new FileDialogService();
        var theme = _theme = new ThemeService();
        var settings = new AppSettingsStore();
        var tasks = new TaskCenterViewModel();
        var taskCoordinator = new WorkspaceTaskCoordinator(exception =>
        {
            tasks.StatusMessage = $"后台任务失败：{exception.Message}";
            tasks.Logs.Add(new ToolLogEntry(exception.Message, "Error"));
        });
        var messenger = WeakReferenceMessenger.Default;

        // Agent 任务登记根目录可经 RLS_AGENT_REGISTRY 覆盖（便携使用与自动化验收），默认在用户本地应用数据。
        var agentRegistry = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RLS_AGENT_REGISTRY"))
            ? AgentJobRegistry.Default
            : new AgentJobRegistry(Environment.GetEnvironmentVariable("RLS_AGENT_REGISTRY")!);
        var session = new ProjectSessionViewModel(
            new ProjectAnalysisService(fileSystem),
            new ProjectCatalogService(fileSystem),
            new ProjectWriter(fileSystem),
            dialogs,
            confirmation,
            settings,
            theme,
            tasks,
            taskCoordinator,
            agentRegistry);
        var patchService = new ManagedPatchService(fileSystem);
        var translation = new TranslationWorkspaceViewModel(session);
        var tl = new TlWorkspaceViewModel(session, new RenPySdkService(fileSystem, processRunner), confirmation, dialogs);
        var extra = new ExtraTextWorkspaceViewModel(session, fileSystem, new ExtraTextScanService(fileSystem), patchService, confirmation);
        var patch = new PatchWorkspaceViewModel(session, fileSystem, patchService, new ReplacementRuleService(), confirmation);
        var archive = new ArchiveWorkspaceViewModel(session, fileSystem,
            new ArchiveExtractionService(fileSystem, processRunner), new ScriptDecompilerService(fileSystem, processRunner),
            new PrefixRenameService(fileSystem), new ImageCompressionService(fileSystem), confirmation);
        var diagnostics = new DiagnosticsWorkspaceViewModel(session, messenger);
        var main = new MainViewModel(session, tasks, theme, taskCoordinator, messenger, translation, tl, extra, patch, archive, diagnostics);

        MainWindow = new MainWindow(main);
        MainWindow.Show();
        // 外部写作（CLI/MCP）完成后由轮询发现并提示重新加载，保存时仍有哈希校验兜底。
        session.StartExternalChangeWatch();
    }
}
