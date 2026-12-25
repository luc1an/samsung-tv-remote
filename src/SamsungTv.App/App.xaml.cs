using Microsoft.Extensions.DependencyInjection;

namespace SamsungTv.App;

public partial class App : Application
{
    private readonly IServiceProvider _services;

    // The shell is resolved in CreateWindow, not injected here. Taking AppShell as a
    // constructor parameter makes the container build it — and therefore ConnectPage, and
    // therefore ConnectPage's XAML — *before* this constructor body runs InitializeComponent,
    // so the merged resource dictionaries do not exist yet and every StaticResource in that
    // page fails to resolve. Asking for the provider defers that until resources are loaded.
    public App(IServiceProvider services)
    {
        InitializeComponent();
        _services = services;
    }

    protected override Window CreateWindow(IActivationState? activationState) =>
        new(_services.GetRequiredService<AppShell>());
}
