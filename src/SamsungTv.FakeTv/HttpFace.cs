using System.Net;
using System.Text;
using System.Xml.Linq;

namespace SamsungTv.FakeTv;

/// <summary>
/// Port 8001: the three things a Samsung set serves over plain HTTP — the undocumented
/// /api/v2/ device info, DIAL 2.0 app control, and the WebSocket remote-control channel.
/// </summary>
public sealed class HttpFace(FakeTvState state, FakeTvOptions options) : IDisposable
{
    private static readonly XNamespace DialNs = "urn:dial-multiscreen-org:schemas:dial";

    private readonly HttpListener _listener = new();

    public void Start()
    {
        _listener.Prefixes.Add($"http://{options.Bind}:{options.HttpPort}/");
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (!_listener.IsListening)
            {
                return;
            }

            _ = Task.Run(() => RouteAsync(context));
        }
    }

    private async Task RouteAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var path = request.Url?.AbsolutePath ?? "/";

        try
        {
            if (path.StartsWith("/api/v2/channels/", StringComparison.Ordinal))
            {
                await new ChannelFace(state, options).HandleAsync(context);
                return;
            }

            Log.Http($"{request.HttpMethod} {request.Url}");

            if (path is "/api/v2/" or "/api/v2")
            {
                await WriteJsonAsync(context, DeviceInfoJson());
                return;
            }

            // Reproduced on purpose: this endpoint is a 404 on 2016 firmware and works on
            // 2020+. Code that enumerates apps here instead of over the channel must fail
            // against this fake, or the fake is lying about which TV it is.
            if (path is "/api/v2/applications" or "/api/v2/applications/")
            {
                Log.Quirk("/api/v2/applications -> 404. Enumerate apps over the WebSocket "
                        + "channel with ed.installedApp.get instead.");
                await WriteStatusAsync(context, HttpStatusCode.NotFound);
                return;
            }

            if (path.StartsWith("/ws/apps/", StringComparison.Ordinal))
            {
                await HandleDialAsync(context, path);
                return;
            }

            await WriteStatusAsync(context, HttpStatusCode.NotFound);
        }
        catch (Exception ex)
        {
            Log.Warn($"{request.HttpMethod} {path}: {ex.GetType().Name}: {ex.Message}");
            try { context.Response.Abort(); } catch (Exception) { /* client already gone */ }
        }
    }

    // --- DIAL ----------------------------------------------------------------------------

    private async Task HandleDialAsync(HttpListenerContext context, string path)
    {
        var segments = path["/ws/apps/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            await WriteStatusAsync(context, HttpStatusCode.NotFound);
            return;
        }

        var app = state.FindByDialName(Uri.UnescapeDataString(segments[0]));
        var isRunResource = segments.Length > 1 && segments[1] == "run";

        if (app is null)
        {
            Log.Dial($"{segments[0]} is not installed -> 404");
            await WriteStatusAsync(context, HttpStatusCode.NotFound);
            return;
        }

        switch (context.Request.HttpMethod)
        {
            case "GET" when !isRunResource:
                Log.Dial($"status of {app.DialName}: {(app.IsRunning ? "running" : "stopped")}");
                await WriteXmlAsync(context, AppStatusXml(app));
                return;

            case "POST" when !isRunResource:
                app.IsRunning = true;
                Log.Dial($"launched {app.DialName}");
                context.Response.AddHeader("LOCATION",
                    $"http://{options.AdvertisedAddress}:{options.HttpPort}/ws/apps/{app.DialName}/run");
                await WriteStatusAsync(context, HttpStatusCode.Created);
                return;

            // DELETE targets the *run* resource, not the app. A DELETE on the app itself is
            // uninstallation in DIAL terms, which no Samsung set permits.
            case "DELETE" when isRunResource:
                if (!app.IsRunning)
                {
                    Log.Dial($"{app.DialName} was not running -> 404");
                    await WriteStatusAsync(context, HttpStatusCode.NotFound);
                    return;
                }

                app.IsRunning = false;
                Log.Dial($"stopped {app.DialName}");
                await WriteStatusAsync(context, HttpStatusCode.OK);
                return;

            default:
                await WriteStatusAsync(context, HttpStatusCode.MethodNotAllowed);
                return;
        }
    }

    private static XDocument AppStatusXml(FakeApp app) => new(
        new XElement(DialNs + "service",
            new XAttribute("dialVer", "2.1"),
            new XElement(DialNs + "name", app.DialName),
            new XElement(DialNs + "options", new XAttribute("allowStop", "true")),
            new XElement(DialNs + "state", app.IsRunning ? "running" : "stopped"),
            new XElement(DialNs + "version", "1.0")));

    // --- /api/v2/ --------------------------------------------------------------------------

    private string DeviceInfoJson()
    {
        // Booleans come back as strings here. That is not a transcription mistake: the real
        // endpoint really does serialise them that way, which is why DeviceDetails parses them
        // as strings.
        var device = new
        {
            id = state.Id,
            name = options.Name,
            version = "2.1.0",
            device = new
            {
                type = "Samsung SmartTV",
                model = options.Model,
                modelName = options.ModelName,
                name = options.Name,
                ip = options.AdvertisedAddress,
                wifiMac = options.MacAddress,
                networkType = "wired",
                resolution = "3840x2160",
                countryCode = "RO",
                msfVersion = "2.1.0",
                developerMode = "0",
                PowerState = state.IsOn ? "on" : "standby",
                OS = "Tizen",
                TokenAuthSupport = "true",
                VoiceSupport = "true",
                FrameTVSupport = "false"
            }
        };

        return System.Text.Json.JsonSerializer.Serialize(device);
    }

    // --- plumbing ----------------------------------------------------------------------------

    private static Task WriteJsonAsync(HttpListenerContext context, string json) =>
        WriteAsync(context, "application/json", Encoding.UTF8.GetBytes(json));

    private static Task WriteXmlAsync(HttpListenerContext context, XDocument xml) =>
        WriteAsync(context, "text/xml; charset=utf-8",
            Encoding.UTF8.GetBytes(xml.Declaration + xml.ToString()));

    private static async Task WriteAsync(HttpListenerContext context, string contentType, byte[] body)
    {
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = body.Length;
        await context.Response.OutputStream.WriteAsync(body);
        context.Response.Close();
    }

    private static Task WriteStatusAsync(HttpListenerContext context, HttpStatusCode status)
    {
        context.Response.StatusCode = (int)status;
        context.Response.ContentLength64 = 0;
        context.Response.Close();
        return Task.CompletedTask;
    }

    public void Dispose() => ((IDisposable)_listener).Dispose();
}
