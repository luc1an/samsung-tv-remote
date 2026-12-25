using Microsoft.Extensions.Logging;
using SamsungTv.App.Pages;
using SamsungTv.App.Services;

namespace SamsungTv.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

        // One session for the whole app: the remote-control channel is a single socket that
        // should survive navigation between pages rather than being torn down and re-paired.
        builder.Services.AddSingleton<DeviceStore>();
        builder.Services.AddSingleton<TvSession>();

        builder.Services.AddSingleton<AppShell>();
        builder.Services.AddTransient<ConnectPage>();
        builder.Services.AddTransient<RemotePage>();
        builder.Services.AddTransient<AppsPage>();

        builder.Logging.AddDebug();

        return builder.Build();
    }
}
