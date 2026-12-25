using System.Net;
using System.Text;
using System.Xml.Linq;

namespace SamsungTv.FakeTv;

/// <summary>
/// Port 9197: UPnP AV. Serves the device and service descriptions a control point fetches, and
/// answers SOAP calls on AVTransport:1.
/// </summary>
public sealed class UpnpFace(FakeTvState state, FakeTvOptions options) : IDisposable
{
    public const string ServiceType = "urn:schemas-upnp-org:service:AVTransport:1";
    public const string DeviceType = "urn:schemas-upnp-org:device:MediaRenderer:1";
    public const string DescriptionPath = "/dmr.xml";

    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Service = ServiceType;
    private static readonly XNamespace Device = "urn:schemas-upnp-org:device-1-0";
    private static readonly XNamespace Scpd = "urn:schemas-upnp-org:service-1-0";
    private static readonly XNamespace Control = "urn:schemas-upnp-org:control-1-0";

    private readonly HttpListener _listener = new();

    public void Start()
    {
        _listener.Prefixes.Add($"http://{options.Bind}:{options.UpnpPort}/");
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
        var path = context.Request.Url?.AbsolutePath ?? "/";

        try
        {
            switch (context.Request.HttpMethod, path)
            {
                case ("GET", DescriptionPath):
                    Log.Upnp($"GET {path} (device description)");
                    await WriteXmlAsync(context, DeviceDescription());
                    return;

                case ("GET", "/AVTransport_1.xml"):
                    Log.Upnp($"GET {path} (service description)");
                    await WriteXmlAsync(context, ServiceDescription());
                    return;

                case ("POST", "/upnp/control/AVTransport1"):
                    await HandleSoapAsync(context);
                    return;

                default:
                    Log.Upnp($"{context.Request.HttpMethod} {path} -> 404");
                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                    context.Response.Close();
                    return;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"upnp {path}: {ex.GetType().Name}: {ex.Message}");
            try { context.Response.Abort(); } catch (Exception) { /* client already gone */ }
        }
    }

    private async Task HandleSoapAsync(HttpListenerContext context)
    {
        var soapAction = context.Request.Headers["SOAPACTION"];

        if (string.IsNullOrWhiteSpace(soapAction))
        {
            Log.Warn("SOAP call with no SOAPACTION header -> 412");
            await WriteStatusAsync(context, HttpStatusCode.PreconditionFailed);
            return;
        }

        // Reproduced on purpose: the header is specified as a quoted string, and a renderer
        // that gets it bare rejects the call outright rather than guessing.
        if (!soapAction.StartsWith('"') || !soapAction.EndsWith('"'))
        {
            Log.Quirk($"SOAPACTION was not quoted ({soapAction}) -> 401. It must be sent as "
                    + "\"urn:schemas-upnp-org:service:AVTransport:1#Action\".");
            await WriteStatusAsync(context, HttpStatusCode.Unauthorized);
            return;
        }

        var action = soapAction.Trim('"').Split('#').Last();

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();
        var envelope = XDocument.Parse(body);

        string Argument(string name) => envelope.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? "";

        Log.Upnp($"{action}");

        switch (action)
        {
            case "SetAVTransportURI":
                state.SetUri(Argument("CurrentURI"), Argument("CurrentURIMetaData"));
                await WriteSoapAsync(context, action);
                return;

            case "Play":
                state.Play();
                await WriteSoapAsync(context, action);
                return;

            case "Pause":
                state.Pause();
                await WriteSoapAsync(context, action);
                return;

            case "Stop":
                state.StopPlayback();
                await WriteSoapAsync(context, action);
                return;

            case "Seek":
                state.Seek(ParseRelTime(Argument("Target")));
                await WriteSoapAsync(context, action);
                return;

            case "GetTransportInfo":
                await WriteSoapAsync(context, action,
                    new XElement("CurrentTransportState", state.TransportState),
                    new XElement("CurrentTransportStatus", "OK"),
                    new XElement("CurrentSpeed", "1"));
                return;

            case "GetPositionInfo":
                await WriteSoapAsync(context, action,
                    new XElement("Track", state.CurrentUri is null ? "0" : "1"),
                    new XElement("TrackDuration", "0:00:00"),
                    new XElement("TrackURI", state.CurrentUri ?? ""),
                    new XElement("RelTime", $"{(int)state.Position.TotalHours}:{state.Position.Minutes:D2}:{state.Position.Seconds:D2}"),
                    new XElement("AbsTime", "0:00:00"));
                return;

            default:
                Log.Warn($"unimplemented action {action} -> UPnP error 401");
                await WriteFaultAsync(context, 401, "Invalid Action");
                return;
        }
    }

    private static TimeSpan ParseRelTime(string value) =>
        TimeSpan.TryParse(value, out var parsed) ? parsed : TimeSpan.Zero;

    // --- descriptions ------------------------------------------------------------------------

    private XDocument DeviceDescription() => new(
        new XElement(Device + "root",
            new XAttribute("configId", "1"),
            new XElement(Device + "specVersion",
                new XElement(Device + "major", 1),
                new XElement(Device + "minor", 0)),
            new XElement(Device + "device",
                new XElement(Device + "deviceType", DeviceType),
                new XElement(Device + "friendlyName", options.Name),
                new XElement(Device + "manufacturer", "Samsung Electronics"),
                new XElement(Device + "modelName", options.ModelName),
                new XElement(Device + "modelNumber", options.Model),
                new XElement(Device + "UDN", state.Id),
                new XElement(Device + "serviceList",
                    new XElement(Device + "service",
                        new XElement(Device + "serviceType", ServiceType),
                        new XElement(Device + "serviceId", "urn:upnp-org:serviceId:AVTransport"),
                        new XElement(Device + "SCPDURL", "/AVTransport_1.xml"),
                        new XElement(Device + "controlURL", "/upnp/control/AVTransport1"),
                        new XElement(Device + "eventSubURL", "/upnp/event/AVTransport1"))))));

    /// <summary>
    /// The SCPD. Only the actions this fake implements are declared — the real set advertises
    /// 19, and a client that reads the contract rather than assuming should see a short list
    /// here and be able to tell the difference.
    /// </summary>
    private static XDocument ServiceDescription()
    {
        XElement Action(string name, params (string Name, string Direction, string Variable)[] arguments) =>
            new(Scpd + "action",
                new XElement(Scpd + "name", name),
                new XElement(Scpd + "argumentList",
                    arguments.Select(argument => new XElement(Scpd + "argument",
                        new XElement(Scpd + "name", argument.Name),
                        new XElement(Scpd + "direction", argument.Direction),
                        new XElement(Scpd + "relatedStateVariable", argument.Variable)))));

        XElement Variable(string name, string type, bool evented = false) =>
            new(Scpd + "stateVariable",
                new XAttribute("sendEvents", evented ? "yes" : "no"),
                new XElement(Scpd + "name", name),
                new XElement(Scpd + "dataType", type));

        return new XDocument(
            new XElement(Scpd + "scpd",
                new XElement(Scpd + "specVersion",
                    new XElement(Scpd + "major", 1),
                    new XElement(Scpd + "minor", 0)),
                new XElement(Scpd + "actionList",
                    Action("SetAVTransportURI",
                        ("InstanceID", "in", "A_ARG_TYPE_InstanceID"),
                        ("CurrentURI", "in", "AVTransportURI"),
                        ("CurrentURIMetaData", "in", "AVTransportURIMetaData")),
                    Action("Play",
                        ("InstanceID", "in", "A_ARG_TYPE_InstanceID"),
                        ("Speed", "in", "TransportPlaySpeed")),
                    Action("Pause", ("InstanceID", "in", "A_ARG_TYPE_InstanceID")),
                    Action("Stop", ("InstanceID", "in", "A_ARG_TYPE_InstanceID")),
                    Action("Seek",
                        ("InstanceID", "in", "A_ARG_TYPE_InstanceID"),
                        ("Unit", "in", "A_ARG_TYPE_SeekMode"),
                        ("Target", "in", "A_ARG_TYPE_SeekTarget")),
                    Action("GetTransportInfo",
                        ("InstanceID", "in", "A_ARG_TYPE_InstanceID"),
                        ("CurrentTransportState", "out", "TransportState"),
                        ("CurrentTransportStatus", "out", "TransportStatus"),
                        ("CurrentSpeed", "out", "TransportPlaySpeed"))),
                new XElement(Scpd + "serviceStateTable",
                    Variable("TransportState", "string", evented: true),
                    Variable("TransportStatus", "string"),
                    Variable("TransportPlaySpeed", "string"),
                    Variable("AVTransportURI", "string"),
                    Variable("AVTransportURIMetaData", "string"),
                    Variable("A_ARG_TYPE_InstanceID", "ui4"),
                    Variable("A_ARG_TYPE_SeekMode", "string"),
                    Variable("A_ARG_TYPE_SeekTarget", "string"))));
    }

    // --- plumbing ------------------------------------------------------------------------------

    private static Task WriteSoapAsync(HttpListenerContext context, string action, params XElement[] results) =>
        WriteXmlAsync(context, new XDocument(
            new XElement(Soap + "Envelope",
                new XAttribute(XNamespace.Xmlns + "s", Soap.NamespaceName),
                new XAttribute(Soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
                new XElement(Soap + "Body",
                    new XElement(Service + $"{action}Response",
                        new XAttribute(XNamespace.Xmlns + "u", ServiceType),
                        results)))));

    private static async Task WriteFaultAsync(HttpListenerContext context, int code, string description)
    {
        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;

        await WriteXmlAsync(context, new XDocument(
            new XElement(Soap + "Envelope",
                new XAttribute(XNamespace.Xmlns + "s", Soap.NamespaceName),
                new XElement(Soap + "Body",
                    new XElement(Soap + "Fault",
                        new XElement("faultcode", "s:Client"),
                        new XElement("faultstring", "UPnPError"),
                        new XElement("detail",
                            new XElement(Control + "UPnPError",
                                new XElement(Control + "errorCode", code),
                                new XElement(Control + "errorDescription", description))))))));
    }

    private static async Task WriteXmlAsync(HttpListenerContext context, XDocument xml)
    {
        var body = Encoding.UTF8.GetBytes(xml.Declaration + xml.ToString());
        context.Response.ContentType = "text/xml; charset=\"utf-8\"";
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
