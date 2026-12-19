using IHaveApple.Native;
using IHaveApple.Services;
using Microsoft.UI.Xaml;

namespace IHaveApple;

public partial class App : Application
{
    public static App CurrentApp => (App)Current;

    public SettingsStore Settings { get; }
    public OhgdProcessHost OhgdHost { get; }
    public HgApiClient Api { get; }
    public UpdaterService Updater { get; }

    private readonly SingleInstanceGuard _singleInstance = new();
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();

        Settings = new SettingsStore();
        OhgdHost = new OhgdProcessHost();
        Api = new HgApiClient(OhgdHost, Settings);
        Updater = new UpdaterService();

        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLogger.Error($"[AppDomain] {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLogger.Error($"[Task] {e.Exception}");
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (!_singleInstance.TryAcquireOrActivateExisting())
        {
            AppLogger.Info("[app] 检测到已有运行实例，已激活主窗口并退出重复进程");
            ShutdownServices();
            Exit();
            return;
        }

        AppLogger.Info($"[app] 启动 IHaveApple {Updater.CurrentVersion}");
        _window = new MainWindow(Settings, OhgdHost, Api, Updater);
        _window.Closed += (_, _) => ShutdownServices();
        _window.Activate();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        AppLogger.Error($"[UI] {e.Exception}");
        e.Handled = true;
    }

    public void ShutdownServices()
    {
        try { Settings.Save(); } catch { }
        try { Api.Dispose(); } catch { }
        try { OhgdHost.Dispose(); } catch { }
        try { Updater.Dispose(); } catch { }
        try { _singleInstance.Dispose(); } catch { }
    }
}
