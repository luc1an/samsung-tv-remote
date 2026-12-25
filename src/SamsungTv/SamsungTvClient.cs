using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SamsungTv.Dial;
using SamsungTv.Dlna;
using SamsungTv.Remote;

namespace SamsungTv;

/// <summary>
/// Facade over the three interfaces a Samsung Tizen TV exposes on the LAN.
///
///   port 8001  DIAL + /api/v2/ device info  — plain HTTP, no auth
///   port 8002  samsung.remote.control        — WebSocket, token pairing
///   port 9197  UPnP AVTransport              — SOAP, properly specified
///
/// Only the first is guaranteed; which of the others answer depends on firmware.
/// </summary>
public sealed class SamsungTvClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;

    public string Host { get; }
    public DialClient Dial { get; }
    public AvTransportClient AvTransport { get; }

    public SamsungTvClient(string host, HttpClient? http = null)
    {
        Host = host;
        _ownsHttpClient = http is null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(8) };

        Dial = new DialClient(host, _http);
        AvTransport = new AvTransportClient(host, _http);
    }

    /// <summary>GET /api/v2/ — the undocumented device-info endpoint.</summary>
    public async Task<DeviceInfoResponse?> GetDeviceInfoAsync(CancellationToken ct = default)
    {
        var json = await _http.GetStringAsync($"http://{Host}:8001/api/v2/", ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<DeviceInfoResponse>(json);
    }

    /// <summary>
    /// Creates a remote-control channel. Pass a previously issued token to skip the on-screen
    /// approval prompt; read <see cref="RemoteControlClient.Token"/> afterwards and persist it.
    /// </summary>
    public RemoteControlClient CreateRemote(string appName = "SamsungAndroidRemote", string? token = null) =>
        new(Host, appName, token);

    /// <summary>Cheap liveness check — the TV only answers on 8001 when powered on.</summary>
    public async Task<bool> IsReachableAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync($"http://{Host}:8001/api/v2/", ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Sends a Wake-on-LAN magic packet. Requires "Network Standby" (sometimes "Power On with
    /// Mobile") enabled on the TV, and is far more reliable over Ethernet than Wi-Fi.
    /// </summary>
    public static async Task WakeAsync(string macAddress, CancellationToken ct = default)
    {
        var mac = macAddress.Replace(":", "").Replace("-", "").Replace(".", "");
        if (mac.Length != 12)
            throw new ArgumentException("MAC address must be 6 bytes.", nameof(macAddress));

        var bytes = Convert.FromHexString(mac);

        // Magic packet: six 0xFF bytes, then the MAC repeated sixteen times.
        var packet = new byte[102];
        for (var i = 0; i < 6; i++) packet[i] = 0xFF;
        for (var i = 1; i <= 16; i++) bytes.CopyTo(packet, i * 6);

        using var udp = new UdpClient { EnableBroadcast = true };
        await udp.SendAsync(packet, new IPEndPoint(IPAddress.Broadcast, 9), ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _http.Dispose();
    }
}
