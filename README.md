# Floating Media Controller

[![CI / CD](https://github.com/sarthak-panda/FloatingMediaController/actions/workflows/ci.yml/badge.svg)](https://github.com/sarthak-panda/FloatingMediaController/actions/workflows/ci.yml)

A lightweight, always-on-top **floating desktop widget for Windows 10/11** that shows **every active media source at once** — each YouTube tab, VLC, Spotify, Media Player, MPC-HC… — as its own stacked row with **Play/Pause, a volume slider and mute**. No taskbar button, no tray icon, no Alt+Tab entry.

```
┌──────────────────────────────────────────────┐
│ ♪ Now Playing (4) ●        ⏸  🔊  📌  ˄  ✕  │  ← drag bar: Pause All · Mute All · Pin · Collapse · Close
├──────────────────────────────────────────────┤
│ [▶] Lo-fi beats to study to             (⏸) │
│     YouTube • Chrome                         │
│     🔊 ━━━━━━━━━━━━━●───────────  62%         │
│ [▶] Conference keynote                  (▶) │
│     YouTube • Chrome                         │
│     🔇 ━━━━━━●──────────────────  30%         │
│ [S] Blinding Lights                     (⏸) │
│     The Weeknd • Spotify                     │
│ [V] VLC                                 (▶) │
│     Idle • local player                      │
└──────────────────────────────────────────────┘
```

## How it works

| Source | Discovery | Play / Pause | Volume |
|---|---|---|---|
| Apps with system media controls (Spotify, Media Player, VLC 4, Firefox, browsers without the extension) | `GlobalSystemMediaTransportControlsSessionManager` events (`SessionsChanged`, `PlaybackInfoChanged`, `MediaPropertiesChanged`) | `TryTogglePlayPauseAsync()` / `TryPauseAsync()` | Core Audio `ISimpleAudioVolume` of the matching WASAPI session (matched by process name / package family name ↔ `SourceAppUserModelId`) |
| Individual browser tabs (Chrome / Edge / Brave with the companion extension) | Extension content script hooks `<video>`/`<audio>` events and reports over `ws://127.0.0.1:47321` | `{ "action": "togglePlay", "tabId": … }` → `el.play()` / `el.pause()` | `{ "action": "setVolume", "tabId": …, "volume": 0–1 }` → `el.volume`, falling back to a Web Audio `GainNode` if a site keeps overriding `.volume` |
| Local players with no system media controls (VLC 3, MPC-HC/BE, classic WMP, PotPlayer, foobar2000, AIMP…) | WASAPI session of a known player process | `WM_APPCOMMAND` (`APPCOMMAND_MEDIA_PLAY_PAUSE`) to the player window | Core Audio `ISimpleAudioVolume` |

Why the extension? Windows puts *all* tabs of a browser into one audio session (`chrome.exe`), so per-tab volume is impossible from the OS side. With the extension connected, the browser's single system-media row is replaced by one row per playing tab; without it (or in Firefox) the widget falls back to the system-media row and per-app volume.

Everything is event-driven — no polling loops. Volume is two-way synced with the Windows Volume Mixer (`IAudioSessionEvents.OnSimpleVolumeChanged`).

## Repository layout

```
FloatingMediaController.sln
src/FloatingMediaController/
  App.xaml(.cs)                 start-up, single instance, crash logging
  MainWindow.xaml(.cs)          borderless glass widget, drag, wheel-to-volume, position restore
  Themes/Styles.xaml            Fluent dark styles (icon buttons, slider, tooltips)
  ViewModels/MainViewModel.cs   merges the three sources into one stacked list, routes commands
  ViewModels/SessionViewModel.cs  one row
  Services/MediaSessionService.cs GSMTC multi-session watcher
  Services/AudioMixerService.cs   Core Audio per-app volume (dedicated MTA COM thread)
  Services/BrowserBridgeServer.cs loopback WebSocket server for the extension
  Services/Identity.cs            AUMID ↔ process matching, display names, site names
  Services/IconService.cs         exe / packaged-app / favicon icons
  Interop/                        hand-written Core Audio COM + Win32 P/Invoke
tests/FloatingMediaController.Tests/  xUnit tests (handshake, origin policy, app matching)
extension/                        Manifest V3 companion extension (manifest.json, background.js, content.js)
.github/workflows/ci.yml          CI/CD pipeline
```

## Requirements

- Windows 10 version 2004 (build 19041) or later, or Windows 11. x64 or ARM64.
- To build: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).
- To run the framework-dependent build: [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (the `win-x64-standalone` download needs nothing).
- No admin rights, ever. The app runs `asInvoker`, the bridge binds `127.0.0.1` with a raw socket (no http.sys URL ACL), and autostart uses `HKCU\…\Run`.

## Build and run

```powershell
git clone https://github.com/sarthak-panda/FloatingMediaController.git
cd FloatingMediaController
dotnet build -c Release
dotnet test  -c Release
dotnet run --project src/FloatingMediaController -c Release
```

Publish a single-file exe:

```powershell
dotnet publish src/FloatingMediaController -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
.\publish\FloatingMediaController.exe
```

Visual Studio 2022 (17.8+): open `FloatingMediaController.sln` and press F5.

## Sideload the browser extension

1. Open the extensions page: `chrome://extensions` (Chrome), `edge://extensions` (Edge) or `brave://extensions` (Brave).
2. Turn on **Developer mode**.
3. Click **Load unpacked** and select the `extension` folder (or unzip `FloatingMediaController-Extension-*.zip` from a CI run / release and select that folder).
4. The toolbar icon shows a green **ON** badge while the desktop widget is running and connected. The extension retries automatically, so start order doesn't matter.

Already-open tabs are injected on install; otherwise reload a tab once.

## Using the widget

- **Drag** from any empty area. The position is saved in physical pixels and restored on the same monitor; if that monitor is gone, the widget moves to the top-right of the primary screen.
- **Mouse wheel** anywhere over a row changes that row's volume in 5% steps.
- **Header**: Pause All · Mute All · Pin (always on top) · Collapse to pill · Close. The dot next to the counter is green when a browser extension is connected (hover for details).
- **Pill mode**: collapsed, or automatically when nothing is playing (translucent idle pill). Double-click or ▾ to expand.
- **Right-click** anywhere for Always on top, Collapse, *Start with Windows*, Pause all, Mute all and Exit.

Settings and a small log live in `%LOCALAPPDATA%\FloatingMediaController\` (`settings.json`, `app.log`).

### Changing the bridge port

Set `"BridgePort"` in `settings.json` and the `PORT` constant at the top of `extension/background.js` to the same value, then restart the widget and reload the extension.

## Bridge protocol

Extension → widget (JSON text frames):

```jsonc
{ "type": "hello", "browser": "Chrome", "version": "1.0.0" }
{ "type": "snapshot", "tabs": [ Tab, … ] }
{ "type": "tab", "tab": Tab }
{ "type": "tabRemoved", "tabId": 123 }
{ "type": "ping" }
// Tab = { tabId, frameId, title, artist, url, favIconUrl, paused, volume (0–1), muted }
```

Widget → extension:

```jsonc
{ "action": "togglePlay", "tabId": 123 }
{ "action": "pause",      "tabId": 123 }
{ "action": "setVolume",  "tabId": 123, "volume": 0.42 }
{ "action": "setMute",    "tabId": 123, "muted": true }
{ "action": "requestSnapshot" }
```

Security: the server listens on loopback only and rejects any WebSocket upgrade whose `Origin` is not a browser-extension origin (`chrome-extension://`, `moz-extension://`), so web pages cannot control your media.

## CI / CD

`.github/workflows/ci.yml` runs on every push to `main`, on pull requests and manually:

| Job | Runner | What it does |
|---|---|---|
| **Browser extension** | ubuntu-latest | Validates the MV3 manifest and referenced files, syntax-checks the scripts, packages `FloatingMediaController-Extension-<ver>.zip` |
| **Windows app** | windows-latest | Restores, builds Release, runs the xUnit tests, publishes single-file `win-x64`, `win-arm64` (framework-dependent) and `win-x64-standalone` (self-contained), zips them |
| **GitHub Release** | ubuntu-latest | On a `v*` tag only: attaches all zips to a GitHub Release with generated notes |

Download builds from the run's **Artifacts** section. To cut a release:

```bash
git tag v1.0.0
git push origin v1.0.0
```

The tag (without the `v`) becomes the assembly version. Dependabot keeps actions and NuGet packages up to date.

## Performance notes

- No timers or polling: GSMTC WinRT events, Core Audio callbacks and WebSocket pushes drive every update. The Core Audio thread blocks on an empty queue when idle; the extension's only periodic traffic is a 20-second keep-alive.
- Footprint tuning: workstation non-concurrent GC, invariant globalization (no ICU), English-only resources, and a one-off working-set trim five seconds after start-up.
- Targets are < 0.5% idle CPU and < 45 MB RAM. WPF's baseline is the biggest fixed cost, so check numbers on your own machine in Task Manager (working set after start-up settles) — they vary with GPU driver, DPI and how many rows are visible.

## Known limitations

- Per-tab control needs the extension in a Chromium browser. Firefox works through its system media row (one row, per-app volume).
- Media created with `new Audio()` and never attached to the page, and media inside closed shadow roots, cannot be seen by the content script.
- Some sites (YouTube included) keep their own volume state; the widget's slider sets the element volume, and the site may re-apply its own value when you interact with its player.
- The Web Audio fallback is used only for same-origin, `blob:` or CORS-enabled media, so it never silences cross-origin audio.
- Play/Pause for players without system media controls uses `WM_APPCOMMAND`; most players honour it, but not all.
- `AllowsTransparency` windows cannot use the DWM Mica/Acrylic backdrop, so the glass look is a translucent `#CC18181B` tint.
