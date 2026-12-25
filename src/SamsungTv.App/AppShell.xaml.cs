using SamsungTv.App.Pages;

namespace SamsungTv.App;

public partial class AppShell : Shell
{
    public AppShell(ConnectPage connect)
    {
        InitializeComponent();

        // The landing page is added from the container rather than declared as a
        // ContentTemplate in XAML: a DataTemplate instantiates its type directly, which
        // cannot satisfy a constructor that takes the session and the device store.
        Items.Add(new ShellContent { Title = "Connect", Content = connect, Route = "connect" });

        // Pushed by route, not declared as tabs — the remote is reached by connecting to a
        // TV, not by browsing to it. Shell's route factory does resolve these from DI.
        Routing.RegisterRoute("remote", typeof(RemotePage));
        Routing.RegisterRoute("apps", typeof(AppsPage));
    }
}
