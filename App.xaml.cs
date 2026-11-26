using ProxyGuy.Services;
using ProxyGuy.ViewModels;
#if WINDOWS
using Microsoft.UI.Windowing;
#endif

namespace ProxyGuy;

public partial class App : Application
{
    private readonly MainViewModel _workspace;

    public App(IServiceProvider services)
    {
        InitializeComponent();
        _workspace = services.GetRequiredService<MainViewModel>();
        MainPage = services.GetRequiredService<AppShell>();
    }

    protected override async void OnSleep()
    {
        base.OnSleep();
        _workspace.CaptureWorkspace();
        await PersistenceService.SaveAsync();
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = base.CreateWindow(activationState);
#if WINDOWS
        var closeStarted = false;
        var closeReady = false;
        window.Created += (_, _) =>
        {
            var native = (Microsoft.UI.Xaml.Window)window.Handler!.PlatformView!;
            var appWindow = native.AppWindow;
            appWindow.Closing += async (_, args) =>
            {
                if (closeReady) return;
                args.Cancel = true;
                if (closeStarted) return;
                closeStarted = true;
                try
                {
                    var prefs = UiPreferences.Current;
                    if (appWindow.Presenter is OverlappedPresenter presenter)
                        prefs.WindowMaximized = presenter.State == OverlappedPresenterState.Maximized;
                    await _workspace.ShutDownAsync();
                }
                catch (Exception ex) { CrashLogger.Log("Workspace shutdown", ex); }
                finally
                {
                    closeReady = true;
                    native.Close();
                }
            };
            appWindow.Changed += (_, args) =>
            {
                if ((args.DidSizeChange || args.DidPositionChange) && appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
                {
                    var prefs = UiPreferences.Current;
                    prefs.WindowX = appWindow.Position.X;
                    prefs.WindowY = appWindow.Position.Y;
                    prefs.WindowWidth = appWindow.Size.Width;
                    prefs.WindowHeight = appWindow.Size.Height;
                }
            };
        };
        window.Destroying += (_, _) => _workspace.Close();
#else
        window.Destroying += async (_, _) =>
        {
            try { await _workspace.ShutDownAsync(); }
            catch (Exception ex) { CrashLogger.Log("Workspace shutdown", ex); }
        };
#endif
        return window;
    }
}
