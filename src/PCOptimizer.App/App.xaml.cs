using System.Windows;
using PCOptimizer.App.Services;
using PCOptimizer.App.ViewModels;
using PCOptimizer.Core;
using PCOptimizer.Core.Abstractions;
using PCOptimizer.Core.Cleanup;
using PCOptimizer.Core.History;
using PCOptimizer.Core.Logging;
using PCOptimizer.Core.Performance;
using PCOptimizer.Core.Platform;
using PCOptimizer.Core.RegistryCleanup;
using PCOptimizer.Core.Safety;

namespace PCOptimizer.App;

/// <summary>Composition root. All wiring lives here; views contain no system calls.</summary>
public partial class App : Application
{
    private FileActionLog? _log;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ThemeManager.Initialize(this);

        var paths = AppPaths.Default();
        var folders = KnownFolders.FromEnvironment();
        IClock clock = new SystemClock();
        _log = new FileActionLog(paths.Logs, clock);
        _log.Write(LogKind.Info, "App", $"started v{typeof(App).Assembly.GetName().Version} on {SystemMonitor.OsName()}");
        _log.Flush();
        DispatcherUnhandledException += (_, args) =>
        {
            _log.Write(LogKind.Error, "App", $"unhandled: {args.Exception}");
            _log.Flush();
            MessageBox.Show(args.Exception.Message, "PC Optimizer — unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        IFileSystem fileSystem = new WindowsFileSystem();
        IRegistry registry = new WindowsRegistry();
        ICommandRunner commands = new ProcessCommandRunner();
        IDialogService dialogs = new DialogService();

        var deleter = new SafeFileDeleter(fileSystem, CacheTargets.CreateAllowlist(fileSystem, folders), _log);
        var cache = new CacheCleaner(CacheTargets.All(folders), fileSystem, deleter, new SystemProcessInfo(), new WmiServiceControl(), clock, _log);
        var recycleBin = new RecycleBinCleaner(new ShellRecycleBin(), _log);
        var guard = new RegistryChangeGuard(registry, commands, new WmiRestorePointService(), _log, clock, paths.Backups,
            ProcessCommandRunner.SystemTool("reg.exe"));
        var registryCleaner = new RegistryCleaner(registry, fileSystem, folders, _log);
        var startup = new StartupManager(registry, fileSystem, folders, clock, _log);
        var power = new PowerPlanService(commands, ProcessCommandRunner.SystemTool("powercfg.exe"), _log);
        var history = new HistoryRecorder(new HistoryStore(paths.HistoryFile));

        var main = new MainViewModel(
            new DashboardViewModel(new SystemMonitor()),
            new CleanupViewModel(cache, recycleBin, history, dialogs),
            new PerformanceViewModel(startup, guard, power, new ProcessMonitor(), history, dialogs),
            new RegistryViewModel(registryCleaner, guard, history, dialogs),
            new HistoryViewModel(history, guard, dialogs),
            dialogs);

        var window = new MainWindow { DataContext = main };
        MainWindow = window;
        window.Show();
        main.Dashboard.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _log?.Write(LogKind.Info, "App", "exit");
        _log?.Dispose();
        base.OnExit(e);
    }
}
