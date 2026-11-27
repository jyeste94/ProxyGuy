using ProxyGuy.Services;
using ProxyGuy.ViewModels;
#if WINDOWS
using Microsoft.UI.Windowing;
#endif

namespace ProxyGuy;

public partial class App : Application
{
    private readonly MainViewModel _workspace;
    private readonly AppShell _shell;

    /// <summary>Initializes application resources and resolves the shared workspace and shell.</summary>
    /// <param name="services">Application service provider.</param>
    public App(IServiceProvider services)
    {
        LabLifecycle.Start();
        InitializeComponent();
        _workspace = services.GetRequiredService<MainViewModel>();
        _shell = services.GetRequiredService<AppShell>();
    }

    protected override async void OnSleep()
    {
        base.OnSleep();
        _workspace.CaptureWorkspace();
        await PersistenceService.SaveAsync();
    }

    /// <summary>Creates the workspace window and registers platform-specific shutdown handling.</summary>
    /// <param name="activationState">Activation context supplied by MAUI.</param>
    /// <returns>The window that hosts the workspace shell.</returns>
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(_shell);
        var diagnostics = LabLifecycle.IsEnabled;
        ulong windowId = 0;
        if (diagnostics)
        {
            window.Activated += (_, _) => LabLifecycle.WindowActivated(windowId);
            window.Deactivated += (_, _) => LabLifecycle.WindowDeactivated(windowId);
        }
#if WINDOWS
        var closeStarted = false;
        var closeReady = false;
        window.Created += (_, _) =>
        {
            var native = (Microsoft.UI.Xaml.Window)window.Handler!.PlatformView!;
            var appWindow = native.AppWindow;
            if (diagnostics)
            {
                windowId = appWindow.Id.Value;
                LabLifecycle.WindowCreated(windowId);
            }
            appWindow.Closing += async (_, args) =>
            {
                // AppWindow reports an observed close, not the sender of WM_CLOSE.
                if (diagnostics) LabLifecycle.WindowClosing(windowId, closeDeferred: !closeReady);
                if (closeReady) return;
                args.Cancel = true;
                if (closeStarted) return;
                closeStarted = true;
                if (diagnostics) LabLifecycle.ShutdownRequested(LabLifecycleSource.AppWindowClosing, windowId);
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
                    if (diagnostics) LabLifecycle.WindowCloseResumed(windowId);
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
        window.Destroying += (_, _) =>
        {
            if (diagnostics) LabLifecycle.WindowDestroyed(windowId);
            _workspace.Close();
        };
#else
        if (diagnostics) window.Created += (_, _) => LabLifecycle.WindowCreated(windowId);
        window.Destroying += async (_, _) =>
        {
            if (diagnostics)
            {
                LabLifecycle.WindowDestroyed(windowId);
                LabLifecycle.ShutdownRequested(LabLifecycleSource.WindowDestroying, windowId);
            }
            try { await _workspace.ShutDownAsync(); }
            catch (Exception ex) { CrashLogger.Log("Workspace shutdown", ex); }
        };
#endif
        return window;
    }
}
