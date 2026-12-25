using SamsungTv;
using SamsungTv.Discovery;
using SamsungTv.Remote;

// Fast iteration harness for the TV protocol library. Set SAMSUNG_TV_HOST to avoid
// passing the address every time:  setx SAMSUNG_TV_HOST 192.168.1.50

var tokenFile = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "SamsungAndroidRemote", "token.txt");

if (args.Length == 0)
{
    Usage();
    return 1;
}

var command = args[0].ToLowerInvariant();
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var ct = cts.Token;

try
{
    switch (command)
    {
        case "discover":
        {
            Console.WriteLine("Searching for UPnP media renderers...");
            var devices = await SsdpDiscovery.SearchAsync(ct: ct);

            if (devices.Count == 0)
            {
                Console.WriteLine("Nothing answered. Check you are on the same subnet as the TV.");
                return 1;
            }

            foreach (var device in devices)
                Console.WriteLine($"  {device}");
            break;
        }

        case "wake":
        {
            var mac = Require(1, "mac address");
            await SamsungTvClient.WakeAsync(mac, ct);
            Console.WriteLine($"Magic packet sent to {mac}.");
            break;
        }

        default:
        {
            var host = ResolveHost();
            using var tv = new SamsungTvClient(host);

            switch (command)
            {
                case "info":
                {
                    var info = await tv.GetDeviceInfoAsync(ct);
                    Console.WriteLine(info?.Device?.ToString() ?? "(no device info)");
                    Console.WriteLine($"  id:  {info?.Id}");
                    Console.WriteLine($"  mac: {info?.Device?.WifiMac}");
                    break;
                }

                case "app":
                {
                    var status = await tv.Dial.GetStatusAsync(Require(2, "app name"), ct);
                    Console.WriteLine(status?.ToString() ?? "App not found on this TV (404).");
                    break;
                }

                case "launch":
                    await tv.Dial.LaunchAsync(Require(2, "app name"), ct);
                    Console.WriteLine("Launched.");
                    break;

                case "stop":
                {
                    var app = Require(2, "app name");
                    Console.WriteLine(await tv.Dial.StopIfRunningAsync(app, ct)
                        ? $"{app} stopped."
                        : $"{app} was not running (or is not stoppable).");
                    break;
                }

                case "state":
                    Console.WriteLine(await tv.AvTransport.GetTransportInfoAsync(ct));
                    break;

                case "play":
                {
                    var url = Require(2, "media url");
                    var title = args.Length > 3 ? args[3] : "Video";
                    await tv.AvTransport.PlayUrlAsync(url, title, ct: ct);
                    Console.WriteLine($"Pushed: {title}");
                    break;
                }

                case "pause":
                    await tv.AvTransport.PauseAsync(ct);
                    Console.WriteLine("Paused.");
                    break;

                case "key":
                {
                    var key = Require(2, "key code, e.g. KEY_VOLUP");
                    await using var remote = await ConnectRemoteAsync(tv, ct);
                    await remote.SendKeyAsync(key, ct);
                    Console.WriteLine($"Sent {key}.");
                    break;
                }

                case "apps":
                {
                    await using var remote = await ConnectRemoteAsync(tv, ct);
                    var apps = await remote.GetInstalledAppsAsync(ct);

                    Console.WriteLine($"{apps.Count} apps installed:");
                    foreach (var app in apps.OrderBy(a => a.Name))
                        Console.WriteLine($"  {app}");
                    break;
                }

                default:
                    Usage();
                    return 1;
            }
            break;
        }
    }
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Timed out. If this was a remote-control command, the TV may be "
                          + "waiting for someone to accept the on-screen prompt.");
    return 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
    return 1;
}

return 0;

async Task<RemoteControlClient> ConnectRemoteAsync(SamsungTvClient tv, CancellationToken token)
{
    var saved = File.Exists(tokenFile) ? File.ReadAllText(tokenFile).Trim() : null;
    var remote = tv.CreateRemote(token: saved);

    await remote.ConnectAutoAsync(token);

    if (!string.IsNullOrWhiteSpace(remote.Token) && remote.Token != saved)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(tokenFile)!);
        File.WriteAllText(tokenFile, remote.Token);
        Console.WriteLine($"Paired. Token saved to {tokenFile}");
    }

    return remote;
}

string ResolveHost()
{
    if (args.Length > 1 && !string.IsNullOrWhiteSpace(args[1]))
        return args[1];

    var fromEnv = Environment.GetEnvironmentVariable("SAMSUNG_TV_HOST");
    if (!string.IsNullOrWhiteSpace(fromEnv))
        return fromEnv;

    throw new ArgumentException("No host given. Pass it as the second argument or set SAMSUNG_TV_HOST.");
}

string Require(int index, string what) => args.Length > index && !string.IsNullOrWhiteSpace(args[index])
    ? args[index]
    : throw new ArgumentException($"Missing argument: {what}.");

void Usage() => Console.WriteLine("""
    Samsung TV protocol playground

      discover                             find media renderers via SSDP
      info     <host>                      GET /api/v2/ device info
      app      <host> <name>               DIAL app status, e.g. Netflix
      launch   <host> <name>               DIAL launch
      stop     <host> <name>               DIAL stop (if running)
      apps     <host>                      installed apps via WebSocket
      key      <host> <KEY_CODE>           send a remote key
      state    <host>                      AVTransport playback state
      play     <host> <url> [title]        push a media URL and play
      pause    <host>                      pause playback
      wake     <mac>                       Wake-on-LAN magic packet

    Host falls back to the SAMSUNG_TV_HOST environment variable.
    """);
