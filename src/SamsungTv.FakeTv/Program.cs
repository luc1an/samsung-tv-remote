using System.Net;
using SamsungTv.FakeTv;

// A stand-in Samsung Tizen TV: enough of the protocol to drive the library, the CLI and the
// Android app without a real television, and faithful enough that the firmware quirks
// documented in CLAUDE.md are reproduced rather than smoothed over.

FakeTvOptions options;
try
{
    var parsed = FakeTvOptions.Parse(args);
    if (parsed is null)
        return 0;

    options = parsed;
}
catch (Exception ex) when (ex is ArgumentException or FormatException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

var state = new FakeTvState(options);

using var http = new HttpFace(state, options);
using var upnp = new UpnpFace(state, options);
using var ssdp = new SsdpResponder(state, options);

try
{
    http.Start();
    upnp.Start();
}
catch (HttpListenerException ex)
{
    // Error 5 is access denied, which on Windows means a non-loopback prefix without a urlacl.
    Console.Error.WriteLine($"Could not listen on {options.Bind}: {ex.Message}");
    if (ex.ErrorCode == 5)
    {
        Console.Error.WriteLine(
            $"HttpListener reserves non-loopback prefixes. Either run elevated, or grant it once:\n" +
            $"  netsh http add urlacl url=http://{options.Bind}:{options.HttpPort}/ user=%USERNAME%\n" +
            $"  netsh http add urlacl url=http://{options.Bind}:{options.UpnpPort}/ user=%USERNAME%");
    }

    return 1;
}

var discoverable = options.Ssdp && ssdp.Start();

var host = options.AdvertisedAddress;

// Built rather than written out, because the address is configurable and no amount of
// hand-placed padding lines up for both "127.0.0.1" and "192.168.1.50".
(string Endpoint, string Description)[] endpoints =
[
    ($"http://{host}:{options.HttpPort}/api/v2/", "device info"),
    ($"http://{host}:{options.HttpPort}/ws/apps/Netflix", "DIAL"),
    ($"ws://{host}:{options.HttpPort}/api/v2/channels/", "remote control"),
    ($"http://{host}:{options.UpnpPort}{UpnpFace.DescriptionPath}", "AVTransport"),
    ("SSDP on udp/1900", discoverable ? "answering" : "not answering"),
];

var column = endpoints.Max(row => row.Endpoint.Length) + 2;

Console.WriteLine();
Console.WriteLine($"{options.Name}  ({options.ModelName}, {options.MacAddress})");
Console.WriteLine();
foreach (var (endpoint, description) in endpoints)
    Console.WriteLine($"  {endpoint.PadRight(column)}{description}");

Console.WriteLine($"""

    Drive it:  dotnet run --project src/SamsungTv.Cli -- info {host}
    From an Android emulator, the host is 10.0.2.2.
    Ctrl+C to stop.

    """);

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stopping.Cancel();
};

try
{
    await Task.Delay(Timeout.Infinite, stopping.Token);
}
catch (OperationCanceledException)
{
    Console.WriteLine();
    Log.State("stopped");
}

return 0;
