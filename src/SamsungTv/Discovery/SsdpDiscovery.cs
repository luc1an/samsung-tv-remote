using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace SamsungTv.Discovery;

/// <summary>A device that answered an SSDP M-SEARCH.</summary>
public sealed record DiscoveredDevice(IPAddress Address, string Location, string? Server)
{
    public string? FriendlyName { get; init; }
    public string? ModelName { get; init; }

    public override string ToString() =>
        $"{Address}  {FriendlyName ?? "(unnamed)"}{(ModelName is null ? "" : $" — {ModelName}")}";
}

/// <summary>
/// SSDP discovery over UDP multicast. Worth using rather than hardcoding an address: the TV's
/// DHCP lease can move it, and discovery makes that a non-issue.
///
/// Two environment traps, both of which fail *silently* — the socket opens, nothing arrives:
///
///   Windows: on a multi-homed box (Hyper-V, WSL, VPN adapters) binding to IPAddress.Any lets
///   the routing table choose the outbound interface, and it routinely picks a virtual one.
///   This implementation therefore sends from every eligible interface explicitly.
///
///   Android: requires the CHANGE_WIFI_MULTICAST_STATE permission *and* an explicitly acquired
///   WifiManager.MulticastLock held for the duration of the search.
/// </summary>
public static class SsdpDiscovery
{
    private const string MulticastAddress = "239.255.255.250";
    private const int MulticastPort = 1900;

    public const string MediaRenderer = "urn:schemas-upnp-org:device:MediaRenderer:1";
    public const string RootDevice = "upnp:rootdevice";

    /// <summary>
    /// Broadcasts an M-SEARCH from every eligible local interface and collects answers until
    /// <paramref name="timeout"/> elapses. Pass <paramref name="localAddress"/> to pin the search
    /// to one NIC. Set <paramref name="resolveNames"/> to fetch each device description.
    /// </summary>
    public static async Task<IReadOnlyList<DiscoveredDevice>> SearchAsync(
        string searchTarget = MediaRenderer,
        TimeSpan? timeout = null,
        bool resolveNames = true,
        IPAddress? localAddress = null,
        CancellationToken ct = default)
    {
        var window = timeout ?? TimeSpan.FromSeconds(4);

        List<IPAddress> addresses = localAddress is not null
            ? [localAddress]
            : GetMulticastCapableAddresses();

        // Interface enumeration is not reliable everywhere — some Android builds report no
        // multicast-capable NIC even with Wi-Fi associated. Falling back to the unspecified
        // address lets the routing table pick, which is the wrong answer on a multi-homed
        // desktop but much better than a search that cannot send at all.
        if (addresses.Count == 0)
            addresses = [IPAddress.Any];

        var perInterface = await Task.WhenAll(
            addresses.Select(address => SearchOnInterfaceAsync(address, searchTarget, window, ct)))
            .ConfigureAwait(false);

        // Key by LOCATION so a device reached via two interfaces is reported once.
        var found = new Dictionary<string, DiscoveredDevice>();
        foreach (var device in perInterface.SelectMany(set => set))
            found[device.Location] = device;

        if (!resolveNames || found.Count == 0)
            return found.Values.ToList();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        return await Task.WhenAll(found.Values.Select(d => ResolveAsync(d, http, ct))).ConfigureAwait(false);
    }

    /// <summary>Finds the first Samsung media renderer on the network, or null.</summary>
    public static async Task<DiscoveredDevice?> FindSamsungTvAsync(
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var devices = await SearchAsync(MediaRenderer, timeout, resolveNames: true, ct: ct)
            .ConfigureAwait(false);

        return devices.FirstOrDefault(d =>
            (d.Server?.Contains("Samsung", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (d.ModelName?.Contains("Samsung", StringComparison.OrdinalIgnoreCase) ?? false) ||
            (d.FriendlyName?.Contains("TV", StringComparison.OrdinalIgnoreCase) ?? false));
    }

    private static async Task<List<DiscoveredDevice>> SearchOnInterfaceAsync(
        IPAddress localAddress, string searchTarget, TimeSpan window, CancellationToken ct)
    {
        var devices = new List<DiscoveredDevice>();
        var mx = Math.Max(1, (int)window.TotalSeconds - 1);

        var request =
            "M-SEARCH * HTTP/1.1\r\n" +
            $"HOST: {MulticastAddress}:{MulticastPort}\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            $"MX: {mx}\r\n" +
            $"ST: {searchTarget}\r\n" +
            "\r\n";

        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(localAddress, 0));

            // Pin the outbound interface explicitly — this is the part that fixes multi-homed hosts.
            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                localAddress.GetAddressBytes());

            var endpoint = new IPEndPoint(IPAddress.Parse(MulticastAddress), MulticastPort);
            var payload = Encoding.ASCII.GetBytes(request);

            // Multicast is lossy; send twice so one dropped datagram is not a failed search.
            await udp.SendAsync(payload, endpoint, ct).ConfigureAwait(false);
            await Task.Delay(100, ct).ConfigureAwait(false);
            await udp.SendAsync(payload, endpoint, ct).ConfigureAwait(false);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(window);

            while (!deadline.IsCancellationRequested)
            {
                var result = await udp.ReceiveAsync(deadline.Token).ConfigureAwait(false);
                var headers = ParseHeaders(Encoding.ASCII.GetString(result.Buffer));

                if (!headers.TryGetValue("LOCATION", out var location))
                    continue;

                headers.TryGetValue("SERVER", out var server);
                devices.Add(new DiscoveredDevice(result.RemoteEndPoint.Address, location, server));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Expected: the search window closed.
        }
        catch (SocketException)
        {
            // An interface that will not carry multicast is not an error for the search as a whole.
        }

        return devices;
    }

    private static List<IPAddress> GetMulticastCapableAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up
                       && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
                       && nic.SupportsMulticast)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Where(addr => addr.Address.AddressFamily == AddressFamily.InterNetwork
                        && !IPAddress.IsLoopback(addr.Address))
            .Select(addr => addr.Address)
            .Distinct()
            .ToList();

    private static async Task<DiscoveredDevice> ResolveAsync(
        DiscoveredDevice device, HttpClient http, CancellationToken ct)
    {
        try
        {
            var xml = await http.GetStringAsync(device.Location, ct).ConfigureAwait(false);
            var root = XDocument.Parse(xml).Root;

            string? Value(string name) =>
                root?.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value;

            return device with { FriendlyName = Value("friendlyName"), ModelName = Value("modelName") };
        }
        catch (Exception)
        {
            // A device that will not serve its description is still a valid discovery result.
            return device;
        }
    }

    private static Dictionary<string, string> ParseHeaders(string response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in response.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0) continue;

            headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }

        return headers;
    }
}
