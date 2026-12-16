# Building and contributing

[← Back to the README](../README.md)

See also [how it works](how-it-works.md), [testing](testing.md) and [maintenance](maintenance.md).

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

## Load the extension from source

Most people should install it from the [Chrome Web Store](https://chromewebstore.google.com/detail/floating-media-controller/ednfbmchhojhghkfbijfmfldjkbhbofb) or [Firefox Add-ons](https://addons.mozilla.org/en-US/firefox/addon/float-media-controller-bridge/). Use these steps to run your own changes, or a version the stores don't have yet. Turn the store copy off meanwhile, or tabs may be listed twice.

### Chrome, Edge, Brave, Opera, Vivaldi

1. Open the extensions page: `chrome://extensions`, `edge://extensions`, `brave://extensions`, `opera://extensions` or `vivaldi://extensions`.
2. Turn on **Developer mode**.
3. Click **Load unpacked** and select the `extension` folder, or the unzipped `FloatingMediaController-Extension-<version>.zip` from a release.
4. The toolbar icon shows a green **ON** badge while the widget is running and connected. The extension retries on its own, so start order doesn't matter.

Tabs that were already open are injected on install. If one stays missing, reload it once. In Edge, check that the site is not on the **restricted sites** list under `edge://settings`, which blocks extensions on that site.

### Firefox (128 or later)

Use `FloatingMediaController-Extension-Firefox-<version>.zip` from a release. Locally, copy `extension/` and rename `manifest.firefox.json` to `manifest.json`.

- **Try it now:** open `about:debugging#/runtime/this-firefox`, click **Load Temporary Add-on…** and pick the zip. Firefox removes temporary add-ons when it closes.
- **Keep your own build installed:** release Firefox only keeps signed add-ons. Sign the zip as an *unlisted* add-on on [addons.mozilla.org](https://addons.mozilla.org/developers/), which is free and automated, then install the signed `.xpi`. Alternatively, use Firefox Developer Edition, Nightly or ESR with `xpinstall.signatures.required` set to `false` in `about:config`.

With the Firefox extension connected, Firefox's single system-media row is replaced by per-tab rows, as in Chromium browsers.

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
tests/sites/                      tests of the extension in real browsers (Node, headless)
extension/                        companion extension (Manifest V3)
  manifest.json                   Chromium browsers
  manifest.firefox.json           Firefox (renamed to manifest.json when packaged)
  background.js                   bridge connection, per-tab aggregation, command routing
  content.js                      media discovery, reporting and commands (isolated world)
  page-hook.js                    page-world hook: hidden media, site player adapters (YouTube)
.github/workflows/ci.yml          CI/CD pipeline
.github/workflows/site-tests.yml  twice-monthly, optional run on real websites
```

## CI / CD

`.github/workflows/ci.yml` runs on every push to `main`, on pull requests and manually:

| Job | Runner | What it does |
|---|---|---|
| **Browser extension** | ubuntu-latest | Validates both manifests (files exist, page hook present, versions match), syntax-checks every script, packages `FloatingMediaController-Extension-<ver>.zip` and `…-Extension-Firefox-<ver>.zip` |
| **Extension in a browser** | ubuntu-latest | Plays media on test pages in headless Chrome and checks the widget's controls: see [Site test](testing.md#site-test) |
| **Sleeping tabs** | ubuntu-latest | Puts tabs to sleep in Chrome and Firefox and wakes them through the widget's commands: see [Sleeping tab test](testing.md#sleeping-tab-test) |
| **Windows app** | windows-latest | Restores, builds Release, runs the xUnit tests, publishes single-file `win-x64`, `win-arm64` (framework-dependent) and `win-x64-standalone` (self-contained), zips them |
| **GitHub Release** | ubuntu-latest | On a `v*` tag only: attaches all zips to a GitHub Release with generated notes |

Download builds from the run's **Artifacts** section. To cut a release:

```bash
git tag v1.3.0
git push origin v1.3.0
```

The tag (without the `v`) becomes the assembly version. Dependabot keeps actions and NuGet packages up to date.
