using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Devices;
using SamsungTv.App.Services;

namespace SamsungTv.App.Pages;

public partial class RemotePage : ContentPage
{
    /// <summary>How long a key must be held before it starts repeating.</summary>
    private static readonly TimeSpan RepeatDelay = TimeSpan.FromMilliseconds(450);

    /// <summary>Gap between repeats. Fast enough to cross a volume range, slow enough to stop on a value.</summary>
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromMilliseconds(180);

    private readonly TvSession _session;
    private CancellationTokenSource? _repeat;

    public RemotePage(TvSession session)
    {
        InitializeComponent();
        _session = session;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _session.StateChanged += OnSessionStateChanged;
        RenderState();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _session.StateChanged -= OnSessionStateChanged;
        StopRepeat();
    }

    private void OnSessionStateChanged(object? sender, EventArgs e) =>
        Dispatcher.Dispatch(RenderState);

    private void RenderState()
    {
        NameLabel.Text = _session.Name ?? _session.Host ?? "No TV";

        (StateLabel.Text, var dot) = _session.State switch
        {
            TvConnectionState.Connected => (_session.Host, (Color)Application.Current!.Resources["Good"]),
            TvConnectionState.Connecting => ("Connecting…", (Color)Application.Current!.Resources["InkMuted"]),
            TvConnectionState.AwaitingApproval => ("Waiting for approval on the TV", (Color)Application.Current!.Resources["Accent"]),
            TvConnectionState.Failed => ("Not connected", (Color)Application.Current!.Resources["Danger"]),
            _ => ("Not connected", (Color)Application.Current!.Resources["InkMuted"])
        };

        StateDot.Fill = new SolidColorBrush(dot);
    }

    private async void OnKeyClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { CommandParameter: string key })
            return;

        await SendKeyAsync(key);
    }

    // --- press-and-hold repeat, for the volume and channel rockers -------------------------
    // These buttons deliberately have no Clicked handler: Pressed fires the first key itself,
    // so wiring both would send every press twice.

    private void OnRepeatPressed(object? sender, EventArgs e)
    {
        if (sender is not Button { CommandParameter: string key })
            return;

        StopRepeat();

        var cts = new CancellationTokenSource();
        _repeat = cts;
        _ = RepeatAsync(key, cts);
    }

    private void OnRepeatReleased(object? sender, EventArgs e) => StopRepeat();

    private async Task RepeatAsync(string key, CancellationTokenSource cts)
    {
        try
        {
            // The first press lands immediately; holding is what starts the repeat.
            await SendKeyAsync(key, cts.Token);
            await Task.Delay(RepeatDelay, cts.Token);

            while (!cts.IsCancellationRequested)
            {
                await SendKeyAsync(key, cts.Token);
                await Task.Delay(RepeatInterval, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Finger lifted.
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void StopRepeat()
    {
        // Only cancelled here; RepeatAsync owns disposal, so a release during an in-flight
        // send cannot dispose the token source out from under it.
        var running = Interlocked.Exchange(ref _repeat, null);
        running?.Cancel();
    }

    // ---------------------------------------------------------------------------------------

    private async void OnKeyboardClicked(object? sender, EventArgs e)
    {
        var text = await DisplayPromptAsync(
            "Send text",
            "Typed into whatever field is focused on the TV — a search box, a login form.",
            accept: "Send", cancel: "Cancel", maxLength: 200);

        if (string.IsNullOrEmpty(text))
            return;

        await RunAsync(ct => _session.SendTextAsync(text, ct));
    }

    private async void OnAppsClicked(object? sender, EventArgs e) =>
        await Shell.Current.GoToAsync("apps");

    private async void OnDevicesClicked(object? sender, EventArgs e) =>
        await Shell.Current.GoToAsync("//connect");

    private void OnNumbersClicked(object? sender, EventArgs e)
    {
        NumberPad.IsVisible = !NumberPad.IsVisible;
        NumbersToggle.BackgroundColor = NumberPad.IsVisible
            ? (Color)Application.Current!.Resources["Accent"]
            : (Color)Application.Current!.Resources["PanelRaised"];
    }

    private async Task SendKeyAsync(string key, CancellationToken ct = default)
    {
        // A remote with no tactile feedback needs some: without it there is no way to tell a
        // press that landed from one the finger missed.
        try
        {
            HapticFeedback.Default.Perform(HapticFeedbackType.Click);
        }
        catch (Exception)
        {
            // No vibrator, permission refused, OEM quirk — a buzz that does not happen must
            // never stop the key from being sent. Deliberately broader than
            // FeatureNotSupportedException: MAUI throws PermissionException here too.
        }

        await RunAsync(token => _session.SendKeyAsync(key, token), ct);
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));

            await action(timeout.Token);
            ShowError(null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelled by a key release, not a failure.
        }
        catch (OperationCanceledException)
        {
            ShowError("The TV stopped responding.");
        }
        catch (Exception ex)
        {
            ShowError(_session.LastError ?? ex.Message);
        }
        finally
        {
            RenderState();
        }
    }

    private void ShowError(string? message)
    {
        ErrorLabel.Text = message;
        ErrorLabel.IsVisible = message is not null;
    }
}
