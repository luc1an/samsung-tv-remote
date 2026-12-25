using System.Collections.Concurrent;

namespace SamsungTv.FakeTv;

/// <summary>An app the fake TV claims to have installed.</summary>
public sealed class FakeApp(string appId, string name, string dialName, bool isLocked = false)
{
    public string AppId { get; } = appId;
    public string Name { get; } = name;

    /// <summary>
    /// DIAL addresses apps by name ("Netflix"), the WebSocket channel by numeric id. The same
    /// app therefore has two identities, which is exactly the sort of thing a fake should keep
    /// honest rather than paper over.
    /// </summary>
    public string DialName { get; } = dialName;

    public bool IsLocked { get; } = isLocked;
    public bool IsRunning { get; set; }
}

/// <summary>
/// Everything the fake TV remembers. Shared by all three listeners, so a DIAL launch is
/// visible to the WebSocket channel and vice versa.
/// </summary>
public sealed class FakeTvState(FakeTvOptions options)
{
    private readonly ConcurrentDictionary<string, FakeApp> _apps = new(
        new[]
        {
            new FakeApp("11101200001", "YouTube", "YouTube"),
            new FakeApp("3201907018807", "Netflix", "Netflix"),
            new FakeApp("3201606009684", "Prime Video", "AmazonInstantVideo"),
            new FakeApp("3201907018784", "Disney+", "Disney"),
            new FakeApp("3202203026841", "Settings", "Settings", isLocked: true),
        }.ToDictionary(app => app.AppId));

    public FakeTvOptions Options { get; } = options;
    public string Id { get; } = $"uuid:{Guid.NewGuid()}";

    public IReadOnlyCollection<FakeApp> Apps => _apps.Values.ToList();

    public FakeApp? FindByDialName(string name) => _apps.Values.FirstOrDefault(
        app => string.Equals(app.DialName, name, StringComparison.OrdinalIgnoreCase));

    public FakeApp? FindByAppId(string appId) => _apps.GetValueOrDefault(appId);

    // --- Power -----------------------------------------------------------------------------

    public bool IsOn { get; private set; } = true;

    public void TogglePower()
    {
        IsOn = !IsOn;
        Log.State($"power {(IsOn ? "on" : "off")}");
    }

    // --- AVTransport -----------------------------------------------------------------------

    private readonly Lock _transportGate = new();

    public string? CurrentUri { get; private set; }
    public string TransportState { get; private set; } = "NO_MEDIA_PRESENT";
    public TimeSpan Position { get; private set; }

    /// <summary>
    /// Loads a URI — but only if DIDL-Lite metadata came with it. 2016 firmware rejects an
    /// empty CurrentURIMetaData by accepting the SOAP call and then doing nothing at all, so
    /// that is what happens here. Returns true if the URI was actually armed.
    /// </summary>
    public bool SetUri(string uri, string metadata)
    {
        lock (_transportGate)
        {
            if (string.IsNullOrWhiteSpace(metadata))
            {
                Log.Quirk("SetAVTransportURI ignored: CurrentURIMetaData was empty. The real set "
                        + "accepts the call and silently refuses to play.");
                return false;
            }

            CurrentUri = uri;
            TransportState = "STOPPED";
            Position = TimeSpan.Zero;
            Log.State($"loaded {uri}");
            return true;
        }
    }

    /// <summary>Returns false when there is nothing loaded to play, which is a silent no-op.</summary>
    public bool Play()
    {
        lock (_transportGate)
        {
            if (CurrentUri is null)
            {
                Log.Quirk("Play is a no-op: nothing is loaded. On the real set this is what an "
                        + "unaccepted SetAVTransportURI looks like downstream.");
                return false;
            }

            TransportState = "PLAYING";
            Log.State("playing");
            return true;
        }
    }

    public void Pause()
    {
        lock (_transportGate)
        {
            if (TransportState != "PLAYING") return;
            TransportState = "PAUSED_PLAYBACK";
            Log.State("paused");
        }
    }

    public void StopPlayback()
    {
        lock (_transportGate)
        {
            TransportState = CurrentUri is null ? "NO_MEDIA_PRESENT" : "STOPPED";
            Position = TimeSpan.Zero;
            Log.State("stopped");
        }
    }

    public void Seek(TimeSpan position)
    {
        lock (_transportGate)
        {
            Position = position;
            Log.State($"seek to {position:hh\\:mm\\:ss}");
        }
    }
}
