using System.Collections.ObjectModel;
using SamsungTv.App.Services;
using SamsungTv.Discovery;

namespace SamsungTv.App.Pages;

public partial class ConnectPage : ContentPage
{
    private readonly TvSession _session;
    private readonly DeviceStore _store;
    private readonly ObservableCollection<DiscoveredDevice> _devices = [];

    private bool _hasTriedSavedTv;

    public ConnectPage(TvSession session, DeviceStore store)
    {
        InitializeComponent();
        _session = session;
        _store = store;
        DeviceList.ItemsSource = _devices;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        ForgetButton.IsVisible = _store.Host is not null;

        if (_store.Host is { } saved)
            HostEntry.Text ??= saved;

        // Reconnect to the remembered TV once per launch. Coming *back* here means the user
        // navigated away from the remote on purpose, so do not drag them forward again.
        if (_hasTriedSavedTv || _store.Host is null)
            return;

        _hasTriedSavedTv = true;
        await ConnectAsync(_store.Host, _store.Name, announceFailure: false);
    }

    private async void OnSearchClicked(object? sender, EventArgs e)
    {
        _devices.Clear();
        SetBusy(true, "Searching…");

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var found = await TvSession.DiscoverAsync(TimeSpan.FromSeconds(6), cts.Token);

            foreach (var device in found)
                _devices.Add(device);

            StatusLabel.Text = found.Count switch
            {
                0 => "Nothing answered. Check the phone is on the same Wi-Fi as the TV "
                   + "(a guest network or a VPN will hide it), then enter the address by hand.",
                1 => "Found 1 device.",
                _ => $"Found {found.Count} devices."
            };
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Search failed: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnHostEntryCompleted(object? sender, EventArgs e) => OnManualConnectClicked(sender, e);

    private async void OnManualConnectClicked(object? sender, EventArgs e)
    {
        var host = HostEntry.Text?.Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            StatusLabel.Text = "Enter the TV's IP address first.";
            return;
        }

        await ConnectAsync(host, name: null, announceFailure: true);
    }

    private async void OnDeviceSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not DiscoveredDevice device)
            return;

        DeviceList.SelectedItem = null;
        await ConnectAsync(device.Address.ToString(), device.FriendlyName, announceFailure: true);
    }

    private async void OnForgetClicked(object? sender, EventArgs e)
    {
        if (!await DisplayAlertAsync("Forget this TV?",
                "The pairing token is deleted too, so the TV will ask for approval again next time.",
                "Forget", "Cancel"))
        {
            return;
        }

        await _session.DisconnectAsync();
        await _store.ClearAsync();

        HostEntry.Text = null;
        ForgetButton.IsVisible = false;
        StatusLabel.Text = "Forgotten.";
    }

    private async Task ConnectAsync(string host, string? name, bool announceFailure)
    {
        SetBusy(true, $"Connecting to {host}…");

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var connecting = _session.ConnectAsync(host, name, cts.Token);

            // The secure channel does not complete its handshake until someone accepts the
            // TV's on-screen prompt, so say so rather than spinning silently for 45 seconds.
            var announced = await Task.WhenAny(connecting, Task.Delay(TimeSpan.FromSeconds(3), cts.Token));
            if (announced != connecting && _session.State == TvConnectionState.AwaitingApproval)
                StatusLabel.Text = "Accept the “Allow this device?” prompt on the TV.";

            if (await connecting)
            {
                ForgetButton.IsVisible = true;
                await Shell.Current.GoToAsync("remote");
                StatusLabel.Text = null;
                return;
            }

            if (announceFailure)
                StatusLabel.Text = _session.LastError ?? "Could not connect.";
        }
        catch (OperationCanceledException)
        {
            if (announceFailure)
                StatusLabel.Text = "Timed out. The TV may be off, or nobody accepted the prompt.";
        }
        catch (Exception ex) when (announceFailure)
        {
            StatusLabel.Text = ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy, string? status = null)
    {
        Busy.IsRunning = busy;
        Busy.IsVisible = busy;
        SearchButton.IsEnabled = !busy;
        if (status is not null) StatusLabel.Text = status;
    }
}
