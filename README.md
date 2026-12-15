# Floating Media Controller

[![CI / CD](https://github.com/sarthak-panda/FloatingMediaController/actions/workflows/ci.yml/badge.svg)](https://github.com/sarthak-panda/FloatingMediaController/actions/workflows/ci.yml)

A lightweight, always-on-top **floating desktop widget for Windows 10/11** that shows **every active media source at once**: each YouTube tab, VLC, Spotify, Media Player, MPC-HC and so on. Each one gets its own row with **previous / play-pause / next, a draggable progress bar, a volume slider and mute**. Apps that make sound without media controls (WSL, virtual machines, Teams/Zoom/Discord calls, games) get a volume-and-mute row while they play. There's no taskbar button and no Alt+Tab entry unless you minimize it, and a notification-area icon only while it's hidden there.

**Settings** (⚙): seven colour themes, opacity, album art on/off, acrylic glass, other apps on/off, always on top, start with Windows, close-to-tray, and a **global shortcut** (default **Ctrl+Alt+M**). All of them are saved immediately and survive restarts.

```
┌──────────────────────────────────────────────────┐
│ ♪ Now Playing (3) ●      ⚙  ⏸  🔊  📌  ˄  —  ✕  │  ← Settings · Pause all · Mute all · Pin · Pill · Minimize · Close
├──────────────────────────────────────────────────┤
│ [Speakers (Realtek) ▾] 🔊 ━━━━━━━━━●────  70% ⟳  │  ← Output device · Windows volume · Refresh
│ [▶] Lo-fi beats to study to           ⏮ (⏸) ⏭  │
│     YouTube • Edge                               │
│     1:42 ━━━━━●─────────────────────── 3:00:00   │
│     🔊 ━━━━━━━━━━━━━●───────────────  62%         │
│ [S] Blinding Lights                   ⏮ (⏸) ⏭  │
│     The Weeknd • Spotify                         │
│     0:58 ━━━━━━━━━━━●──────────────────── 3:20   │
│     🔊 ━━━━━━━━━━━━━━━━━━━━━━━━●─────  85%        │
│ [V] VLC                               ⏮ (▶) ⏭  │
│     Idle • local player                          │
│     🔊 ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━●  100%       │
└──────────────────────────────────────────────────┘
```

## How it works

| Source | Discovery | Play / Pause · Previous / Next · Seek | Volume |
|---|---|---|---|
| Apps with system media controls (Spotify, Media Player, VLC 4, Store apps, browsers without the extension) | `GlobalSystemMediaTransportControlsSessionManager` events (sessions, playback, media properties, timeline) | `TryTogglePlayPauseAsync` · `TrySkipPrevious/NextAsync` (greyed out when the app does not offer them) · `TryChangePlaybackPositionAsync` | The app's Core Audio session, matched by process name, package family name or install folder ↔ `SourceAppUserModelId` |
| Individual browser tabs (Chrome, Edge, Brave, Opera, Vivaldi **and Firefox**, with the companion extension) | A content script follows `<video>`/`<audio>` events. A small page-world hook also reports media the page cannot see by itself: `new Audio()` that is never attached, and media inside **closed** shadow roots. Reports go over `ws://127.0.0.1:47321`. | `play()` / `pause()` · the site's own previous/next control (greyed out when the page has none, e.g. YouTube outside a playlist) · `currentTime` | YouTube is driven through its own player API, so its saved volume and UI stay in step. Other sites use `el.volume`, falling back to a Web Audio `GainNode` when allowed, or to holding the level against page resets for cross-origin media. The chosen level is re-applied to every new track. |
| Local players with no system media controls (VLC 3, MPC-HC/BE, classic WMP, PotPlayer, foobar2000, AIMP…) | WASAPI session of a known player process | The player's own on-screen button through UI Automation, otherwise `WM_APPCOMMAND` to each of its windows | Core Audio session volume |

**Sleeping tabs.** Browsers freeze or discard background tabs to save memory: Edge's *sleeping tabs*, Chrome's Memory Saver and tab freezing. A sleeping page runs no script, so its media cannot play. Meanwhile the browser's own system media entry can still claim to be "playing" while making no sound. The extension notices sleep three ways: the page's Page Lifecycle `freeze` event, the tab's `frozen`/`discarded` flags, and, failing both, a page that does not acknowledge a command within 1.5 s. The tab then stays in the widget as **"sleeping tab"**, paused, and the browser's own entry stays hidden. Volume and mute changes are remembered without waking it. So is a seek. **Play or Next/Previous wakes it**: the tab is reloaded in the background, and its volume, mute and position are restored before the command runs. Browsers don't let a *discarded* tab play until it has been on screen, so if the browser holds the playback back, the tab is shown for a moment and then the tab you were on comes back (the browser window itself isn't raised). If it still doesn't play (within 20 s, or about 3 s when the browser's autoplay rule is the reason), the row says *press Play to open the tab*, and the next Play brings that tab to the front for you.

Why the extension? Windows puts *all* tabs of a browser into one audio session (`chrome.exe`), so the OS can't set volume per tab. With the extension connected, the browser's single system-media row is replaced by one row per playing tab. Without it, the widget falls back to that system-media row and per-app volume.

Volume uses `ISimpleAudioVolume` and is two-way synced with the Windows Volume Mixer. Some Windows builds no longer hand that interface out (`E_NOINTERFACE`). On those, the widget scales the session's channel volumes through `IChannelAudioVolume`, keeping the balance, and emulates mute. The level you chose is re-applied when a player opens a fresh audio session for its next track.

Nearly everything is event-driven. A few small timers run only while they're needed: one that moves progress bars along each second while something with a timeline is playing, one that tracks when apps without media controls start and stop making sound, and, in tabs with listed media, a 1.5-second check of whether the page's previous/next buttons are available.

## Repository layout

```
FloatingMediaController.sln
src/FloatingMediaController/
  App.xaml(.cs)                   start-up, single instance, crash logging, window swap on backdrop change
  MainWindow.xaml(.cs)            borderless widget: drag, wheel-to-volume, seek, minimize, position restore
  Themes/Styles.xaml              Fluent dark styles (buttons, sliders, scrollbar, menu, tooltips)
  ViewModels/MainViewModel.cs     merges the three sources into one stacked list, routes commands
  ViewModels/SessionViewModel.cs  one row (play state, skip, timeline, volume)
  Services/MediaSessionService.cs GSMTC multi-session watcher (playback, skip, timeline, seek)
  Services/AudioMixerService.cs   Core Audio per-app volume (dedicated MTA COM thread)
  Services/BrowserBridgeServer.cs loopback WebSocket server for the extension
  Services/PlayerCommander.cs     local players: UI Automation button, then WM_APPCOMMAND
  Services/Identity.cs            AUMID ↔ process matching, display names, site names
  Services/IconService.cs         exe / packaged-app / favicon icons
  Infrastructure/Backdrop.cs      optional Windows 11 acrylic (DWM system backdrop)
  Interop/                        hand-written Core Audio COM + Win32 P/Invoke
tests/FloatingMediaController.Tests/  xUnit: unit, bridge stress and UI Automation tests
tests/sites/                      real-website test of the extension (Node, headless Chrome/Edge)
extension/                        companion extension (Manifest V3)
  manifest.json                   Chromium browsers
  manifest.firefox.json           Firefox (renamed to manifest.json when packaged)
  background.js                   bridge connection, per-tab aggregation, command routing
  content.js                      media discovery, reporting and commands (isolated world)
  page-hook.js                    page-world hook: hidden media, site player adapters (YouTube)
.github/workflows/ci.yml          CI/CD pipeline
.github/workflows/site-tests.yml  twice-monthly, optional run on real websites
```

## Requirements

- Windows 10 version 2004 (build 19041) or later, or Windows 11. x64 or ARM64.
- To build: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
- To run the framework-dependent build: [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). The `win-x64-standalone` download needs nothing.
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

## Install the browser extension

### Chrome, Edge, Brave, Opera, Vivaldi

1. Open the extensions page: `chrome://extensions`, `edge://extensions`, `brave://extensions`, `opera://extensions` or `vivaldi://extensions`.
2. Turn on **Developer mode**.
3. Click **Load unpacked** and select the `extension` folder, or the unzipped `FloatingMediaController-Extension-<version>.zip` from a release.
4. The toolbar icon shows a green **ON** badge while the widget is running and connected. The extension retries on its own, so start order doesn't matter.

Tabs that were already open are injected on install. If one stays missing, reload it once. In Edge, check that the site is not on the **restricted sites** list under `edge://settings`, which blocks extensions on that site.

### Firefox (128 or later)

Use `FloatingMediaController-Extension-Firefox-<version>.zip` from a release. Locally, copy `extension/` and rename `manifest.firefox.json` to `manifest.json`.

- **Try it now:** open `about:debugging#/runtime/this-firefox`, click **Load Temporary Add-on…** and pick the zip. Firefox removes temporary add-ons when it closes.
- **Keep it installed:** release Firefox only keeps signed add-ons. Sign the zip as an *unlisted* add-on on [addons.mozilla.org](https://addons.mozilla.org/developers/), which is free and automated, then install the signed `.xpi`. Alternatively, use Firefox Developer Edition, Nightly or ESR with `xpinstall.signatures.required` set to `false` in `about:config`.

With the Firefox extension connected, Firefox's single system-media row is replaced by per-tab rows, as in Chromium browsers.

## Using the widget

- **Drag** from any empty area. The position is saved in physical pixels and restored on the same monitor. If that monitor is gone, the widget moves to the top-right of the primary screen.
- **Progress bar**: click anywhere on it or drag the thumb to seek. It is hidden for live streams.
- **⏮ / ⏭** follow what the source really offers and are greyed out otherwise.
- **Mouse wheel** anywhere over a row changes that row's volume in 5% steps.
- **Output device**: the line under the header shows what everything plays on. Click it to switch, like the Windows volume flyout; next to it are the Windows volume and mute. The communications device that calls use is left alone.
- **Output device per app**: with more than one output device, each row gets a speaker button that sends just that app to another device. Windows remembers the choice. A browser is one app to Windows, so for a tab this moves **all** of that browser's tabs.
- **Refresh ⟳** (also in the right-click menu and on the idle pill) forgets every row and looks for everything again: media sessions, apps, devices and browser tabs. It also reconnects tabs that lost the extension's script and removes rows with nothing behind them.
- **Header**: Settings ⚙ · Pause all · Mute all · Pin (always on top) · Collapse to pill · Minimize to taskbar · Close. The dot next to the counter is green when a browser extension is connected; hover over it for details.
- **Pill mode**: collapsed, or automatically when nothing is playing (a translucent idle pill). Double-click or ▾ to expand.
- **Minimize to taskbar**: the widget gets a taskbar button only while minimized. Click it to bring the widget back.
- **Right-click** anywhere for a quick menu: Settings…, Refresh the list, Always on top, Collapse to pill, Minimize to taskbar, Hide to notification area, Show artwork, Start with Windows, Acrylic glass, Pause all, Mute all, Exit.
- **Windows muted?** If Windows itself is muted (the keyboard's mute key) or its volume is at 0, nothing in the list can be heard, whatever its own level. The widget then says so at the top, with a button to unmute (or to set 20 % if the volume was at 0). The collapsed pill shows a crossed-out speaker that does the same. This follows the default output device. Some headsets and laptops mute in hardware without telling Windows; the widget can't see that.

### Settings

⚙ opens the settings panel next to the widget. Every change applies live and is saved to `settings.json` straight away.

| Setting | What it does |
|---|---|
| **Colour theme** | Midnight (default), Ocean, Forest, Sunset, Rose, Violet, Light. Applies to the widget, its menus, sliders, scrollbar and this panel. The Light theme also switches the window frame to light. |
| **Opacity** | 30–100 % for the whole widget. |
| **Show artwork** | On: album art / video thumbnail (Media Session artwork, the video poster, YouTube thumbnails, Windows media-session thumbnails). Off: the row shows **who is playing** instead: the website's own icon for a browser tab (Spotify in Chrome shows Spotify, not Chrome), the app's own icon otherwise. With artwork on, a small badge keeps the source's icon visible. |
| **Acrylic glass** | See below. |
| **Show other apps while they play sound** | Volume/mute rows for apps without media controls: WSL, virtual machines, call apps, games. |
| **Always on top**, **Start with Windows** | *Start with Windows* is the same entry Settings › Apps › Startup shows. Switching it off there is respected, and the entry follows the exe when a newer copy runs. |
| **Close button hides to the notification area** | On by default. ✕ (also Alt+F4, or closing it from the taskbar) hides the widget to a notification-area icon: the shortcut, a click on the icon or *Show widget* in its menu brings it back, and *Exit* in either menu quits. Off: ✕ exits, and the shortcut can't bring the widget back. Versions before this one had it off; it is switched on once when you update. |
| **Global shortcut** | *Change*, then press the combination; *Clear* turns it off. |

### Global shortcut

Works from any app, by the widget's state:

| Widget is… | Shortcut |
|---|---|
| on screen, expanded | minimizes it to the taskbar |
| minimized, or hidden to the notification area | brings it back and focuses it |
| on screen, collapsed to its pill | doesn't toggle anything: the widget **glows** in the theme's accent for a moment and comes to the front without taking focus, so you can find it |

A combination must include Ctrl, Alt or Win (F13–F24 may stand alone). Combinations Windows reserves (Alt+Tab, Ctrl+Esc, Ctrl+Alt+Del, Win+L) are refused. If another app already owns the combination, the panel says so in red and keeps the previous shortcut. The widget can only answer while it is running: ✕ only hides it, so the shortcut still works, but after **Exit** nothing listens.

### Other sources

| Source | Shown as | Controls |
|---|---|---|
| Apps with Windows media controls (Spotify, Media Player, Musbox, iTunes, foobar2000…) | their media session: title, artist, artwork | everything they offer |
| Local players without them (VLC, MPC-HC, Windows Media Player legacy, PotPlayer, AIMP, Winamp…) | *Playing audio • local player*, with the app's icon | play/pause, previous/next (their own buttons or `WM_APPCOMMAND`), volume, mute |
| **WSL** (Linux apps through WSLg) | *WSL (Linux apps) • Sound from the guest* | volume and mute of everything the guest plays |
| **Virtual machines** (Hyper-V, VirtualBox, VMware, QEMU, Parallels, Remote Desktop) | the hypervisor's name | volume and mute |
| **Calls**: Teams, Zoom, Discord, Slack, Webex, Skype, WhatsApp, Signal, Telegram | *Call audio • volume only*, with a phone icon | volume and mute only |
| **Calls in a browser**: Google Meet, Teams/Zoom/Webex on the web, any WebRTC call | the tab, *… • call audio* | volume and mute only |
| Any other app making sound (games…) | *Playing audio • no media controls* | volume and mute |

Apps without media controls appear after 1.5 s of continuous sound, so notification blips never show, and leave 6 s after they go quiet.

**Calls are never interrupted.** They have no play button. **Pause all** and **Mute all** skip them, and the widget never touches the microphone, capture devices or system volume: the volume slider on a call row only changes that app's own playback level, as the Windows volume mixer does.

### Acrylic glass

The widget is normally a layered (`AllowsTransparency`) window with a translucent dark tint. **Acrylic glass** switches it, live, to an ordinary window with a real DWM acrylic backdrop: `DWMWA_SYSTEMBACKDROP_TYPE = DWMSBT_TRANSIENTWINDOW`, with the frame extended over the client area. DWM then draws the blur, rounded corners, hairline border and shadow. Layered windows can't have a system backdrop, which is why this is a separate mode and not the default look. On Windows 10 the option is hidden.

Settings and a small log live in `%LOCALAPPDATA%\FloatingMediaController\` (`settings.json`, `app.log`).

### Changing the bridge port

Set `"BridgePort"` in `settings.json` and the `PORT` constant at the top of `extension/background.js` to the same value. Then restart the widget and reload the extension.

## Bridge protocol

Extension → widget (JSON text frames):

```jsonc
{ "type": "hello", "browser": "Chrome", "version": "1.6.0" }
{ "type": "snapshot", "tabs": [ Tab, … ] }
{ "type": "tab", "tab": Tab }
{ "type": "tabRemoved", "tabId": 123 }
{ "type": "ping" }
// Tab = { tabId, frameId, title, artist, url, favIconUrl, paused, volume (0–1), muted,
//         position (s), duration (s, null for live), canPrevious, canNext,
//         asleep (frozen/discarded, paused until woken), waking (being reloaded to run a command),
//         needsTab (would not play in the background: the next play brings the tab to the front),
//         artwork (http(s) or data: image URL, or null), kind ("media" | "call": WebRTC stream or meeting site) }
// favIconUrl is the site's own icon as a PNG data: URL when the browser can provide one (Chromium "favicon"
// permission), so sites with SVG icons or none in the tab strip still show their own icon.
```

Widget → extension:

```jsonc
{ "action": "togglePlay", "tabId": 123 }
{ "action": "play" | "pause" | "next" | "previous", "tabId": 123 }
{ "action": "seek",      "tabId": 123, "position": 61.5 }
{ "action": "setVolume", "tabId": 123, "volume": 0.42 }
{ "action": "setMute",   "tabId": 123, "muted": true }
{ "action": "requestSnapshot" }
```

**Security:**
- The server listens on loopback only and rejects any WebSocket upgrade whose `Origin` isn't a browser-extension origin (`chrome-extension://`, `moz-extension://`), so web pages can't control your media.
- It accepts at most 64 connections and 1,000 tabs per connection, and messages up to 1 MiB. It queues at most 2,048 unsent commands per extension.
- Malformed messages are ignored without dropping the connection.
- The page hook only announces media elements and drives the site's own player. It reads no page data and sends nothing off the page.

## Testing

`dotnet test` runs:

- **Unit tests**: handshake, origin policy, app matching (Opera GX, Firefox, Store apps by install folder), timeline and skip parsing, and the channel-volume fallback.
- **Bridge stress tests** (`BridgeStressTests`), against a real server and real WebSocket clients:
  - 20 clients push 100,000 tab updates. The state ends exactly at the latest values, coalesced into about 200 snapshots, and every tab disappears when its client drops.
  - Garbage, plain HTTP, page origins, stalled handshakes, invalid or deeply nested JSON, wrong value types, binary frames and a 3 MiB message don't disturb other clients.
  - 5,000 commands arrive in order. An extension that stops reading hits the queue bound instead of growing memory.
  - The connection and tab limits hold.
- **UI Automation tests** (`PlayerCommanderTests`): a stand-in player window gets its own button clicked, or `WM_APPCOMMAND` when it has none.
- **Feature tests** (`FeatureTests`): shortcut parsing, validation and round-trips; source classification (call apps, WSL vs Remote Desktop `msrdc`, VMs, players); meeting-site detection; which artwork URLs are accepted (no `file:`, `javascript:`, `blob:` or SVG); that every theme defines every brush the XAML uses; settings defaults and the one-time switch of the close button; output device ids.

**Live checks on the running widget** (driven from outside the app, with real key presses and UI Automation):
- Global shortcut: 12/12 alternating presses minimized and restored correctly; 3/3 presses on the collapsed pill glowed and left it on screen; with ✕ set to hide to the notification area, the shortcut brought it back, also after closing the minimized widget from the taskbar.
- Output devices: the Windows volume and mute controls changed Windows itself. Sending one (silent) app to a device, reading that back and returning it to the default worked, and an unknown device was refused. The test PC has a single output device, so **hearing sound move from one device to another was not tested**.
- Refresh: rows of apps, media sessions and tabs all came back. With the extension in Chrome and Edge, a tab whose script had gone was listed again and a row with nothing behind it disappeared.
- Conflict: with another process holding Ctrl+Alt+M first, registration failed with "already used" and the widget kept running.
- Settings: theme, opacity, artwork and shortcut changed in `settings.json` were applied after a restart. A theme picked in the panel applied live to every element and was saved. 60 % opacity measured as 57 % brightness against black.
- Sources: Media Player, legacy Windows Media Player, WSL (`paplay` through WSLg), a stand-in `Zoom.exe` and a generic app each got the expected row; *Pause all* left the call and the generic app alone.

**Real sites** were tested in headless Chrome, Edge and Brave with the extension and a fake bridge, checking the page's own player after every command: see [Websites](#websites). Those results are a snapshot of December 2026; the [site test](#site-test) repeats the main ones twice a month.

**Sleeping tabs** were tested in headless Edge driven over the DevTools protocol. Each case started with a playing tab, paused at about 4 s, then put it to sleep:
- frozen (the `freeze` event fires, as with Edge sleeping tabs)
- discarded (Edge gave it a new tab id)
- stopped in the debugger, so there was no event and no flag at all

In every case, a volume change while asleep was kept without waking the tab. Play then woke it in about a second, at the same position and the new volume. Since then, a tab that gives no answer while the browser says it is awake is taken to be busy for up to 15 seconds before it is woken: waking reloads the page, and a slow page lost its place that way.

With **real YouTube tabs** in Chrome and Edge, a frozen tab played again about 2 s after Play, and a discarded one, which the browser holds until it has been shown, after about 6 s, with the previous tab in front again. A page blocked by the autoplay rule and a page that no longer had any media both ended at *press Play to open the tab*.

The extension was also exercised in **headless Edge and Firefox** against a fake bridge, with these cases:
- detached `new Audio()`
- autoplay in a closed shadow root
- `play()` in a closed root nested inside another closed root
- a cross-origin page that resets its own volume

Each case covered volume, pause, mute and resume. Other runs checked:
- YouTube: player-API volume kept across Next, and Previous availability.
- A stress page: 300 media elements, 40 short `new Audio()` blips, 20 iframes with audio and constant DOM churn, hit by 500 commands in 41 ms. It ended in exactly the last state sent.
- The full scan for media takes about 2.6 ms on a 5,000-element YouTube page.

**End to end**, three fake extensions connected to the running widget and flooded it with 150 tabs and about 2,400 tab updates a second, twice:
- The message loop stayed responsive: typically under 30 ms, at worst 225 ms when 150 rows appeared at once.
- The widget used about one core while flooded.
- Memory went back to 60–75 MB once the tabs were gone, the same after the second flood as after the first.

While an accessibility client (a screen reader, UI Automation) is reading the window, WPF builds accessibility objects for every new row, so the same flood can stall the UI for seconds. Realistic pages send a few updates per media event, not thousands a second.

### Site test

`tests/sites/site-test.mjs` plays media in a headless browser, sends the widget's commands and checks the page's own player after each one. It needs Node 22 and Chrome or Edge, nothing to install:

```
node tests/sites/site-test.mjs                  # the test's own pages, about two minutes
node tests/sites/site-test.mjs sites            # the main real websites
node tests/sites/site-test.mjs all              # everything in sites.json, about half an hour
node tests/sites/site-test.mjs youtube jamendo  # only these
```

It has two parts:

- **Its own pages** run in the normal CI for every pull request (*Extension in a browser*). They need no internet and cover the ways real players work: media keys, labelled buttons with a player that resets its volume, sound that is not part of the page, a closed shadow root, a player embedded from another site and a page too busy to answer. There are no retries: a failure here is a real one.
- **Real websites** are the separate, optional workflow **Site tests**. It runs on the 1st and 15th of each month, or by hand from *Actions › Site tests › Run workflow*. It never runs for a pull request, so a website can't block a merge.

| Result | Meaning |
|---|---|
| ✅ pass | Everything checked works. The test's own pages get a single try. A real website gets up to three, and each control has to work in at least one; the detail column says so when it took more than one. |
| ❌ broken | Media played, but the same control failed in every try. For a website this is a warning on the run, and a scheduled run also opens an issue (or comments on the open one). |
| ➖ did not start | The test couldn't get media playing: a bot check, region, login or changed page. It says nothing about the extension. GitHub's servers are blocked more often than a home connection. The same goes for a single step: if Next moves on but the site refuses to play that item (YouTube's "confirm you're not a bot"), Next is reported as not checked. |

Sites that need an account or refuse automated browsers (Gaana, JioSaavn, Netflix, the full Spotify player…) can't be covered this way. To add a site, add a line to `tests/sites/sites.json`; `"extra": true` leaves it out of the twice-monthly run. GitHub pauses scheduled workflows in public repositories after 60 days without activity; the Actions page then has a button to turn it back on.

## CI / CD

`.github/workflows/ci.yml` runs on every push to `main`, on pull requests and manually:

| Job | Runner | What it does |
|---|---|---|
| **Browser extension** | ubuntu-latest | Validates both manifests (files exist, page hook present, versions match), syntax-checks every script, packages `FloatingMediaController-Extension-<ver>.zip` and `…-Extension-Firefox-<ver>.zip` |
| **Extension in a browser** | ubuntu-latest | Plays media on test pages in headless Chrome and checks the widget's controls: see [Site test](#site-test) |
| **Windows app** | windows-latest | Restores, builds Release, runs the xUnit tests, publishes single-file `win-x64`, `win-arm64` (framework-dependent) and `win-x64-standalone` (self-contained), zips them |
| **GitHub Release** | ubuntu-latest | On a `v*` tag only: attaches all zips to a GitHub Release with generated notes |

Download builds from the run's **Artifacts** section. To cut a release:

```bash
git tag v1.3.0
git push origin v1.3.0
```

The tag (without the `v`) becomes the assembly version. Dependabot keeps actions and NuGet packages up to date.

## Performance notes

- **Almost no polling.** GSMTC WinRT events, Core Audio callbacks and WebSocket pushes drive every update. The Core Audio thread blocks on an empty queue when idle. The extension's only periodic traffic is a 20-second keep-alive and a 30-second check for closed or sleeping tabs.
- **Coalesced bridge state.** A burst of extension messages becomes at most one snapshot every 15 ms, built after the last of them, and snapshots are delivered in order.
- **Footprint tuning:** workstation non-concurrent GC, English-only resources, and a one-off working-set trim five seconds after start-up.
- **Targets:** under 0.5% idle CPU and under 45 MB RAM. WPF's baseline is the biggest fixed cost, so check the numbers on your own machine in Task Manager, once the working set has settled after start-up. They vary with GPU driver, DPI and how many rows are visible.

## Compatibility

Tested on Windows 11 (December 2026) with extension 1.5.0, and a selection again with 1.6.0 (desktop sources and call audio: 1.4.0). *Verified* means exercised end-to-end here, by automation or by hand; *expected* means it relies on the same mechanism as a verified case but couldn't be run here.

| Browser | Status |
|---|---|
| Edge 158 | verified: real sites below, local test pages, sleeping tabs |
| Chrome 158 | verified: real sites below (branded Chrome no longer accepts `--load-extension`; tests load it through DevTools) |
| Brave 159 | verified: real sites below |
| Firefox 128+ | verified: local test pages (play/pause/seek/volume/mute, detached and closed media). The real sites below were **not** run in Firefox. Site icons come from the tab (Firefox has no favicon API); SVG icons are rasterised. |
| Opera / Opera GX, Vivaldi | expected (Chromium, same extension); Opera GX used daily during development |

### Websites

Every site below was opened in headless Chrome, Edge and Brave, media was started, and the widget's commands were sent to it. Each result was read **from the page's own player**, not from what the extension reported: did it really pause, is its volume really 30 %, is it still 30 % eight seconds later and after *Next*, did it really jump. One row per tab and removal on close were checked too.

✅ works · ➖ the page offers nothing to control here (a single video, a live stream, or a disabled button), so the widget greys it out · ⚠️ see the note

| Site (what was played) | Play / pause | Volume, mute | Seek | Previous / next | Artwork |
|---|---|---|---|---|---|
| YouTube: video | ✅ | ✅ | ✅ | Next ✅, Previous ➖ | ✅ |
| YouTube: Mix / playlist | ✅ | ✅ | ✅ | ✅ | ✅ |
| YouTube: Shorts (opened directly, and from a video) | ✅ | ✅ | ✅ | ✅ | ✅ |
| YouTube: live stream | ✅ | ✅ | ✅ | Next ✅, Previous ➖ | ✅ |
| Apple Music (previews, no login) | ✅ | ✅ | ✅ | ✅ | ✅ |
| Jamendo | ✅ | ✅ | ✅ | ✅ | site icon |
| Radio Garden | ✅ | ✅ | ➖ live | ✅ changes station | ✅ |
| PeerTube | ✅ | ✅ | ✅ | Next ✅, Previous ➖ | ✅ |
| Spotify embedded player (30 s previews) | ✅ | ✅ | ✅ | ➖ | site icon |
| SoundCloud embedded player | ✅ | ✅ | ✅ | ➖ | ✅ |
| Internet Archive (audio, video) | ✅ | ✅ | ✅ | ➖ | ✅ |
| Saregama (homepage song) | ✅ | ✅ | ✅ | ➖ | site icon |
| Twitch (live) | ✅ | ✅ | ➖ live | ➖ | ✅ |
| Streamable | ✅ | ✅ | not tested (clip too short) | ➖ | site icon |
| Wikimedia Commons | ✅ | ✅ | ✅ | ➖ | site icon |
| Video.js, Plyr and hls.js demo pages (players used by many smaller sites) | ✅ | ✅ | ✅ | ➖ | site icon |
| Apple Podcasts | ✅ | ✅ | ✅ | ⚠️ 1 | ✅ |
| BBC Sounds (live radio) | ✅ | ✅ | not tested (live) | ⚠️ 2 | ✅ |
| Vimeo embedded player | ✅ | ✅ | ✅ | ➖ | ✅ |
| JioHotstar (homepage clip only) | ✅ | ✅ | ✅ | ➖ | site icon |
| MX Player (free episode, homepage trailer) | ✅ | ✅ | ⚠️ 3 | ➖ | site icon |

1. With a single episode in the queue, *Next* ends it and *Previous* then does nothing. Not tested with a longer queue.
2. *Previous* goes back several hours in the stream. *Next* does nothing while you are already at the live point.
3. Jumping a minute ahead worked. A jump of about 14 minutes right after starting an episode often left it paused, and *Play* didn't revive it. The same jump with the site's own slider wasn't tested.

The last three rows were tested in Chrome and Edge only: their videos didn't start in headless Brave.

**Not tested, so nothing is promised for these:**

| Site | Why |
|---|---|
| Gaana, JioSaavn, ZEE5, NDTV live | the site refuses automated browsers ("Access Denied") |
| Bandcamp, Mixcloud, Rumble, Reddit, vimeo.com pages | bot check or block, which the tests don't try to get past |
| Spotify web player, SoundCloud website | playback didn't start without a login in an automated browser; only their embedded players are tested |
| YouTube Music | refused the automated browser this time; an earlier extension version was verified in Edge, including previous/next |
| Netflix, Prime Video, Disney+ and other subscription services | need an account; not attempted |
| Hungama, SonyLIV, Dailymotion, Kick, Odysee, Bilibili, Deezer, TIDAL, Audiomack, TuneIn, SomaFM, NTS, Free Music Archive, Facebook, TikTok, TED | the test couldn't start playback (login, age or region limits, page not available, or a player the test couldn't operate) |

Most of these probably behave like the tested ones, since browsers give them the same `<audio>`/`<video>` elements, but players do have their own quirks: this round of tests found four bugs on sites that had been assumed to work. If one misbehaves, please open an issue with the page address.

| Other web audio | Status |
|---|---|
| Google Meet-style calls | verified with a WebRTC loopback call: shown as call audio, volume/mute only |

### Desktop sources

| Desktop source | Status |
|---|---|
| Media Player (Windows 11), Spotify app, Musbox | verified (Media Player here; the others share the same Windows media-session path) |
| Windows Media Player (legacy) | verified: local player row, play/pause, app icon |
| WSL (WSLg) | verified with `paplay` in a WSL distro: *WSL (Linux apps)* row, volume/mute |
| Call apps | verified with a stand-in process named `Zoom.exe`: call row, no play button, untouched by Pause all |
| Other apps | verified: volume/mute row named after the app |
| VLC, Hyper-V, VirtualBox, VMware | expected: not installed on the test machine; detection is by process name |

## Long-term maintenance

**Are there a lot of dependencies to manage?** Few in the usual sense, but the widget does rely on software it doesn't control. The app ships with no third-party packages (only the test project uses NuGet) and the extension has no npm packages. The core works through general Windows and browser features. A smaller layer is written for particular sites and apps, and that is the part that needs upkeep.

| Layer | What depends on it | Likely to break? | If it breaks |
|---|---|---|---|
| **Windows APIs**: system media sessions, Core Audio, UI Automation, tray, hotkey | Everything on the desktop side | Rarely | Affects many sources at once. It has happened: some Windows builds stopped handing out `ISimpleAudioVolume`, so there is a fallback. |
| **Undocumented Windows interfaces** (`AudioRouting.cs`): switching the default output device, output device per app | Only those two features. Windows offers no public API for them; EarTrumpet relies on the same ones | With a major Windows update | Choosing a device does nothing (the log says why); *Windows sound settings…* in the same menu still works |
| **Web standards**: `<video>`/`<audio>`, Media Session, WebSocket | Tab detection, play/pause, seek, volume, titles, artwork on any site | Rarely | Affects tabs on many sites |
| **Browser extension platform**: Manifest V3, sleeping tabs, autoplay rules | The extension in every browser | Now and then | Browsers fall back to one row each, with one volume for the whole browser |
| **How a site uses its player**: replacing videos, resetting volume, autoplaying in background tabs | Correct rows and a steady volume | Now and then | Wrong or duplicate rows, or the volume jumping, on that site |
| **Site-specific code** (next table) | Previous/next on a few big sites, YouTube volume | **Most likely**: sites change their pages without notice | Only that feature on that site |
| **Lists of app names** (`Identity.cs`) | Recognising local players, call apps, virtual machines and browsers | When an app is renamed or a new one appears | See *App-specific parts* |

### Site-specific parts

| Site | What is specific | Where | If the site changes |
|---|---|---|---|
| YouTube | Volume and mute through YouTube's own player | `page-hook.js` | Falls back to the generic volume control, which YouTube may reset |
| YouTube (with Shorts), YouTube Music, Spotify, SoundCloud | The page's previous/next buttons | `SKIP_BUTTONS` in `content.js` | The generic way below is used; if that finds nothing, the buttons are greyed out |
| YouTube | Thumbnail address, used when the page offers no artwork | `artworkOf` in `content.js` | The site icon is shown instead |
| Meeting sites (Meet, Teams, Zoom, Webex…) | Web addresses | `MeetingSite` in `Identity.cs` | Calls are still recognised when they play a WebRTC stream |
| Well-known sites | Friendly names only | `SiteNames` in `Identity.cs` | The address is shown, e.g. `example.com` |

Any other site uses the generic path: play/pause, seek, volume and mute need no site-specific code. Previous/next use what the site does for the keyboard's media keys (its Media Session handlers, whatever the page's language). Failing that, they use a button whose English label or tooltip says *Next*/*Previous*, alone or with *track*, *song*, *video*, *station* or *episode*. With neither, they are greyed out.

### App-specific parts

- **Apps with Windows media controls** (Spotify, Media Player…) need no app-specific code for play, pause, skip or seek. Volume needs the app matched to its audio session, which is automatic for most apps and has special cases for Firefox and Opera.
- **Players without them** (VLC 3, MPC-HC, PotPlayer…) are found by process name and driven by their English button names, with `WM_APPCOMMAND` as the fallback. One that isn't in the list gets volume and mute only, while it makes sound.
- **Call apps and virtual machines** are recognised by process name. One that isn't in the list is shown as an ordinary app, still with volume and mute. For a call app that also means **Mute all** no longer skips it.

### What needs regular attention

- **.NET version:** the app uses .NET 10 (LTS), supported until 14 November 2028. Move to a newer LTS version before then. The `win-x64-standalone` build carries its own copy of .NET, so it only gets runtime fixes through a new release.
- **YouTube, after a redesign:** check volume, previous/next in a Mix, and a restored background tab. Most site-specific fixes so far were for YouTube.
- **Extension updates:** an unpacked extension doesn't update itself. Replace the files, reload the extension, then reload tabs that were already open.
- **Firefox:** each new extension version has to be signed again to stay installed in release Firefox.
- **CI actions and test packages:** Dependabot opens a grouped pull request every month. It doesn't move the app to a new .NET version.

CI covers the widget with unit tests and the extension with test pages in a real browser. Real websites are covered by the separate [site test](#site-test), twice a month, as far as they let an automated browser in. For the rest, a change shows up as a bug report.

**What to expect:** with only occasional upkeep, basic control of media apps and browser tabs should keep working for years, because it rests on stable, public APIs. Expect small fixes from time to time for individual sites, mostly YouTube.

## Remaining limitations

These are platform limits rather than gaps in the widget:

- **Pure Web Audio playback has no media element.** Some games and DAWs play through `AudioBufferSourceNode` or `OscillatorNode` with no `<audio>`/`<video>` at all, so there is nothing per-tab to control. Such tabs fall back to the browser's own system-media row and per-app volume.
- **Waking a sleeping tab reloads it.** Page state other than the media position is lost, as when the browser restores a discarded tab. If the browser's autoplay policy blocks sound on that site, the row says *press Play to open the tab*, and there it takes a click on the page's own play button. Sites you play media on regularly, such as YouTube, are allowed to autoplay.
- **Already-open tabs at install time.** In tabs open before the extension was installed or updated, closed shadow roots created earlier, and `new Audio()` started earlier, are found once they next play. Reload the tab to be sure.
- **Firefox signing.** Release Firefox only keeps signed add-ons installed. See [Firefox](#firefox-128-or-later) for signing it for yourself.
- **Pages that keep resetting volume.** For cross-origin media the widget re-applies your level whenever the page resets it, but only up to six times in three seconds. After that the page's level is shown, so the two never loop. Same-origin, `blob:` and CORS media use a Web Audio gain instead, which pages can't override. Cross-origin media can't use it, because browsers silence such audio when it's routed through Web Audio.
- **Local players** are driven by their English button names (*Play*, *Pause*, *Next*, *Previous*, …) or by `WM_APPCOMMAND`. A player with neither, or with localized names, needs its own system media controls.
- **Acrylic glass** needs Windows 11 22H2 (build 22621) or later. In acrylic mode, the collapsed pill uses DWM's rounded corners instead of a full capsule.
- **Apps without media controls** (WSL, virtual machines, call apps, games) have nothing to pause or skip from outside, so they get volume and mute only. For WSL and VMs that is one level for everything the guest plays: Windows sees one stream from the WSLg client or the hypervisor, not the Linux/guest apps inside it. Media keys sent to a VM window are handled by the guest, not by the widget.
- **Call detection** is by app (known call apps) and, in a browser, by a WebRTC stream played through a media element or a meeting site's address. A call app that isn't in the list shows as an ordinary app (still volume/mute only, since it has no media controls).
- **Not every website has been tested.** Some block automated browsers or need an account (Gaana, JioSaavn, Netflix, the full Spotify player…). [Websites](#websites) lists what was tested, function by function, and what wasn't.
- **The global shortcut needs the widget running.** After *Exit* nothing can answer it.
- **No equalizer, left/right balance or volume above 100 %.** Windows has no per-app controls for these; apps that offer them install an audio driver or process the sound themselves.
