using System.Windows;
using System.Windows.Threading;
using Win10Clean.App.Modules.Junk;
using Win10Clean.App.Modules.LargeFiles;
using Win10Clean.App.Modules.Optimization;
using Win10Clean.App.Modules.SmartScan;
using Win10Clean.App.Modules.SpaceLens;
using Win10Clean.App.Modules.Startup;
using Win10Clean.App.Modules.Trash;
using Win10Clean.App.Modules.Uninstaller;
using Win10Clean.App.Services;
using Win10Clean.App.ViewModels;

namespace Win10Clean.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var config = AppConfig.Load();
        var client = new ServiceClient(config);

        // 启动时快速探测一次后台服务（最多等 800 毫秒）：有就走服务，没有就回退到只处理当前用户的本地引擎。
        var serviceAvailable = client.ProbeAsync(TimeSpan.FromMilliseconds(800), CancellationToken.None).GetAwaiter().GetResult();
        IJunkBackend backend = serviceAvailable ? new ServiceJunkBackend(client) : new LocalJunkBackend();
        var elevated = AppRuntime.IsElevated;

        var recycleBin = new RecycleBinService();
        var window = new MainWindow();
        Func<IntPtr> ownerWindow = window.ResolveOwnerHandle;

        // 服务可用时，所有用户的登录项、卸载登记交给它（系统权限）处理；否则只能处理当前用户的。
        var serviceClient = serviceAvailable ? client : null;
        var uninstallerModule = new UninstallerModuleViewModel(
            new InstalledProgramService(serviceClient),
            new ProgramUninstallService());

        IReadOnlyList<ModuleViewModelBase> modules =
        [
            new SmartScanModuleViewModel(backend, recycleBin, ownerWindow),
            new JunkModuleViewModel(backend, elevated),
            new SpaceLensModuleViewModel(new SpaceLensService()),
            new OptimizationModuleViewModel(new OptimizationService()),
            new StartupModuleViewModel(new StartupItemService(serviceClient)),
            uninstallerModule,
            new LargeFilesModuleViewModel(new LargeFileService()),
            new TrashModuleViewModel(recycleBin, ownerWindow),
        ];

        // 左下角的状态条很窄，文字要短。
        var statusText = serviceAvailable
            ? "后台服务：已连接"
            : elevated
                ? "管理员模式，未用服务"
                : "服务未运行，仅当前用户";
        var statusKind = serviceAvailable || elevated ? "success" : "warning";

        // 所有模块共用一个确认对话框，删除类操作都要先经过用户确认。
        Func<string, string, bool> confirm = (message, title) =>
            MessageBox.Show(window, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        // 卸载器需要三选一：是 = 现在处理，否 = 打开目录，取消 = 先留着。
        uninstallerModule.PromptProvider = (message, title) => MessageBox.Show(
            window,
            message,
            title,
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => UninstallPrompt.Confirm,
            MessageBoxResult.No => UninstallPrompt.OpenFolder,
            _ => UninstallPrompt.Keep,
        };

        foreach (var module in modules)
        {
            module.ConfirmProvider = confirm;
            module.InitializeState();
        }

        window.DataContext = new MainWindowViewModel(modules, statusText, statusKind);

        // 没有登录、没有账号、不联网：装好打开就能用，不需要任何初始化配置。
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(MainWindow, "发生了未预期的错误：" + e.Exception.Message, "Win10 Clean", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
