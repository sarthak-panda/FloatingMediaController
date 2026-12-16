# Compatibility and limitations

[← Back to the README](../README.md)

## Browsers

Tested on Windows 11 (December 2026) with extension 1.5.0, and a selection again with 1.6.0 (desktop sources and call audio: 1.4.0). *Verified* means exercised end-to-end here, by automation or by hand; *expected* means it relies on the same mechanism as a verified case but couldn't be run here.

| Browser | Status |
|---|---|
| Edge 158 | verified: real sites below, local test pages, sleeping tabs |
| Chrome 158 | verified: real sites below (branded Chrome no longer accepts `--load-extension`; tests load it through DevTools) |
| Brave 159 | verified: real sites below |
| Firefox 128+ | verified: local test pages (play/pause/seek/volume/mute, detached and closed media). The real sites below were **not** run in Firefox. Site icons come from the tab (Firefox has no favicon API); SVG icons are rasterised. |
| Opera / Opera GX, Vivaldi | expected (Chromium, same extension); Opera GX used daily during development |

## Websites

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

## Desktop sources

| Desktop source | Status |
|---|---|
| Media Player (Windows 11), Spotify app, Musbox | verified (Media Player here; the others share the same Windows media-session path) |
| Windows Media Player (legacy) | verified: local player row, play/pause, app icon |
| WSL (WSLg) | verified with `paplay` in a WSL distro: *WSL (Linux apps)* row, volume/mute |
| Call apps | verified with a stand-in process named `Zoom.exe`: call row, no play button, untouched by Pause all |
| Other apps | verified: volume/mute row named after the app |
| VLC, Hyper-V, VirtualBox, VMware | expected: not installed on the test machine; detection is by process name |

## Limitations

These are platform limits rather than gaps in the widget:

- **Pure Web Audio playback has no media element.** Some games and DAWs play through `AudioBufferSourceNode` or `OscillatorNode` with no `<audio>`/`<video>` at all, so there is nothing per-tab to control. Such tabs fall back to the browser's own system-media row and per-app volume.
- **Waking a discarded tab reloads it.** Page state other than the media position is lost, as whenever the browser restores such a tab. A tab that is only frozen goes on where it was.
- **Feeds (X, Reddit, Instagram…) may have lost the post.** After a reload they show other posts. The widget doesn't start one of those instead: the row says *press Play to open the tab*.
- **Autoplay rules.** If the browser's autoplay policy blocks sound on that site, the row says *press Play to open the tab*, and there it takes a click on the page's own play button. Sites you play media on regularly, such as YouTube, are allowed to autoplay.
- **Already-open tabs at install time.** In tabs open before the extension was installed or updated, closed shadow roots created earlier, and `new Audio()` started earlier, are found once they next play. Reload the tab to be sure.
- **Pages that keep resetting volume.** For cross-origin media the widget re-applies your level whenever the page resets it, but only up to six times in three seconds. After that the page's level is shown, so the two never loop. Same-origin, `blob:` and CORS media use a Web Audio gain instead, which pages can't override. Cross-origin media can't use it, because browsers silence such audio when it's routed through Web Audio.
- **Local players** are driven by their English button names (*Play*, *Pause*, *Next*, *Previous*, …) or by `WM_APPCOMMAND`. A player with neither, or with localized names, needs its own system media controls.
- **Acrylic glass** needs Windows 11 22H2 (build 22621) or later. In acrylic mode, the collapsed pill uses DWM's rounded corners instead of a full capsule.
- **Apps without media controls** (WSL, virtual machines, call apps, games) have nothing to pause or skip from outside, so they get volume and mute only. For WSL and VMs that is one level for everything the guest plays: Windows sees one stream from the WSLg client or the hypervisor, not the Linux/guest apps inside it. Media keys sent to a VM window are handled by the guest, not by the widget.
- **Call detection** is by app (known call apps) and, in a browser, by a WebRTC stream played through a media element or a meeting site's address. A call app that isn't in the list shows as an ordinary app (still volume/mute only, since it has no media controls).
- **Not every website has been tested.** Some block automated browsers or need an account (Gaana, JioSaavn, Netflix, the full Spotify player…). [Websites](#websites) lists what was tested, function by function, and what wasn't.
- **The global shortcut needs the widget running.** After *Exit* nothing can answer it.
- **No equalizer, left/right balance or volume above 100 %.** Windows has no per-app controls for these; apps that offer them install an audio driver or process the sound themselves.
