# User guide

[← Back to the README](../README.md)

## The widget

- **Drag** from any empty area. It comes back in the same place next time. If that monitor is gone, the widget moves to the top-right of the primary screen.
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

![The settings panel](images/settings.png)

## Settings

⚙ opens the settings panel next to the widget. Every change applies live and is saved to `settings.json` straight away.

| Setting | What it does |
|---|---|
| **Colour theme** | Midnight (default), Ocean, Forest, Sunset, Rose, Violet, Light. Applies to the widget, its menus, sliders, scrollbar and this panel. The Light theme also switches the window frame to light. |
| **Opacity** | 30–100 % for the whole widget. |
| **Show artwork** | On: album art / video thumbnail (Media Session artwork, the video poster, YouTube thumbnails, Windows media-session thumbnails). Off: the row shows **who is playing** instead: the website's own icon for a browser tab (Spotify in Chrome shows Spotify, not Chrome), the app's own icon otherwise. With artwork on, a small badge keeps the source's icon visible. |
| **Acrylic glass** | A blurred glass background, on Windows 11 22H2 or later. [How it's done](how-it-works.md#acrylic-glass). |
| **Show other apps while they play sound** | Volume/mute rows for apps without media controls: WSL, virtual machines, call apps, games. |
| **Always on top**, **Start with Windows** | *Start with Windows* is the same entry Settings › Apps › Startup shows. Switching it off there is respected, and the entry follows the exe when a newer copy runs. |
| **Close button hides to the notification area** | On by default. ✕ (also Alt+F4, or closing it from the taskbar) hides the widget to a notification-area icon: the shortcut, a click on the icon or *Show widget* in its menu brings it back, and *Exit* in either menu quits. Off: ✕ exits, and the shortcut can't bring the widget back. Versions up to 1.4.3 had it off; it is switched on once when you update. |
| **Global shortcut** | *Change*, then press the combination; *Clear* turns it off. |

## Global shortcut

Works from any app, by the widget's state:

| Widget is… | Shortcut |
|---|---|
| on screen, expanded | minimizes it to the taskbar |
| minimized, or hidden to the notification area | brings it back and focuses it |
| on screen, collapsed to its pill | doesn't toggle anything: the widget **glows** in the theme's accent for a moment and comes to the front without taking focus, so you can find it |

A combination must include Ctrl, Alt or Win (F13–F24 may stand alone). Combinations Windows reserves (Alt+Tab, Ctrl+Esc, Ctrl+Alt+Del, Win+L) are refused. If another app already owns the combination, the panel says so in red and keeps the previous shortcut. The widget can only answer while it is running: ✕ only hides it, so the shortcut still works, but after **Exit** nothing listens.

## What each kind of app offers

| Source | Shown as | Controls |
|---|---|---|
| Apps with Windows media controls (Spotify, Media Player, Musbox, iTunes, foobar2000…) | their media session: title, artist, artwork | everything they offer |
| Local players without them (VLC, MPC-HC, Windows Media Player legacy, PotPlayer, AIMP, Winamp…) | *Playing audio • local player*, with the app's icon | play/pause, previous/next, volume, mute |
| **WSL** (Linux apps through WSLg) | *WSL (Linux apps) • Sound from the guest* | volume and mute of everything the guest plays |
| **Virtual machines** (Hyper-V, VirtualBox, VMware, QEMU, Parallels, Remote Desktop) | the hypervisor's name | volume and mute |
| **Calls**: Teams, Zoom, Discord, Slack, Webex, Skype, WhatsApp, Signal, Telegram | *Call audio • volume only*, with a phone icon | volume and mute only |
| **Calls in a browser**: Google Meet, Teams/Zoom/Webex on the web, any WebRTC call | the tab, *… • call audio* | volume and mute only |
| Any other app making sound (games…) | *Playing audio • no media controls* | volume and mute |

Apps without media controls appear after a few seconds of sound you could really hear, so notification sounds and apps that only keep their sound output open never show. They leave 6 to 15 seconds after they go quiet; a call or a virtual machine may be silent for a minute.

A call in a browser is listed once it has been heard for about six seconds, until it ends or has been silent for a minute. While you have muted it here, it stays.

**Calls are never interrupted.** They have no play button. **Pause all** and **Mute all** skip them, and the widget never touches the microphone or other capture devices. The volume slider on a call row only changes that app's own playback level, as the Windows volume mixer does.

## If something doesn't work

- **The dot in the header is not green:** the browser extension isn't connected. Check that it is installed and turned on; its toolbar icon shows **ON** while it is connected.
- **A tab is missing:** reload it once, then press Refresh ⟳. Tabs that were open before the extension was installed or updated may need this. In Edge, check that the site is not on the **restricted sites** list under `edge://settings`, which blocks extensions on that site.
- **A button is greyed out:** the site or app offers nothing to control there, for example *Previous* on a single video.
- **The shortcut does nothing:** the widget has to be running. ✕ only hides it, but after **Exit** nothing listens. If another app already uses the combination, Settings says so.
- **Still stuck?** [Open an issue](https://github.com/sarthak-panda/FloatingMediaController/issues) with the website or app, and what you expected. The log is in `%LOCALAPPDATA%\FloatingMediaController\app.log`; look through it before posting, as it can name apps you use.
