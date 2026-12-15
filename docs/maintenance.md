# Long-term maintenance

[← Back to the README](../README.md)

## What the widget depends on

**Are there a lot of dependencies to manage?** Few in the usual sense, but the widget does rely on software it doesn't control. The app ships with no third-party packages (only the test project uses NuGet) and the extension has no npm packages. The core works through general Windows and browser features. A smaller layer is written for particular sites and apps, and that is the part that needs upkeep.

| Layer | What depends on it | Likely to break? | If it breaks |
|---|---|---|---|
| **Windows APIs**: system media sessions, Core Audio, UI Automation, tray, hotkey | Everything on the desktop side | Rarely | Affects many sources at once. It has happened: some Windows builds stopped handing out `ISimpleAudioVolume`, so there is a fallback. |
| **Undocumented Windows interfaces** (`AudioRouting.cs`): switching the default output device, output device per app | Only those two features. Windows offers no public API for them; EarTrumpet relies on the same ones | With a major Windows update | Choosing a device does nothing (the log says why); *Windows sound settings…* in the same menu still works |
| **Web standards**: `<video>`/`<audio>`, Media Session, WebSocket | Tab detection, play/pause, seek, volume, titles, artwork on any site | Rarely | Affects tabs on many sites |
| **Browser extension platform**: Manifest V3, sleeping tabs, autoplay rules | The extension in every browser | Now and then | Browsers fall back to one row each, with one volume for the whole browser |
| **How a site uses its player**: replacing videos, resetting volume, autoplaying in background tabs | Correct rows and a steady volume | Now and then | Wrong or duplicate rows, or the volume jumping, on that site |
| **Site-specific code** ([below](#site-specific-parts)) | Previous/next on a few big sites, YouTube volume | **Most likely**: sites change their pages without notice | Only that feature on that site |
| **Lists of app names** (`Identity.cs`) | Recognising local players, call apps, virtual machines and browsers | When an app is renamed or a new one appears | See *App-specific parts* |

## Site-specific parts

| Site | What is specific | Where | If the site changes |
|---|---|---|---|
| YouTube | Volume and mute through YouTube's own player | `page-hook.js` | Falls back to the generic volume control, which YouTube may reset |
| YouTube (with Shorts), YouTube Music, Spotify, SoundCloud | The page's previous/next buttons | `SKIP_BUTTONS` in `content.js` | The generic way below is used; if that finds nothing, the buttons are greyed out |
| YouTube | Thumbnail address, used when the page offers no artwork | `artworkOf` in `content.js` | The site icon is shown instead |
| Meeting sites (Meet, Teams, Zoom, Webex…) | Web addresses | `MeetingSite` in `Identity.cs` | Calls are still recognised when they play a WebRTC stream |
| Well-known sites | Friendly names only | `SiteNames` in `Identity.cs` | The address is shown, e.g. `example.com` |

Any other site uses the generic path: play/pause, seek, volume and mute need no site-specific code. Previous/next use what the site does for the keyboard's media keys (its Media Session handlers, whatever the page's language). Failing that, they use a button whose English label or tooltip says *Next*/*Previous*, alone or with *track*, *song*, *video*, *station* or *episode*. With neither, they are greyed out.

## App-specific parts

- **Apps with Windows media controls** (Spotify, Media Player…) need no app-specific code for play, pause, skip or seek. Volume needs the app matched to its audio session, which is automatic for most apps and has special cases for Firefox and Opera.
- **Players without them** (VLC 3, MPC-HC, PotPlayer…) are found by process name and driven by their English button names, with `WM_APPCOMMAND` as the fallback. One that isn't in the list gets volume and mute only, while it makes sound.
- **Call apps and virtual machines** are recognised by process name. One that isn't in the list is shown as an ordinary app, still with volume and mute. For a call app that also means **Mute all** no longer skips it.

## What needs regular attention

- **.NET version:** the app uses .NET 10 (LTS), supported until 14 November 2028. Move to a newer LTS version before then. The `win-x64-standalone` build carries its own copy of .NET, so it only gets runtime fixes through a new release.
- **YouTube, after a redesign:** check volume, previous/next in a Mix, and a restored background tab. Most site-specific fixes so far were for YouTube.
- **Extension updates:** upload each new version to the [Chrome Web Store](https://chromewebstore.google.com/detail/floating-media-controller/ednfbmchhojhghkfbijfmfldjkbhbofb) and [Firefox Add-ons](https://addons.mozilla.org/en-US/firefox/addon/float-media-controller-bridge/); browsers then update it by themselves. A copy loaded by hand doesn't update: replace the files, reload the extension, then reload tabs that were already open.
- **CI actions and test packages:** Dependabot opens a grouped pull request every month. It doesn't move the app to a new .NET version.

CI covers the widget with unit tests and the extension with test pages in a real browser. Real websites are covered by the separate [site test](testing.md#site-test), twice a month, as far as they let an automated browser in. For the rest, a change shows up as a bug report.

**What to expect:** with only occasional upkeep, basic control of media apps and browser tabs should keep working for years, because it rests on stable, public APIs. Expect small fixes from time to time for individual sites, mostly YouTube.
