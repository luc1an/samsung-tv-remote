namespace SamsungTv.FakeTv;

/// <summary>Command-line configuration for the fake TV.</summary>
public sealed class FakeTvOptions
{
    public string Bind { get; private set; } = "127.0.0.1";
    public int HttpPort { get; private set; } = 8001;
    public int UpnpPort { get; private set; } = 9197;
    public bool Ssdp { get; private set; } = true;
    public bool RequireApproval { get; private set; }
    public string Name { get; private set; } = "[TV] Fake Living Room";
    public string ModelName { get; private set; } = "UE65KS7002";
    public string Model { get; private set; } = "16_JAZZM_UHD";
    public string MacAddress { get; private set; } = "AA:BB:CC:DD:EE:FF";

    /// <summary>
    /// The address a client should use to reach this fake. Clients bind to a concrete address,
    /// so a wildcard bind has to be advertised as something routable instead.
    /// </summary>
    public string AdvertisedAddress => Bind is "+" or "*" or "0.0.0.0" ? "127.0.0.1" : Bind;

    /// <summary>Returns null when usage was printed and the process should stop.</summary>
    public static FakeTvOptions? Parse(string[] args)
    {
        var options = new FakeTvOptions();

        for (var i = 0; i < args.Length; i++)
        {
            string Next(string what) => i + 1 < args.Length
                ? args[++i]
                : throw new ArgumentException($"{args[i]} needs a {what}.");

            switch (args[i])
            {
                case "--bind": options.Bind = Next("address"); break;
                case "--http-port": options.HttpPort = int.Parse(Next("port")); break;
                case "--upnp-port": options.UpnpPort = int.Parse(Next("port")); break;
                case "--no-ssdp": options.Ssdp = false; break;
                case "--require-approval": options.RequireApproval = true; break;
                case "--name": options.Name = Next("name"); break;
                case "--model-name": options.ModelName = Next("model"); break;
                case "--mac": options.MacAddress = Next("mac address"); break;
                case "-h" or "--help":
                    Usage();
                    return null;
                default:
                    Console.Error.WriteLine($"Unknown argument: {args[i]}");
                    Usage();
                    return null;
            }
        }

        return options;
    }

    private static void Usage() => Console.WriteLine("""
        A stand-in Samsung Tizen TV, for driving the library without a real television.

          --bind <address>        interface to listen on (default 127.0.0.1)
          --http-port <port>      DIAL + /api/v2/ + WebSocket channel (default 8001)
          --upnp-port <port>      UPnP AVTransport (default 9197)
          --no-ssdp               do not answer discovery on UDP 1900
          --require-approval      make the channel wait, then reject, as an unpaired TV does
          --name <name>           friendly name (default "[TV] Fake Living Room")
          --model-name <model>    e.g. UE65KS7002
          --mac <mac>             MAC reported as wifiMac, for the Wake-on-LAN path

        Binding to anything other than a loopback address needs either an elevated prompt or a
        urlacl reservation, because HttpListener on Windows reserves non-loopback prefixes:

          netsh http add urlacl url=http://192.168.1.50:8001/ user=%USERNAME%

        From an Android emulator the host is reachable at 10.0.2.2, which maps to the host's
        loopback — so the default bind is enough, and no reservation is needed.
        """);
}
