using Microsoft.Extensions.Logging;
using CommunityToolkit.Maui;

namespace ProxyGuy
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            CrashLogger.LogInfo("MauiProgram.CreateMauiApp: Starting");
            try 
            {
                var builder = MauiApp.CreateBuilder();
                builder
                    .UseMauiApp<App>()
                    .UseMauiCommunityToolkit()
                    .ConfigureFonts(fonts =>
                    {
                        fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                        fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
                    });

#if WINDOWS
                builder.ConfigureMauiHandlers(handlers =>
                {
                    handlers.AddHandler<Views.Controls.CodeSurface, Views.Controls.CodeSurfaceHandler>();
                    handlers.AddHandler<Views.Controls.TrafficViewport, Views.Controls.TrafficViewportHandler>();
                });
#endif

                builder.Logging.AddDebug();
                
                // Services
                builder.Services.AddSingleton(_ => new Helpers.BodyStorage(Services.AppProfile.CacheDirectory,
                    ex => CrashLogger.Log("Body storage", ex)));
                builder.Services.AddSingleton<Services.TrafficSession>();
                builder.Services.AddSingleton<ProxyServerService>();
                builder.Services.AddSingleton<ViewModels.MainViewModel>();
                builder.Services.AddSingleton<MainPage>();
                builder.Services.AddSingleton<AppShell>();

                AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
                {
                    if (args.ExceptionObject is Exception ex)
                    {
                        CrashLogger.Log("UnhandledException", ex);
                    }
                    else
                    {
                        CrashLogger.LogInfo($"UnhandledException Non-exception: {args.ExceptionObject}");
                    }
                };

                TaskScheduler.UnobservedTaskException += (sender, args) =>
                {
                    CrashLogger.Log("UnobservedTaskException", args.Exception);
                    args.SetObserved();
                };

                var app = builder.Build();
                CrashLogger.LogInfo("MauiProgram.CreateMauiApp: Build Success");
                return app;
            }
            catch (Exception ex)
            {
                CrashLogger.Log("MauiProgram.CreateMauiApp", ex);
                throw;
            }
        }
    }
}
