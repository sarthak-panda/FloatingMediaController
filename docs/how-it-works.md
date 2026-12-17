# How it works

[← Back to the README](../README.md)

## Sources

| Source | Discovery | Play / Pause · Previous / Next · Seek | Volume |
|---|---|---|---|
| Apps with system media controls (Spotify, Media Player, VLC 4, Store apps, browsers without the extension) | `GlobalSystemMediaTransportControlsSessionManager` events (sessions, playback, media properties, timeline) | `TryTogglePlayPauseAsync` · `TrySkipPrevious/NextAsync` (greyed out when the app does not offer them) · `TryChangePlaybackPositionAsync` | The app's Core Audio session, matched by process name, package family name or install folder ↔ `SourceAppUserModelId` |
| Individual browser tabs (Chrome, Edge, Brave, Opera, Vivaldi **and Firefox**, with the companion extension) | A content script follows `<video>`/`<audio>` events. A small page-world hook also reports media the page cannot see by itself: `new Audio()` that is never attached, and media inside **closed** shadow roots. Reports go over `ws://127.0.0.1:47321`. | `play()` / `pause()` · the site's own previous/next control (greyed out when the page has none, e.g. YouTube outside a playlist) · `currentTime` | YouTube is driven through its own player API, so its saved volume and UI stay in step. Other sites use `el.volume`, falling back to a Web Audio `GainNode` when allowed, or to holding the level against page resets for cross-origin media. The chosen level is re-applied to every new track. |
| Local players with no system media controls (VLC 3, MPC-HC/BE, classic WMP, PotPlayer, foobar2000, AIMP…) | WASAPI session of a known player process | The player's own on-screen button through UI Automation, otherwise `WM_APPCOMMAND` to each of its windows | Core Audio session volume |

**Sleeping tabs.** Browsers freeze or discard background tabs to save memory: Edge's *sleeping tabs*, Chrome's Memory Saver and tab freezing. A sleeping page runs no script, so its media cannot play. Meanwhile the browser's own system media entry can still claim to be "playing" while making no sound. The tab then stays in the widget as **"sleeping tab"**, paused, and the browser's own entry stays hidden.

Whether a tab sleeps is for its page to say. Browser events, the page's `freeze` event and the tab's `frozen` flag only make the extension look: it asks the page, and a page that answers is awake. The flag alone can't be trusted. Edge and Chrome keep saying `frozen: true` about a tab that was frozen, then discarded, then loaded again, even while it plays. Only `discarded` is taken at its word. A page that doesn't answer although the browser says it is awake is just busy.

Volume, mute and seek are remembered without waking the tab. **Play or Next/Previous wakes it**:

1. A *frozen* tab is shown for a moment, which lets its page go on where it was. Nothing is reloaded.
2. A *discarded* tab has no page left, so it is loaded again. Its volume, mute and position are restored before the command runs. If an advert comes first, the position waits for the video. Browsers may hold back the sound until the tab has been on screen; then it is shown for a moment too.
3. Afterwards the tab you were on comes back. The browser window itself isn't raised.

After a reload, **only what played before is started**, recognised by its address, length, poster image or YouTube video ID. A feed such as X or Reddit shows other posts each time, and starting one of those would play something you never chose. If the media isn't there, or doesn't start within 20 s (about 3 s when the browser's autoplay rule is the reason), the row says *press Play to open the tab*, and the next Play brings that tab to the front for you.

Rows of sleeping tabs are also kept in the browser's session storage, because a sleeping page can't report itself again if the browser stops the extension in between.

Why the extension? Windows puts *all* tabs of a browser into one audio session (`chrome.exe`), so the OS can't set volume per tab. With the extension connected, the browser's single system-media row is replaced by one row per playing tab. Without it, the widget falls back to that system-media row and per-app volume.

Volume uses `ISimpleAudioVolume` and is two-way synced with the Windows Volume Mixer. Some Windows builds no longer hand that interface out (`E_NOINTERFACE`). On those, the widget scales the session's channel volumes through `IChannelAudioVolume`, keeping the balance, and emulates mute. The level you chose is re-applied when a player opens a fresh audio session for its next track.

Nearly everything is event-driven. A few small timers run only while they're needed: one that moves progress bars along each second while something with a timeline is playing, two that track when apps without media controls start and stop making sound, and, in tabs with listed media, a 1.5-second check of whether the page's previous/next buttons are available.

## Acrylic glass

The widget is normally a layered (`AllowsTransparency`) window with a translucent dark tint. **Acrylic glass** switches it, live, to an ordinary window with a real DWM acrylic backdrop: `DWMWA_SYSTEMBACKDROP_TYPE = DWMSBT_TRANSIENTWINDOW`, with the frame extended over the client area. DWM then draws the blur, rounded corners, hairline border and shadow. Layered windows can't have a system backdrop, which is why this is a separate mode and not the default look. On Windows 10 the option is hidden.

Settings and a small log live in `%LOCALAPPDATA%\FloatingMediaController\` (`settings.json`, `app.log`).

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
//         asleep (frozen/discarded, paused until woken), waking (being brought back to run a command),
//         needsTab (would not play in the background: the next play brings the tab to the front),
//         artwork (http(s) or data: image URL, or null), kind ("media" | "call": a live WebRTC stream that can be heard) }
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

## Changing the bridge port

Set `"BridgePort"` in `settings.json` and the `PORT` constant at the top of `extension/background.js` to the same value. Then restart the widget and reload the extension.

## Performance

- **An open stream is not sound.** Browsers, call apps and games keep their audio stream open with nothing in it, and Windows calls that "active". So an app without media controls is listed by its measured level (`IAudioMeterInformation`), read four times a second only for such apps while they have a stream open. A call in a tab goes by the browser's `audible` flag; Firefox leaves calls out of it, so there the extension measures the stream itself. Message sounds and ringtones are not listed once they stop.
- **Almost no polling.** GSMTC WinRT events, Core Audio callbacks and WebSocket pushes drive every update. The Core Audio thread blocks on an empty queue when idle. The extension's only periodic traffic is a 20-second keep-alive and a 30-second check for closed or sleeping tabs.
- **Coalesced bridge state.** A burst of extension messages becomes at most one snapshot every 15 ms, built after the last of them, and snapshots are delivered in order.
- **Footprint tuning:** workstation non-concurrent GC, English-only resources, and a one-off working-set trim five seconds after start-up.
- **Targets:** under 0.5% idle CPU and under 45 MB RAM. WPF's baseline is the biggest fixed cost, so check the numbers on your own machine in Task Manager, once the working set has settled after start-up. They vary with GPU driver, DPI and how many rows are visible.
