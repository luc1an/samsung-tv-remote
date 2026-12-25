using SamsungTv;
using SamsungTv.Discovery;
using SamsungTv.Remote;

namespace SamsungTv.App.Services;

/// <summary>What the UI needs to know about the channel, without touching sockets.</summary>
public enum TvConnectionState
{
    Disconnected,
    Connecting,
    /// <summary>Secure channel opened; the TV is showing its "allow this device?" prompt.</summary>
    AwaitingApproval,
    Connected,
    Failed
}

/// <summary>
/// The app's single live conversation with one TV: an app-lifetime object that owns the
/// WebSocket, re-opens it when the TV drops it, and persists the pairing token.
///
/// Sockets are serialised through one gate. The remote-control channel is a single duplex
/// connection with no request ids, so two overlapping callers would read each other's replies
/// — which is how a key press ends up consuming the installed-app list.
/// </summary>
public sealed class TvSession : IAsyncDisposable
{
    private readonly DeviceStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private SamsungTvClient? _tv;
    private RemoteControlClient? _remote;

    public TvSession(DeviceStore store) => _store = store;

    public string? Host { get; private set; }
    public string? Name { get; private set; }
    public TvConnectionState State { get; private set; } = TvConnectionState.Disconnected;
    public string? LastError { get; private set; }

    /// <summary>Raised on the state transitions the UI shows. Marshal to the UI thread yourself.</summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// Finds Samsung sets on the LAN. Android needs a multicast lock held across the whole
    /// search or no reply is ever delivered; see <see cref="MulticastLease"/>.
    /// </summary>
    public static async Task<IReadOnlyList<DiscoveredDevice>> DiscoverAsync(
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        using var lease = MulticastLease.Acquire();
        return await SsdpDiscovery.SearchAsync(
            timeout: timeout ?? TimeSpan.FromSeconds(5), ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Points the session at a TV and opens the remote-control channel. A saved token skips
    /// the on-screen prompt; without one the TV will not complete the handshake until someone
    /// accepts it, so give this a generous timeout.
    /// </summary>
    public async Task<bool> ConnectAsync(string host, string? name = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CloseChannelAsync().ConfigureAwait(false);

            Host = host;
            Name = name ?? _store.Name;
            SetState(TvConnectionState.Connecting);

            _tv = new SamsungTvClient(host);

            // Device info is cheap, proves the TV is awake, and carries the MAC that
            // Wake-on-LAN needs later — worth doing before the WebSocket dance.
            try
            {
                var info = await _tv.GetDeviceInfoAsync(ct).ConfigureAwait(false);
                if (info?.Device is { } device)
                {
                    Name = device.Name ?? Name;
                    if (!string.IsNullOrWhiteSpace(device.WifiMac))
                        _store.MacAddress = device.WifiMac;
                }
            }
            catch (Exception)
            {
                // Some firmware does not serve /api/v2/. Not fatal; the channel may still open.
            }

            var connected = await OpenChannelAsync(ct).ConfigureAwait(false);
            if (!connected)
                return false;

            _store.Host = host;
            _store.Name = Name;
            SetState(TvConnectionState.Connected);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Re-opens a saved TV on launch. Returns false when nothing is remembered.</summary>
    public Task<bool> ReconnectSavedAsync(CancellationToken ct = default) =>
        _store.Host is { } host
            ? ConnectAsync(host, _store.Name, ct)
            : Task.FromResult(false);

    public Task SendKeyAsync(string key, CancellationToken ct = default) =>
        WithChannelAsync((remote, token) => remote.SendKeyAsync(key, token), ct);

    public Task SendTextAsync(string text, CancellationToken ct = default) =>
        WithChannelAsync((remote, token) => remote.SendTextAsync(text, token), ct);

    public Task LaunchAppAsync(string appId, CancellationToken ct = default) =>
        WithChannelAsync((remote, token) => remote.LaunchAppAsync(appId, token), ct);

    public Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(CancellationToken ct = default) =>
        WithChannelAsync((remote, token) => remote.GetInstalledAppsAsync(token), ct);

    /// <summary>
    /// Wakes the remembered TV. Needs "Network Standby" on the set, and works far better over
    /// Ethernet than Wi-Fi — a Wi-Fi radio in standby often does not listen for the packet.
    /// </summary>
    public async Task<bool> WakeAsync(CancellationToken ct = default)
    {
        if (_store.MacAddress is not { } mac) return false;

        await SamsungTvClient.WakeAsync(mac, ct).ConfigureAwait(false);
        return true;
    }

    public async Task DisconnectAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseChannelAsync().ConfigureAwait(false);
            SetState(TvConnectionState.Disconnected);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Runs an operation on the channel, re-opening it once if the TV dropped the socket.</summary>
    private async Task WithChannelAsync(Func<RemoteControlClient, CancellationToken, Task> action,
        CancellationToken ct)
    {
        await WithChannelAsync(async (remote, token) =>
        {
            await action(remote, token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<T> WithChannelAsync<T>(Func<RemoteControlClient, CancellationToken, Task<T>> action,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Host is null)
                throw new InvalidOperationException("No TV selected.");

            if (_remote?.IsConnected != true && !await OpenChannelAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException(LastError ?? "Could not open the remote channel.");

            try
            {
                var result = await action(_remote!, ct).ConfigureAwait(false);
                SetState(TvConnectionState.Connected);
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Samsung sets close an idle channel without a close frame, so the first write
                // after a pause fails. One silent reconnect-and-retry is the difference between
                // a remote that works and one the user has to poke twice.
                await CloseChannelAsync().ConfigureAwait(false);

                if (!await OpenChannelAsync(ct).ConfigureAwait(false))
                    throw;

                var result = await action(_remote!, ct).ConfigureAwait(false);
                SetState(TvConnectionState.Connected);
                return result;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Opens the channel. Caller holds the gate.</summary>
    private async Task<bool> OpenChannelAsync(CancellationToken ct)
    {
        if (_tv is null && Host is { } host)
            _tv = new SamsungTvClient(host);

        if (_tv is null) return false;

        var savedToken = await _store.GetTokenAsync().ConfigureAwait(false);
        var remote = _tv.CreateRemote(token: savedToken);

        // Without a token the secure transport stalls on the TV's approval dialog, so tell
        // the UI what it is waiting for instead of letting it look like a hang.
        SetState(savedToken is null ? TvConnectionState.AwaitingApproval : TvConnectionState.Connecting);

        try
        {
            await remote.ConnectAutoAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await remote.DisposeAsync().ConfigureAwait(false);

            LastError = ex switch
            {
                UnauthorizedAccessException => "The TV refused the connection. Accept the prompt on screen, "
                                             + "or clear this app under General > External Device Manager > "
                                             + "Device Connection Manager > Device List.",
                OperationCanceledException => "Timed out waiting for the TV. If it showed a prompt, nobody accepted it.",
                _ => ex.Message
            };

            SetState(TvConnectionState.Failed);
            return false;
        }

        _remote = remote;

        if (!string.IsNullOrWhiteSpace(remote.Token) && remote.Token != savedToken)
            await _store.SetTokenAsync(remote.Token).ConfigureAwait(false);

        LastError = null;
        return true;
    }

    /// <summary>Caller holds the gate.</summary>
    private async Task CloseChannelAsync()
    {
        if (_remote is not null)
        {
            await _remote.DisposeAsync().ConfigureAwait(false);
            _remote = null;
        }
    }

    private void SetState(TvConnectionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        await CloseChannelAsync().ConfigureAwait(false);
        _tv?.Dispose();
        _gate.Dispose();
    }
}
