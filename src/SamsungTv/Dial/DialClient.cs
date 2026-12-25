using System.Net;
using System.Xml.Linq;

namespace SamsungTv.Dial;

/// <summary>Status of a DIAL application, parsed from GET /ws/apps/{app}.</summary>
public sealed record DialAppStatus(string Name, string State, string? Version, bool AllowStop)
{
    /// <summary>True when the TV reports the app as currently running.</summary>
    public bool IsRunning => string.Equals(State, "running", StringComparison.OrdinalIgnoreCase);

    public override string ToString() =>
        $"{Name}: {State}{(Version is null ? "" : $" (v{Version})")}{(AllowStop ? " [stoppable]" : "")}";
}

/// <summary>
/// DIAL 2.0 client — app launch/stop/status over plain HTTP on port 8001.
/// This is a real published standard (urn:dial-multiscreen-org:schemas:dial),
/// unlike Samsung's own /api/v2/ surface.
/// </summary>
public sealed class DialClient
{
    private static readonly XNamespace Dial = "urn:dial-multiscreen-org:schemas:dial";

    private readonly HttpClient _http;
    private readonly string _host;
    private readonly int _port;

    public DialClient(string host, HttpClient http, int port = 8001)
    {
        _host = host;
        _http = http;
        _port = port;
    }

    private string AppUrl(string app) => $"http://{_host}:{_port}/ws/apps/{Uri.EscapeDataString(app)}";

    /// <summary>Returns the app's status, or null if the TV does not know the app (404).</summary>
    public async Task<DialAppStatus?> GetStatusAsync(string app, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync(AppUrl(app), ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var service = XDocument.Parse(xml).Root
            ?? throw new InvalidOperationException("Empty DIAL response.");

        var allowStop = service.Element(Dial + "options")?.Attribute("allowStop")?.Value;

        return new DialAppStatus(
            Name: service.Element(Dial + "name")?.Value ?? app,
            State: service.Element(Dial + "state")?.Value ?? "unknown",
            Version: service.Element(Dial + "version")?.Value,
            AllowStop: string.Equals(allowStop, "true", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Launches the app. POST with an empty body; the TV returns 201 on success.</summary>
    public async Task LaunchAsync(string app, CancellationToken ct = default)
    {
        using var content = new StringContent(string.Empty);
        using var response = await _http.PostAsync(AppUrl(app), content, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Stops the running instance: DELETE /ws/apps/{app}/run.
    /// Only valid when the status reports allowStop="true".
    /// </summary>
    public async Task StopAsync(string app, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync($"{AppUrl(app)}/run", ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Stops the app only if it is currently running. Returns true if a stop was issued.
    /// This is the primitive the parental-control watchdog is built on.
    /// </summary>
    public async Task<bool> StopIfRunningAsync(string app, CancellationToken ct = default)
    {
        var status = await GetStatusAsync(app, ct).ConfigureAwait(false);
        if (status is null || !status.IsRunning || !status.AllowStop)
            return false;

        await StopAsync(app, ct).ConfigureAwait(false);
        return true;
    }
}
