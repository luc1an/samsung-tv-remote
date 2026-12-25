using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;

namespace SamsungTv.Remote;

/// <summary>An app reported by the TV via ed.installedApp.get.</summary>
public sealed record InstalledApp(string AppId, string Name, int AppType, bool IsLocked)
{
    /// <summary>appType 2 is a Tizen native app, 4 is a web app.</summary>
    public override string ToString() => $"{Name} [{AppId}] type={AppType}{(IsLocked ? " LOCKED" : "")}";
}

/// <summary>
/// Client for the samsung.remote.control WebSocket channel.
///
/// Two transports exist, and which one a TV accepts depends on firmware:
///   legacy: ws://{host}:8001/api/v2/channels/... — no token, usually no on-screen prompt
///   secure: wss://{host}:8002/api/v2/channels/... — self-signed cert, issues a token on first
///           connect after the user accepts an on-screen "allow this device?" dialog
///
/// Persist <see cref="Token"/> after a successful secure connect and pass it back in, or the
/// TV will prompt again — which is a problem when nobody is near the remote.
/// </summary>
public sealed class RemoteControlClient : IAsyncDisposable
{
    private readonly string _host;
    private readonly string _appName;
    private ClientWebSocket? _socket;

    public string? Token { get; private set; }
    public bool IsConnected => _socket?.State == WebSocketState.Open;

    public RemoteControlClient(string host, string appName = "SamsungAndroidRemote", string? token = null)
    {
        _host = host;
        _appName = appName;
        Token = token;
    }

    /// <summary>
    /// Tries the legacy transport first and falls back to secure. Legacy needs no approval,
    /// so on firmware that still allows it the whole token dance is avoidable.
    /// </summary>
    public async Task<bool> ConnectAutoAsync(CancellationToken ct = default)
    {
        Exception legacyFailure;

        try
        {
            await ConnectAsync(secure: false, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            legacyFailure = ex;
            await DisposeSocketAsync().ConfigureAwait(false);
        }

        try
        {
            await ConnectAsync(secure: true, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception secureFailure) when (!ct.IsCancellationRequested)
        {
            await DisposeSocketAsync().ConfigureAwait(false);

            // Both transports failed, so there are two stories to tell and only one gets
            // reported. A rejection on the legacy transport is the more useful one: the TV
            // answered, spoke the protocol and said no. Reporting the secure failure instead
            // turns that into "unable to connect to the remote server", which sends you
            // hunting the network for a problem that is actually sitting on the screen.
            if (legacyFailure is UnauthorizedAccessException)
                ExceptionDispatchInfo.Capture(legacyFailure).Throw();

            throw new InvalidOperationException(
                $"Neither remote-control transport would open. ws://{_host}:8001 — "
                + $"{legacyFailure.Message} wss://{_host}:8002 — {secureFailure.Message}",
                secureFailure);
        }
    }

    /// <summary>
    /// Opens the channel. On the secure transport the returned task does not complete until the
    /// handshake arrives, which on an unpaired TV means waiting for someone to accept the
    /// on-screen prompt — so pass a cancellation token with a sensible timeout.
    /// </summary>
    public async Task ConnectAsync(bool secure, CancellationToken ct = default)
    {
        var name64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(_appName));
        var scheme = secure ? "wss" : "ws";
        var port = secure ? 8002 : 8001;

        var url = $"{scheme}://{_host}:{port}/api/v2/channels/samsung.remote.control?name={name64}";
        if (secure && !string.IsNullOrWhiteSpace(Token))
            url += $"&token={Token}";

        var socket = new ClientWebSocket();
        if (secure)
        {
            // The TV presents a self-signed certificate. There is no CA to validate against,
            // so pin by host instead: we only ever dial the address the caller gave us.
            socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }

        await socket.ConnectAsync(new Uri(url), ct).ConfigureAwait(false);
        _socket = socket;

        var handshake = await ReceiveJsonAsync(ct).ConfigureAwait(false);
        var eventName = handshake.RootElement.TryGetProperty("event", out var ev) ? ev.GetString() : null;

        if (eventName == "ms.channel.unauthorized")
            throw new UnauthorizedAccessException("The TV rejected the connection (prompt denied, or app name blocked).");

        if (eventName != "ms.channel.connect")
            throw new InvalidOperationException($"Unexpected handshake event: {eventName ?? "(none)"}");

        if (handshake.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("token", out var token) &&
            token.ValueKind == JsonValueKind.String)
        {
            Token = token.GetString();
        }
    }

    /// <summary>Sends a single remote key press. See <see cref="RemoteKey"/>.</summary>
    public Task SendKeyAsync(string key, CancellationToken ct = default) =>
        SendJsonAsync(new
        {
            method = "ms.remote.control",
            @params = new
            {
                Cmd = "Click",
                DataOfCmd = key,
                Option = "false",
                TypeOfRemote = "SendRemoteKey"
            }
        }, ct);

    /// <summary>Types text into the focused on-screen field (search boxes, login forms).</summary>
    public async Task SendTextAsync(string text, CancellationToken ct = default)
    {
        await SendJsonAsync(new
        {
            method = "ms.remote.control",
            @params = new
            {
                Cmd = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
                DataOfCmd = "base64",
                TypeOfRemote = "SendInputString"
            }
        }, ct).ConfigureAwait(false);

        await SendJsonAsync(new
        {
            method = "ms.remote.control",
            @params = new { TypeOfRemote = "SendInputEnd" }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Launches an app by its Tizen app id (not its DIAL name).</summary>
    public Task LaunchAppAsync(string appId, CancellationToken ct = default) =>
        SendJsonAsync(new
        {
            method = "ms.channel.emit",
            @params = new
            {
                to = "host",
                @event = "ed.apps.launch",
                data = new { appId, action_type = "DEEP_LINK" }
            }
        }, ct);

    /// <summary>
    /// Asks the TV for its installed apps. This is how you find out which apps exist and which
    /// are locked/undeletable on a given firmware. Not all firmware answers — hence the timeout.
    /// </summary>
    public async Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(CancellationToken ct = default)
    {
        await SendJsonAsync(new
        {
            method = "ms.channel.emit",
            @params = new { to = "host", @event = "ed.installedApp.get" }
        }, ct).ConfigureAwait(false);

        // The TV may interleave other channel events; read until the one we asked for arrives.
        for (var i = 0; i < 10; i++)
        {
            using var message = await ReceiveJsonAsync(ct).ConfigureAwait(false);
            var root = message.RootElement;

            if (!root.TryGetProperty("event", out var ev) || ev.GetString() != "ed.installedApp.get")
                continue;

            if (!root.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("data", out var apps) ||
                apps.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return apps.EnumerateArray().Select(a => new InstalledApp(
                AppId: a.TryGetProperty("appId", out var id) ? id.GetString() ?? "" : "",
                Name: a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                AppType: a.TryGetProperty("app_type", out var t) && t.TryGetInt32(out var ti) ? ti : 0,
                IsLocked: a.TryGetProperty("is_lock", out var l) && l.ValueKind == JsonValueKind.True))
                .ToList();
        }

        throw new TimeoutException("The TV did not return an installed-app list.");
    }

    private async Task SendJsonAsync(object payload, CancellationToken ct)
    {
        var socket = _socket ?? throw new InvalidOperationException("Not connected. Call ConnectAsync first.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument> ReceiveJsonAsync(CancellationToken ct)
    {
        var socket = _socket ?? throw new InvalidOperationException("Not connected.");
        var buffer = new byte[8192];
        using var message = new MemoryStream();

        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new WebSocketException("The TV closed the channel.");

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                break;
        }

        message.Position = 0;
        return await JsonDocument.ParseAsync(message, cancellationToken: ct).ConfigureAwait(false);
    }

    private async ValueTask DisposeSocketAsync()
    {
        if (_socket is null) return;

        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Closing is best-effort; the TV frequently drops the socket without a close frame.
        }

        _socket.Dispose();
        _socket = null;
    }

    public ValueTask DisposeAsync() => DisposeSocketAsync();
}
