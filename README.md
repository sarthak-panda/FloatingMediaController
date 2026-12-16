# Floating Media Controller

**One small window for everything that's playing on your PC.** Pause, skip and set the volume of each browser tab and app on its own, without hunting for the right tab.

[![Download for Windows](https://img.shields.io/badge/Download-for_Windows-0078D4?style=for-the-badge)](https://github.com/sarthak-panda/FloatingMediaController/releases/latest)
[![Chrome extension](https://img.shields.io/badge/Chrome-Add_extension-34A853?style=for-the-badge&logo=googlechrome&logoColor=white)](https://chromewebstore.google.com/detail/floating-media-controller/ednfbmchhojhghkfbijfmfldjkbhbofb)
[![Firefox add-on](https://img.shields.io/badge/Firefox-Add_extension-FF7139?style=for-the-badge&logo=firefoxbrowser&logoColor=white)](https://addons.mozilla.org/en-US/firefox/addon/float-media-controller-bridge/)

![The widget listing a YouTube tab, Spotify, Media Player and a Zoom call, each with its own volume](docs/images/hero.png)

## What you can do

- 🎚️ **Set the volume per tab.** Turn one YouTube tab down and leave the other alone. Windows itself can't do that.
- ⏯️ **Play, pause, skip and seek** right from the widget, wherever the site or app allows it.
- ⏸️ **Pause all or mute all** with one click. Calls are left alone.
- 🎧 **Switch between speakers and headphones**, for everything or for a single app.
- 💤 **Wake sleeping tabs.** Press Play on a tab your browser put to sleep, and it carries on where it was.
- ⌨️ **Show or hide it from anywhere** with **Ctrl+Alt+M**, or a shortcut you choose.
- 💊 **Shrink it to a tiny pill** when you need the space.

It works with YouTube, Spotify, Twitch, Apple Music, VLC and many more. Games, calls and other apps without media controls get a volume slider while they make sound. [See what's been tested](docs/compatibility.md).

## Get started

1. **Download the widget** from the [latest release](https://github.com/sarthak-panda/FloatingMediaController/releases/latest). Pick the file ending in `win-x64-standalone.zip`; it needs nothing else installed.
2. **Unzip it and run** `FloatingMediaController.exe`. There's no installer, and it never needs admin rights. The app isn't code-signed, so Windows may show a warning the first time: choose *More info › Run anyway* if you're happy to continue.
3. **Add the browser extension** so each tab gets its own row:

   | Your browser | Get it from |
   |---|---|
   | Chrome, Edge, Brave, Opera, Vivaldi | [Chrome Web Store](https://chromewebstore.google.com/detail/floating-media-controller/ednfbmchhojhghkfbijfmfldjkbhbofb) (your browser may ask you to allow extensions from this store) |
   | Firefox 140 or later | [Firefox Add-ons](https://addons.mozilla.org/en-US/firefox/addon/float-media-controller-bridge/) |

4. **Play something.** It shows up in the widget. If a tab was already open, reload it once.

Needs Windows 11, or Windows 10 version 2004 or later. On an ARM PC, pick the `win-arm64` file and install the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

**On Linux?** Try the [Linux beta](https://github.com/sarthak-panda/FloatingMediaController-Linux); it works with the same browser extension.

## Make it yours

Seven colour themes, adjustable opacity, album art on or off, and a glass effect on Windows 11.

![Six of the colour themes](docs/images/themes.png)

## Questions

**Do I need the extension?**
No, but without it a browser shows up as one row with one volume for all its tabs.

**What does the extension do with my data?**
It tells the widget what's playing (title, site, artwork address, volume and position) over a connection that stays on your PC. There's no account and no server of ours. The widget itself may download artwork from the site that's playing.

**Where did it go when I pressed ✕?**
It's hidden next to the clock. Press **Ctrl+Alt+M** or click its icon to bring it back, or right-click and choose **Exit** to quit.

**Why is a button greyed out?**
The site or app offers nothing to control there, such as *Previous* on a single video.

**Something isn't working?**
Try [these fixes](docs/user-guide.md#if-something-doesnt-work), or [open an issue](https://github.com/sarthak-panda/FloatingMediaController/issues).

## Learn more

- [User guide](docs/user-guide.md): every button and setting
- [Compatibility and limitations](docs/compatibility.md): browsers, websites and apps
- For developers: [how it works](docs/how-it-works.md) · [building and contributing](docs/development.md) · [testing](docs/testing.md) · [maintenance](docs/maintenance.md)

[![CI / CD](https://github.com/sarthak-panda/FloatingMediaController/actions/workflows/ci.yml/badge.svg)](https://github.com/sarthak-panda/FloatingMediaController/actions/workflows/ci.yml)

<sub>The screenshots show the real app with made-up tracks.</sub>
