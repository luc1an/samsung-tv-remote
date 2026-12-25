using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace SamsungTv.FakeTv;

/// <summary>
/// The samsung.remote.control WebSocket channel. Served here over ws:// on 8001 — the legacy
/// transport, which on msfVersion 2.1.0 needs no token and raises no on-screen prompt. The
/// secure wss:// transport on 8002 is deliberately not implemented: it would need a self-signed
/// certificate and would only exercise TLS, which is the one part of this protocol that is
/// somebody else's well-tested code. Use --require-approval to rehearse a rejection instead.
/// </summary>
public sealed class ChannelFace(FakeTvState state, FakeTvOptions options)
{
    public async Task HandleAsync(HttpListenerContext context)
    {
        if (!context.Request.IsWebSocketRequest)
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            context.Response.Close();
            return;
        }

        var name = DecodeName(context.Request.QueryString["name"]);
        Log.Channel($"open from \"{name}\" ({context.Request.Url?.PathAndQuery})");

        var socket = (await context.AcceptWebSocketAsync(subProtocol: null)).WebSocket;

        try
        {
            if (options.RequireApproval)
            {
                // What an unpaired set does: holds the socket open while the dialog sits on
                // screen, then refuses. The delay is the point — it is what makes callers that
                // connect without a timeout hang.
                Log.Quirk("--require-approval: holding the channel for 3s, then rejecting, as a "
                        + "TV does when nobody accepts the on-screen prompt.");
                await Task.Delay(TimeSpan.FromSeconds(3));
                await SendAsync(socket, new { @event = "ms.channel.unauthorized" });
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "denied", CancellationToken.None);
                return;
            }

            // A token is issued even on the legacy transport, so a client's save-the-token path
            // gets exercised without needing the secure one.
            await SendAsync(socket, new
            {
                @event = "ms.channel.connect",
                data = new
                {
                    clients = new[]
                    {
                        new { id = "fake-client", connectTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), deviceName = name }
                    },
                    id = "fake-client",
                    token = "11223344"
                }
            });

            await PumpAsync(socket);
        }
        catch (WebSocketException ex)
        {
            Log.Channel($"closed abruptly: {ex.WebSocketErrorCode}");
        }
        finally
        {
            Log.Channel("closed");
            socket.Dispose();
        }
    }

    private async Task PumpAsync(WebSocket socket)
    {
        var buffer = new byte[32 * 1024];

        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                return;
            }

            var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
            Log.Channel($"recv {text}");

            JsonDocument message;
            try
            {
                message = JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                Log.Warn("frame was not JSON; a real set ignores it silently");
                continue;
            }

            using (message)
                await DispatchAsync(socket, message.RootElement);
        }
    }

    private async Task DispatchAsync(WebSocket socket, JsonElement root)
    {
        var method = root.TryGetProperty("method", out var m) ? m.GetString() : null;
        if (!root.TryGetProperty("params", out var parameters))
            return;

        switch (method)
        {
            case "ms.remote.control":
                HandleRemoteControl(parameters);
                return;

            case "ms.channel.emit":
                await HandleEmitAsync(socket, parameters);
                return;

            default:
                Log.Warn($"unknown method \"{method}\"; ignored, as the TV would");
                return;
        }
    }

    private void HandleRemoteControl(JsonElement parameters)
    {
        var type = parameters.TryGetProperty("TypeOfRemote", out var t) ? t.GetString() : null;
        var cmd = parameters.TryGetProperty("Cmd", out var c) ? c.GetString() : null;

        switch (type)
        {
            case "SendRemoteKey":
                var key = parameters.TryGetProperty("DataOfCmd", out var d) ? d.GetString() : null;
                Log.State($"key {key}");
                if (key == "KEY_POWER")
                    state.TogglePower();
                return;

            case "SendInputString":
                // The text is base64 in Cmd, with DataOfCmd naming the encoding.
                var decoded = cmd is null ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(cmd));
                Log.State($"typed \"{decoded}\"");
                return;

            case "SendInputEnd":
                Log.State("input committed");
                return;

            default:
                Log.Warn($"unknown TypeOfRemote \"{type}\"");
                return;
        }
    }

    private async Task HandleEmitAsync(WebSocket socket, JsonElement parameters)
    {
        var name = parameters.TryGetProperty("event", out var e) ? e.GetString() : null;

        switch (name)
        {
            case "ed.installedApp.get":
                // Interleave an unrelated event first. A real set does this, and a client that
                // assumes the next frame is its answer breaks here rather than in the field.
                await SendAsync(socket, new
                {
                    @event = "ms.channel.clientConnect",
                    data = new { id = "another-client" }
                });

                await SendAsync(socket, new
                {
                    @event = "ed.installedApp.get",
                    from = "host",
                    data = new
                    {
                        data = state.Apps.Select(app => new
                        {
                            appId = app.AppId,
                            name = app.Name,
                            app_type = app.AppType,
                            is_lock = app.IsLocked
                        })
                    }
                });
                return;

            case "ed.apps.launch":
                var appId = parameters.TryGetProperty("data", out var data)
                            && data.TryGetProperty("appId", out var id)
                    ? id.GetString()
                    : null;

                var target = appId is null ? null : state.FindByAppId(appId);
                if (target is null)
                {
                    // No error comes back for an unknown id. The launch simply does not happen.
                    Log.Quirk($"launch of unknown appId \"{appId}\" is silently dropped.");
                    return;
                }

                target.IsRunning = true;
                Log.State($"launched {target.Name} ({target.AppId})");
                return;

            default:
                Log.Warn($"unknown event \"{name}\"");
                return;
        }
    }

    private static string DecodeName(string? name64)
    {
        if (string.IsNullOrWhiteSpace(name64))
            return "(unnamed)";

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(name64));
        }
        catch (FormatException)
        {
            return $"(not base64: {name64})";
        }
    }

    private static Task SendAsync(WebSocket socket, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        Log.Channel($"send {json}");
        return socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true,
            CancellationToken.None);
    }
}
