# Testing

[← Back to the README](../README.md)

## What is tested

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

**Real sites** were tested in headless Chrome, Edge and Brave with the extension and a fake bridge, checking the page's own player after every command: see [Websites](compatibility.md#websites). Those results are a snapshot of December 2026; the [site test](#site-test) repeats the main ones twice a month.

**Sleeping tabs** have a [test of their own](#sleeping-tab-test), run in Chrome, Edge and Firefox. Real YouTube tabs were also woken after a freeze (Edge) and a discard (Edge and Firefox), with and without an advert first. X refused the test browser, so feeds are covered by test pages built like one.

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

## Sleeping tab test

`tests/sites/rows-test.mjs` checks that nothing is listed without a reason: message sounds, missed calls, calls that ended, silent streams and your own camera picture get no row; a call that can be heard does. It runs like the next one (`BROWSER=edge`, words from a test's name).

`tests/sites/sleep-test.mjs` puts tabs to sleep in a real browser, wakes them through the widget's commands, and compares each row with what the page itself says its media is doing:

```
node tests/sites/sleep-test.mjs                        # Chrome, about ten minutes
BROWSER=edge node tests/sites/sleep-test.mjs           # or firefox; BROWSER_PATH=… if it is installed elsewhere
node tests/sites/sleep-test.mjs feed "later discards"  # only tests with these words in their name
SEED=7 ROUNDS=100 node tests/sites/sleep-test.mjs stress
```

It covers frozen and discarded tabs, a frozen tab that is discarded later, late or wrong sleep signals, pausing while a tab wakes, feeds whose posts have changed, adverts, blocked autoplay, lost connections and an idle extension. *stress* does all of this in random order; the same seed repeats the same run. Every test gets a new browser profile and a single try. It runs for every pull request in Chrome and Firefox.

## Site test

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
