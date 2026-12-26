# samsung-tv-remote

Control a Samsung Tizen TV over the LAN from C#. A protocol library targeting plain `net10.0`
with no platform dependencies, plus three things that consume it: a console harness, a .NET MAUI
Android app, and a fake TV to develop against when the real one is busy or absent.

Everything here has been run against a real set — a 2016 **UE65KS7002** on `msfVersion 2.1.0`.
Where a behaviour is unverified, it says so.

## What a Samsung TV exposes

| Port | Interface | Notes |
|---|---|---|
| 1900 | SSDP | Discovery. The TV's DHCP lease moves, so prefer this to a hardcoded address. |
| 8001 | `/api/v2/` device info | Plain HTTP, no auth. Undocumented; no OpenAPI exists. |
| 8001 | DIAL 2.0 | App launch/stop/status. An actual published standard. |
| 8001 | `samsung.remote.control` | WebSocket, legacy transport — no token, no prompt. |
| 8002 | `samsung.remote.control` | WebSocket over TLS, self-signed cert, token pairing. |
| 9197 | UPnP AVTransport | SOAP. Self-describing at `/AVTransport_1.xml`. |

## Layout

| Project | |
|---|---|
| `src/SamsungTv` | The library. `net10.0`, no platform dependencies. The actual deliverable. |
| `src/SamsungTv.Cli` | Console harness — the fastest way to poke at a TV. |
| `src/SamsungTv.App` | MAUI Android remote, `net10.0-android`. |
| `src/SamsungTv.FakeTv` | A stand-in television. See below. |

## Try it

```bash
dotnet build SamsungAndroidRemote.slnx
dotnet run --project src/SamsungTv.Cli -- discover
dotnet run --project src/SamsungTv.Cli -- info 192.168.1.50
```

```
discover                      find media renderers via SSDP
info     <host>               GET /api/v2/ device info
app      <host> <name>        DIAL app status, e.g. Netflix
launch   <host> <name>        DIAL launch
stop     <host> <name>        DIAL stop, if running
apps     <host>               installed apps, over the WebSocket channel
key      <host> <KEY_CODE>    send a remote key, e.g. KEY_VOLUP
state    <host>               AVTransport playback state
play     <host> <url> [title] push a media URL and play it
pause    <host>               pause playback
wake     <mac>                Wake-on-LAN magic packet
```

`SAMSUNG_TV_HOST` supplies the host — but only for verbs that take no further argument, since
the host is positional. `app Netflix` reads "Netflix" as the host.

### In code

```csharp
using var tv = new SamsungTvClient("192.168.1.50");

var info = await tv.GetDeviceInfoAsync();
await tv.Dial.LaunchAsync("Netflix");
await tv.AvTransport.PlayUrlAsync("http://192.168.1.10:8099/clip.mp4", "Clip");

await using var remote = tv.CreateRemote();
await remote.ConnectAutoAsync();          // legacy first, secure as fallback
await remote.SendKeyAsync(RemoteKey.VolumeUp);
```

## Developing without a TV

`SamsungTv.FakeTv` answers on all four interfaces — DIAL, `/api/v2/` and the remote-control
channel on 8001, AVTransport on 9197, SSDP on 1900.

```bash
dotnet run --project src/SamsungTv.FakeTv
dotnet run --project src/SamsungTv.Cli -- apps 127.0.0.1
```

It **references nothing from the library on purpose**. Two implementations that share one idea
of the wire format agree with each other however wrong they both are, so the fake restates the
protocol independently; a disagreement between them is a real finding. It found one — see the
commit history for `ConnectAutoAsync`.

It reproduces firmware quirks rather than smoothing them over, logging each as `QUIRK` when it
bites, and prints every request and frame so you can watch the protocol happen.

Flags: `--require-approval` rehearses an unpaired TV refusing the channel, `--bind` listens on
the LAN instead of loopback, `--no-ssdp` leaves port 1900 alone, `--name` renames it.

## Things that will cost you an afternoon

- **An MP4 pushed to AVTransport needs `moov` before `mdat`.** ffmpeg writes the index at the
  end by default; the TV fetches the file, gives up part-way and shows "media not supported".
  Re-encode with `-movflags +faststart`.
- **DIDL-Lite metadata is not required**, contrary to widespread advice about 2016 firmware.
  `SetAVTransportURI` with empty `CurrentURIMetaData` played fine here. If a cast fails,
  suspect the container first.
- **The first DIAL launch after the TV has been idle fails** — HTTP 500 after ~20s, and the app
  does not start. Every launch after that returns 201 instantly. Retry.
- **`/api/v2/applications` is a 404** on 2016 firmware. Enumerate apps over the WebSocket with
  `ed.installedApp.get` instead.
- **App ids are not guessable.** `11101200001` is Netflix, not YouTube. DIAL addresses apps by
  *name* while the channel uses numeric ids, so each app has two identities.
- **`SOAPACTION` must be a quoted string** or the renderer returns 401.
- **Try the legacy WebSocket first.** On `msfVersion 2.1.0` it connects with no token and no
  on-screen prompt, which makes the whole 8002 pairing dance avoidable.
- **Multicast on a multi-homed host**: binding SSDP to `IPAddress.Any` lets the routing table
  pick, and it will choose a Hyper-V or WSL adapter and receive nothing, silently. This sends
  from every eligible interface explicitly.
- **SSDP on Android** needs `CHANGE_WIFI_MULTICAST_STATE` *and* an acquired
  `WifiManager.MulticastLock`. Without the lock the socket opens and nothing ever arrives.

## Requirements

.NET SDK **10.0.405** — pinned in `global.json`, because without it the toolchain may select a
.NET 11 preview that conflicts with the MAUI 10.0.x workload manifests. The Android app also
needs the `maui-android` workload (`dotnet workload install maui-android`); the library and CLI
need nothing beyond the SDK.

## Status

Verified against the real TV: SSDP discovery, device info, DIAL status/launch/stop, the legacy
WebSocket channel including app enumeration, and AVTransport `SetAVTransportURI`/`Play`/`Stop`/
`GetTransportInfo` with a 1080p MP4 playing from a local HTTP server. The Android app has
driven all of this from a phone over Wi-Fi.

Not yet exercised anywhere: Wake-on-LAN, and the secure 8002 transport with its pairing prompt
— the legacy transport works on this set, so there has been no need for it.
