# SamsungAndroidRemote

Control a Samsung Tizen TV over the LAN. Shared C# protocol library, driven first from a
console app, then from a .NET MAUI Android app, and eventually from a container on a Synology
NAS. The library is the deliverable; the apps are consumers of it.

## Why this structure

The protocol code is written **once**, in `src/SamsungTv`, targeting plain `net10.0` with no
platform dependencies. Three consumers over the project's life:

1. `src/SamsungTv.Cli` — fast iteration, no deploy cycle (current)
2. `src/SamsungTv.App` — MAUI Android control surface, `net10.0-android` only (built)
3. ASP.NET service in Docker on the NAS — always-on automation (later)

MAUI was chosen over Kotlin specifically so the protocol layer is not written twice.

`src/SamsungTv.FakeTv` is not a consumer but a test double — see below.

## Target device

| | |
|---|---|
| Model | Samsung UE65KS7002 (`16_JAZZM_UHD`), 2016 KS-series |
| OS | Tizen, `msfVersion` 2.1.0 |
| Address | DHCP — discover it over SSDP, never hardcode it. `192.168.1.50` below is an example. |
| MAC | `AA:BB:CC:DD:EE:FF` (placeholder — the real one is deliberately not in this repo) |
| Link | Wired Ethernet, 3840x2160 |

Set `SAMSUNG_TV_HOST=<your TV's address>` to avoid passing the host to every CLI command.
Addresses in this file are examples; no real address from the author's LAN is in the repo.

## API surface, as verified on this firmware

| Port | Interface | Notes |
|---|---|---|
| 8001 | `/api/v2/` device info | Plain HTTP, no auth. Undocumented, no OpenAPI exists. |
| 8001 | DIAL 2.0 | `/ws/apps/{app}` GET status, POST launch, DELETE `/run` stop. Real published standard. |
| 8002 | `samsung.remote.control` | WebSocket, self-signed cert, token pairing. |
| 9197 | UPnP AVTransport | SOAP. Self-describing at `/AVTransport_1.xml` — 19 actions. |
| 1900 | SSDP | Discovery. |

Ports 80, 443, 4443, 9090, 55000 are closed. 26101 (sdb / Developer Mode) is closed — dev mode
is off, and enabling it grants sideloading but **not** root.

## Firmware quirks that will cost you time

- **`/api/v2/applications` returns 404** on this firmware. It works on 2020+ models. Enumerate
  apps via the WebSocket `ed.installedApp.get` event instead.
- **An MP4 streamed to AVTransport needs `moov` before `mdat`.** This is the one that actually
  costs the afternoon. ffmpeg writes the index at the *end* by default; the TV then fetches the
  file, gives up part-way, puts "media not supported" on screen and reports
  `STOPPED / ERROR_OCCURRED`. Re-encode with `-movflags +faststart`. Verified both ways on the
  real set: identical encode, atom order the only difference, fails one way and plays the other.
- **The DIDL-Lite requirement is NOT real on this firmware** — corrected after testing. The
  earlier note here claimed a 2016 set refuses to play with an empty `CurrentURIMetaData`. It
  does not: `SetAVTransportURI` with no metadata at all, then `Play`, reached `PLAYING` on the
  real TV. The metadata is still built (it is correct per spec, and costs nothing), but if a
  cast fails, **suspect the container before the metadata**. `SamsungTv.FakeTv` is deliberately
  stricter than the real set here and refuses an empty metadata field; that is a guard rail,
  not an observation. Untested: whether metadata matters for a container the TV cannot sniff,
  or when the server sends an unhelpful `Content-Type`.
- **`GetTransportInfo` does report cast failures**, as `CurrentTransportStatus =
  ERROR_OCCURRED`. A failed push is detectable, so poll it rather than assuming success.
- **The first DIAL launch after the TV has been idle fails.** It returns **HTTP 500 after ~20
  seconds** (the DIAL surface is an Express server) and the app does not start. Every launch
  after that returns 201 in under a second. So a watchdog that launches must treat the first
  attempt as unreliable and retry; and note `SamsungTvClient`'s `HttpClient.Timeout` is 8s,
  which turns that 500 into an opaque "Timed out" instead of a status code.
- **Try the legacy WebSocket first — confirmed working on this set.**
  `ws://host:8001/api/v2/channels/samsung.remote.control` connects on msfVersion 2.1.0 with no
  token and **no on-screen prompt at all**; `ed.installedApp.get` returned all 12 apps. Nothing
  needs touching the physical remote. The secure path on 8002 pops an "allow this device?"
  dialog that someone must accept with the remote, then returns a token — persist it or you
  will be prompted again. On current evidence there is no reason to use 8002 on this TV.
- **App ids are not guessable.** `11101200001` is Netflix, not YouTube (which is
  `111299001912`), and `3201606009684` is Spotify. Read them from `ed.installedApp.get`; DIAL
  separately addresses apps by *name*, so each app has two identities.
- **`SOAPACTION` must be quoted** or the renderer returns 401/412.
- **Wake-on-LAN needs "Network Standby"** enabled on the TV. Reliable over Ethernet.
  The MAC in the table above is a placeholder: read the real one off the set under
  Settings > Support > About This TV, or take `wifiMac` from the `/api/v2/` response.

## Environment gotchas

- `global.json` pins SDK **10.0.405**. Without it the toolchain silently selects the .NET 11
  preview, which conflicts with the MAUI 10.0.x workload manifests.
- Workloads present: `android`, `ios`, `maccatalyst`, `maui-windows`. **`maui-android` is
  missing** — `dotnet workload install maui-android` before the first Android build.
- **Multicast on a multi-homed host**: this dev box has Hyper-V/WSL adapters on 172.17.x and
  172.20.x. Binding SSDP to `IPAddress.Any` sends out a virtual adapter and receives nothing,
  with no error. `SsdpDiscovery` now sends from every eligible interface explicitly and sets
  `MulticastInterface`. Do not regress this.
- **Android**: SSDP needs `CHANGE_WIFI_MULTICAST_STATE` *and* an acquired
  `WifiManager.MulticastLock`. Cleartext HTTP to port 8001 needs a network security config
  exception (blocked by default since Android 9). Port 8002 needs a host-scoped trust override.

## Testing without the TV

`src/SamsungTv.FakeTv` is a stand-in television: DIAL, `/api/v2/`, the remote-control channel
on 8001, AVTransport on 9197 and an SSDP responder on 1900.

```
dotnet run --project src/SamsungTv.FakeTv
dotnet run --project src/SamsungTv.Cli -- info 127.0.0.1
```

It deliberately **references nothing from `SamsungTv`**. Two implementations that share one
idea of the wire format agree with each other no matter how wrong they both are, so the fake
re-states the protocol independently; a disagreement between them is a real finding.

It also reproduces the firmware quirks rather than smoothing them over, and logs each as
`QUIRK` when it bites: `/api/v2/applications` is a 404 and an unquoted `SOAPACTION` returns
401, both as observed on the real set. Code that only works against a forgiving fake is worth
nothing here.

Where it is **stricter than the real TV, by choice**: it refuses a `SetAVTransportURI` whose
`CurrentURIMetaData` is empty. The real set plays that happily (see above) — the rule is kept
as a guard rail so the library keeps building correct DIDL, but do not read the fake's
behaviour here as evidence about the firmware.

Its app list, ids included, is transcribed from the real TV. One entry, `Parental Lock Demo`,
is invented: nothing on the real set reports `is_lock`, but clients filter on it, so the path
needs something to filter.

Useful flags: `--require-approval` rehearses an unpaired TV rejecting the channel, `--bind`
listens on the LAN rather than loopback (needs an elevated prompt or a `netsh http add urlacl`
reservation), `--no-ssdp` leaves port 1900 alone when Windows' SSDP Discovery service has it.
Android emulators reach the host at `10.0.2.2`, which maps to loopback, so the default bind is
enough for the app.

## Status

Verified against the real TV: device info, SSDP discovery (finds the TV plus a Simaudio MOON
390 at 192.168.1.51), DIAL status / `launch` / `stop` / `StopIfRunningAsync`, the legacy
WebSocket channel including `ed.installedApp.get` (12 apps), and AVTransport
`SetAVTransportURI` / `Play` / `Stop` / `GetTransportInfo` — a 1080p MP4 served off the dev box
played on screen and held `PLAYING` for the length of the clip.

**The parental-control primitive is proven end to end on real firmware**: Netflix launched,
observed `running`, and `DialClient.StopIfRunningAsync` stopped it; a second call correctly
no-opped. That is the whole watchdog loop, minus the schedule.

Verified against `SamsungTv.FakeTv` only: `SendTextAsync`, app launch by id over the channel.
The Android app has been driven through the remote, the app list and app launch on an emulator
against the fake, never yet against the TV.

Still never exercised anywhere: Wake-on-LAN, and the secure 8002 transport with its pairing
prompt — the legacy transport works on this set, so there has been no need for it.

## Driving motivation

Beyond learning the API: time-based parental control over the Netflix app. The enforcement
must run on the NAS, **not** in the phone app — a schedule that lives on the phone stops
working the moment the phone leaves the LAN. `DialClient.StopIfRunningAsync` is the primitive
that watchdog is built on. The phone app is a control surface (override, status), not the
enforcer.
