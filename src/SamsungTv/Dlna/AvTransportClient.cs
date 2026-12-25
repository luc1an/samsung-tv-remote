using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;

namespace SamsungTv.Dlna;

/// <summary>Playback state reported by GetTransportInfo.</summary>
public sealed record TransportInfo(string State, string Status, string Speed)
{
    public bool IsPlaying => State is "PLAYING";
    public bool IsStopped => State is "STOPPED" or "NO_MEDIA_PRESENT";
    public override string ToString() => $"{State} (status {Status}, speed {Speed})";
}

/// <summary>
/// UPnP AV / AVTransport:1 client — the properly specified way to push media at the TV.
/// Unlike Samsung's own API this follows a published service template, and the TV hosts its
/// own machine-readable contract at http://{host}:9197/AVTransport_1.xml.
/// </summary>
public sealed class AvTransportClient
{
    private const string ServiceType = "urn:schemas-upnp-org:service:AVTransport:1";

    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Service = ServiceType;
    private static readonly XNamespace Didl = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";

    private readonly HttpClient _http;
    private readonly string _controlUrl;

    public AvTransportClient(string host, HttpClient http, int port = 9197,
        string controlPath = "/upnp/control/AVTransport1")
    {
        _http = http;
        _controlUrl = $"http://{host}:{port}{controlPath}";
    }

    /// <summary>
    /// Loads a media URL into the renderer. Samsung sets are fussy here: most 2016 firmware
    /// refuses to play unless CurrentURIMetaData carries valid DIDL-Lite, so metadata is built
    /// rather than left empty.
    /// </summary>
    public Task SetUriAsync(string mediaUrl, string title = "Video", string? mimeType = null,
        CancellationToken ct = default)
    {
        var mime = mimeType ?? GuessMimeType(mediaUrl);

        return InvokeAsync("SetAVTransportURI", ct,
            new XElement("InstanceID", 0),
            new XElement("CurrentURI", mediaUrl),
            // Assigning the DIDL as an element value escapes it, which is what the spec wants.
            new XElement("CurrentURIMetaData", BuildDidl(mediaUrl, title, mime)));
    }

    public Task PlayAsync(CancellationToken ct = default) =>
        InvokeAsync("Play", ct, new XElement("InstanceID", 0), new XElement("Speed", 1));

    public Task PauseAsync(CancellationToken ct = default) =>
        InvokeAsync("Pause", ct, new XElement("InstanceID", 0));

    public Task StopAsync(CancellationToken ct = default) =>
        InvokeAsync("Stop", ct, new XElement("InstanceID", 0));

    /// <summary>Seeks to an absolute position, formatted as the spec's REL_TIME (H:MM:SS).</summary>
    public Task SeekAsync(TimeSpan position, CancellationToken ct = default) =>
        InvokeAsync("Seek", ct,
            new XElement("InstanceID", 0),
            new XElement("Unit", "REL_TIME"),
            new XElement("Target", $"{(int)position.TotalHours}:{position.Minutes:D2}:{position.Seconds:D2}"));

    public async Task<TransportInfo> GetTransportInfoAsync(CancellationToken ct = default)
    {
        var response = await InvokeAsync("GetTransportInfo", ct, new XElement("InstanceID", 0))
            .ConfigureAwait(false);

        string Value(string name) =>
            response.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? "";

        return new TransportInfo(
            State: Value("CurrentTransportState"),
            Status: Value("CurrentTransportStatus"),
            Speed: Value("CurrentSpeed"));
    }

    /// <summary>Convenience: load a URL and immediately start playback.</summary>
    public async Task PlayUrlAsync(string mediaUrl, string title = "Video", string? mimeType = null,
        CancellationToken ct = default)
    {
        await SetUriAsync(mediaUrl, title, mimeType, ct).ConfigureAwait(false);
        await PlayAsync(ct).ConfigureAwait(false);
    }

    private async Task<XElement> InvokeAsync(string action, CancellationToken ct, params XElement[] arguments)
    {
        var envelope = new XDocument(
            new XElement(Soap + "Envelope",
                new XAttribute(XNamespace.Xmlns + "s", Soap.NamespaceName),
                new XAttribute(Soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
                new XElement(Soap + "Body",
                    new XElement(Service + action,
                        new XAttribute(XNamespace.Xmlns + "u", ServiceType),
                        arguments))));

        using var request = new HttpRequestMessage(HttpMethod.Post, _controlUrl)
        {
            Content = new StringContent(envelope.Declaration + envelope.ToString(), Encoding.UTF8)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/xml") { CharSet = "utf-8" };
        // SOAPACTION must be quoted, or the renderer returns 401/412.
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{ServiceType}#{action}\"");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            // UPnP reports failures as a SOAP Fault carrying a numeric errorCode.
            var code = XDocument.Parse(body).Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "errorCode")?.Value;
            throw new InvalidOperationException(
                $"{action} failed: HTTP {(int)response.StatusCode}{(code is null ? "" : $", UPnP error {code}")}");
        }

        return XDocument.Parse(body).Root ?? throw new InvalidOperationException("Empty SOAP response.");
    }

    private static string BuildDidl(string url, string title, string mime)
    {
        var didl = new XElement(Didl + "DIDL-Lite",
            new XAttribute(XNamespace.Xmlns + "dc", Dc.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "upnp", Upnp.NamespaceName),
            new XElement(Didl + "item",
                new XAttribute("id", "0"),
                new XAttribute("parentID", "-1"),
                new XAttribute("restricted", "1"),
                new XElement(Dc + "title", title),
                new XElement(Upnp + "class", mime.StartsWith("audio", StringComparison.Ordinal)
                    ? "object.item.audioItem.musicTrack"
                    : "object.item.videoItem"),
                new XElement(Didl + "res",
                    new XAttribute("protocolInfo", $"http-get:*:{mime}:*"),
                    url)));

        return didl.ToString(SaveOptions.DisableFormatting);
    }

    private static string GuessMimeType(string url) =>
        Path.GetExtension(new Uri(url, UriKind.RelativeOrAbsolute).IsAbsoluteUri
            ? new Uri(url).AbsolutePath
            : url).ToLowerInvariant() switch
        {
            ".mkv" => "video/x-matroska",
            ".mp4" or ".m4v" => "video/mp4",
            ".avi" => "video/x-msvideo",
            ".ts" => "video/mp2t",
            ".mov" => "video/quicktime",
            ".mp3" => "audio/mpeg",
            ".flac" => "audio/flac",
            _ => "video/mp4"
        };
}
