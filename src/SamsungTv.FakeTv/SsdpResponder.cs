using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace SamsungTv.FakeTv;

/// <summary>
/// Answers SSDP M-SEARCH on UDP 1900, so discovery can be exercised rather than bypassed with a
/// hardcoded address.
///
/// Two things make this awkward on a developer box, and both are tolerated rather than fatal:
/// Windows' own "SSDP Discovery" service may already hold port 1900 (SO_REUSEADDR lets both
/// sockets receive), and a search sent from a real NIC only reaches a listener that joined the
/// group on that same interface — so the group is joined on every interface, not just one.
/// </summary>
public sealed class SsdpResponder(FakeTvState state, FakeTvOptions options) : IDisposable
{
    private const string GroupAddress = "239.255.255.250";
    private const int GroupPort = 1900;

    private static readonly IPAddress Group = IPAddress.Parse(GroupAddress);

    private readonly CancellationTokenSource _stopping = new();
    private UdpClient? _socket;

    /// <summary>Returns false if the port could not be taken; the rest of the fake still works.</summary>
    public bool Start()
    {
        try
        {
            var socket = new UdpClient(AddressFamily.InterNetwork);
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, GroupPort));

            var joined = 0;
            foreach (var address in LocalAddresses())
            {
                try
                {
                    socket.JoinMulticastGroup(Group, address);
                    joined++;
                }
                catch (SocketException)
                {
                    // An interface that will not carry multicast is not an error here.
                }
            }

            if (joined == 0)
            {
                Log.Warn("SSDP: could not join the multicast group on any interface.");
                socket.Dispose();
                return false;
            }

            _socket = socket;
            _ = Task.Run(() => ListenAsync(_stopping.Token));
            return true;
        }
        catch (SocketException ex)
        {
            Log.Warn($"SSDP: port {GroupPort} unavailable ({ex.SocketErrorCode}). Discovery will "
                   + "not answer; connect by address instead, or stop the SSDP Discovery service.");
            return false;
        }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _socket is not null)
        {
            UdpReceiveResult result;
            try
            {
                result = await _socket.ReceiveAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            var text = Encoding.ASCII.GetString(result.Buffer);
            if (!text.StartsWith("M-SEARCH", StringComparison.OrdinalIgnoreCase))
                continue;

            var headers = ParseHeaders(text);
            var searchTarget = headers.GetValueOrDefault("ST", "");

            if (!Matches(searchTarget))
            {
                Log.Ssdp($"M-SEARCH from {result.RemoteEndPoint} for {searchTarget} — not ours");
                continue;
            }

            Log.Ssdp($"M-SEARCH from {result.RemoteEndPoint} for {searchTarget} — answering");

            // A real device staggers its reply by a random interval up to MX, to keep a hundred
            // devices from answering a broadcast at once. Answering immediately instead makes
            // the test deterministic, and one device cannot cause the storm MX exists to avoid.
            foreach (var target in TargetsFor(searchTarget))
                await ReplyAsync(result.RemoteEndPoint, target, ct);
        }
    }

    private async Task ReplyAsync(IPEndPoint destination, string searchTarget, CancellationToken ct)
    {
        var response =
            "HTTP/1.1 200 OK\r\n" +
            "CACHE-CONTROL: max-age=1800\r\n" +
            $"DATE: {DateTime.UtcNow:R}\r\n" +
            "EXT:\r\n" +
            $"LOCATION: http://{options.AdvertisedAddress}:{options.UpnpPort}{UpnpFace.DescriptionPath}\r\n" +
            "SERVER: Linux/9.0 UPnP/1.0 Samsung-FakeTv/1.0\r\n" +
            $"ST: {searchTarget}\r\n" +
            $"USN: {state.Id}::{searchTarget}\r\n" +
            // DIAL clients find the app endpoint from this header rather than by convention.
            $"Application-URL: http://{options.AdvertisedAddress}:{options.HttpPort}/ws/apps/\r\n" +
            "\r\n";

        var payload = Encoding.ASCII.GetBytes(response);

        try
        {
            await _socket!.SendAsync(payload, destination, ct);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            Log.Warn($"SSDP: reply to {destination} failed: {ex.Message}");
        }
    }

    private static bool Matches(string searchTarget) => searchTarget is
        "ssdp:all"
        or "upnp:rootdevice"
        or UpnpFace.DeviceType
        or UpnpFace.ServiceType
        or "urn:dial-multiscreen-org:service:dial:1"
        || searchTarget.StartsWith("uuid:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// ssdp:all asks for everything the device is, which is several answers; anything else is
    /// answered with the exact target that was asked for, as the spec requires.
    /// </summary>
    private static string[] TargetsFor(string searchTarget) => searchTarget == "ssdp:all"
        ? ["upnp:rootdevice", UpnpFace.DeviceType, UpnpFace.ServiceType]
        : [searchTarget];

    private static List<IPAddress> LocalAddresses()
    {
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.SupportsMulticast)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
            .ToList();

        // Loopback last but never omitted: a search run on this same machine arrives there.
        addresses.Add(IPAddress.Loopback);
        return addresses.Distinct().ToList();
    }

    private static Dictionary<string, string> ParseHeaders(string message)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in message.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var separator = line.IndexOf(':');
            if (separator > 0)
                headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }

        return headers;
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _socket?.Dispose();
        _stopping.Dispose();
    }
}
