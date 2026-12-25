using System.Collections.ObjectModel;
using SamsungTv.App.Services;
using SamsungTv.Remote;

namespace SamsungTv.App.Pages;

public partial class AppsPage : ContentPage
{
    private readonly TvSession _session;
    private readonly ObservableCollection<InstalledApp> _apps = [];

    private bool _loaded;

    public AppsPage(TvSession session)
    {
        InitializeComponent();
        _session = session;
        AppList.ItemsSource = _apps;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (_loaded) return;
        _loaded = true;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        SetBusy(true, "Asking the TV…");

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var apps = await _session.GetInstalledAppsAsync(cts.Token);

            foreach (var app in apps.Where(a => !a.IsLocked).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase))
                _apps.Add(app);

            StatusLabel.Text = _apps.Count == 0
                ? "This TV did not return an app list. Not all firmware answers ed.installedApp.get; "
                + "use the Source key and the TV's own launcher instead."
                : $"{_apps.Count} apps.";
        }
        catch (OperationCanceledException)
        {
            StatusLabel.Text = "The TV did not answer in time.";
        }
        catch (Exception ex)
        {
            StatusLabel.Text = ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnAppSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not InstalledApp app)
            return;

        AppList.SelectedItem = null;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _session.LaunchAppAsync(app.AppId, cts.Token);
            StatusLabel.Text = $"Launched {app.Name}.";
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Could not launch {app.Name}: {ex.Message}";
        }
    }

    private void SetBusy(bool busy, string? status = null)
    {
        Busy.IsRunning = busy;
        Busy.IsVisible = busy;
        if (status is not null) StatusLabel.Text = status;
    }
}
