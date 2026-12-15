// Checks the extension in a real headless browser, on pages of its own and on real websites.
//
//   node tests/sites/site-test.mjs                       the local pages: no internet, so a failure is ours (normal CI)
//   node tests/sites/site-test.mjs sites                 the main real websites
//   node tests/sites/site-test.mjs all                   everything in sites.json
//   node tests/sites/site-test.mjs youtube jamendo       only these
//   BROWSER=edge node tests/sites/site-test.mjs          in Edge (BROWSER_PATH=… for any other Chromium browser)
//
// It plays the widget's part: it listens on a local port, gets the extension's reports and sends it commands. After
// each command it looks at the page's own <video>/<audio>, not at what the extension says, to see if it worked.
//
// Outcomes per site:
//   PASS      everything checked works
//   BROKEN    media played, but the same control failed in every try           -> exit code 1
//   NO START  the test could not get media playing (bot check, region, login, changed page). Says nothing about the
//             extension, so it is only reported. A local page counts as BROKEN instead.
//
// A local page gets one try, so any failure shows, and plenty of time, so a slow machine is not a failure. A real website
// gets up to three tries: those have ads, slow moments and half-loaded players.
// A skip that moved on to an item the site then refuses to play here is noted as "not checked", not as a failure.
//
// It never signs in, accepts cookies or works around bot checks.
import { spawn } from "node:child_process";
import crypto from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const EXTENSION = path.join(HERE, "..", "..", "extension");
const OUT = process.env.SITE_TEST_OUT || path.join(os.tmpdir(), "fmc-site-test");
const WORK = fs.mkdtempSync(path.join(os.tmpdir(), "fmc-browser-")); // a new one each time: an earlier browser may still hold its files
fs.mkdirSync(OUT, { recursive: true });
const BROWSER = process.env.BROWSER || "chrome";
const PATHS = {
  chrome: { win32: "C:/Program Files/Google/Chrome/Application/chrome.exe", linux: "/usr/bin/google-chrome", darwin: "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" },
  edge: { win32: "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe", linux: "/usr/bin/microsoft-edge", darwin: "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge" },
};
const EXE = process.env.BROWSER_PATH || PATHS[BROWSER]?.[process.platform];
const LEVEL = 0.3;

const ALL = JSON.parse(fs.readFileSync(path.join(HERE, "sites.json"), "utf8"));
const isLocal = (n) => ALL[n].url.startsWith("local:");
const GROUPS = {
  local: Object.keys(ALL).filter(isLocal),
  sites: Object.keys(ALL).filter((n) => !isLocal(n) && !ALL[n].extra),
  all: Object.keys(ALL),
};
const args = process.argv.slice(2);
const names = [...new Set((args.length ? args : ["local"]).flatMap((n) => GROUPS[n] || [n]))];
const unknown = names.filter((n) => !ALL[n]);
if (unknown.length) fail(`Unknown site: ${unknown.join(", ")}. Known: ${[...Object.keys(GROUPS), ...Object.keys(ALL)].join(", ")}`);
if (!EXE || !fs.existsSync(EXE)) fail(`Browser not found: ${EXE}. Set BROWSER_PATH.`);

function fail(message) {
  console.error(message);
  process.exit(2);
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** Polls until the (async) condition holds; false after the given time. */
async function within(ms, condition) {
  const end = Date.now() + ms;
  do {
    if (await condition()) return true;
    await sleep(300);
  } while (Date.now() < end);
  return false;
}

const listen = (server) => new Promise((r) => server.listen(0, "127.0.0.1", () => r(server.address().port)));

// ---------------------------------------------------------------- local pages: one for each way real players work

/** Two minutes of a quiet 440 Hz tone: a track must not end by itself during a check, or a dead Next looks alive. */
function tone() {
  const rate = 8000, samples = rate * 120, wav = Buffer.alloc(44 + samples * 2);
  wav.write("RIFF", 0); wav.writeUInt32LE(36 + samples * 2, 4); wav.write("WAVEfmt ", 8); wav.writeUInt32LE(16, 16);
  wav.writeUInt16LE(1, 20); wav.writeUInt16LE(1, 22); wav.writeUInt32LE(rate, 24); wav.writeUInt32LE(rate * 2, 28);
  wav.writeUInt16LE(2, 32); wav.writeUInt16LE(16, 34); wav.write("data", 36); wav.writeUInt32LE(samples * 2, 40);
  for (let i = 0; i < samples; i++) wav.writeInt16LE(Math.round(Math.sin((i * 440 * 2 * Math.PI) / rate) * 2000), 44 + i * 2);
  return wav;
}

const LOCAL_PAGES = {
  // A playlist whose previous / next exist only as media-key handlers, with nothing labelled in English.
  "/media-keys": `<audio id=a></audio><script>
    const a = document.getElementById('a'), ms = navigator.mediaSession; let i = 0;
    const go = (n) => { i = (n + 3) % 3; a.src = '/tone.wav?track=' + i; a.play(); ms.metadata = new MediaMetadata({ title: 'Track ' + (i + 1) }); };
    ms.setActionHandler('nexttrack', () => go(i + 1)); ms.setActionHandler('previoustrack', () => go(i - 1)); go(0);
  </script>`,
  // Labelled buttons only, drawn after the music starts, and a player that puts its own volume back on every track.
  "/buttons": `<audio id=a></audio><div id=bar></div><script>
    const a = document.getElementById('a'), bar = document.getElementById('bar'); let i = 0;
    const go = (n) => { i = (n + 3) % 3; a.src = '/tone.wav?track=' + i; a.play(); };
    a.addEventListener('loadedmetadata', () => { a.volume = 1; }); go(0);
    setTimeout(() => {
      bar.innerHTML = '<button aria-label="Previous track">&lt;</button><button aria-label="Next track">&gt;</button>';
      bar.firstChild.onclick = () => go(i - 1); bar.lastChild.onclick = () => go(i + 1);
    }, 2000);
  </script>`,
  // Sound that is never part of the page, as on many music sites. Nothing to skip to: the buttons must stay grey.
  "/detached": `<script>const a = new Audio('/tone.wav'); a.play();</script>`,
  // A player inside a closed shadow root.
  "/shadow": `<div id=host></div><script>
    const root = document.getElementById('host').attachShadow({ mode: 'closed' });
    root.innerHTML = '<audio src="/tone.wav"></audio>'; root.firstChild.play();
  </script>`,
  // An ordinary player. The test keeps the page busy for five seconds just as it sends Play (see "busy" below).
  "/busy": `<audio src="/tone.wav" autoplay></audio>`,
  // A player embedded from another site ("localhost" and "127.0.0.1" are different sites to the browser).
  "/embed": `<script>document.write('<iframe allow="autoplay" src="http://localhost:' + location.port + '/detached"></iframe>')</script>`,
};

const wav = tone();
const pages = http.createServer((req, res) => {
  const audio = req.url.startsWith("/tone.wav"), body = audio ? wav : LOCAL_PAGES[req.url];
  if (!body) return res.writeHead(404).end();
  const range = audio && /bytes=(\d+)-(\d*)/.exec(req.headers.range || ""); // without ranges the page can't seek
  if (range) {
    const from = Number(range[1]), to = range[2] ? Number(range[2]) : wav.length - 1;
    res.writeHead(206, { "Content-Type": "audio/wav", "Accept-Ranges": "bytes", "Content-Range": `bytes ${from}-${to}/${wav.length}` });
    res.end(wav.subarray(from, to + 1));
    return;
  }
  res.writeHead(200, { "Content-Type": audio ? "audio/wav" : "text/html; charset=utf-8" });
  res.end(audio ? wav : `<!doctype html><title>${req.url.slice(1)}</title>${body}`);
});

// ---------------------------------------------------------------- the widget's part

const tabs = new Map(); // what the extension reports, by tab id
let socket = null, hello = null;
const bridge = http.createServer();
bridge.on("upgrade", (req, s) => {
  const accept = crypto.createHash("sha1").update(req.headers["sec-websocket-key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").digest("base64");
  s.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\n\r\n`);
  socket = s;
  let buf = Buffer.alloc(0);
  s.on("error", () => {});
  s.on("data", (data) => {
    buf = Buffer.concat([buf, data]);
    while (buf.length >= 2) {
      let length = buf[1] & 127, at = 2;
      if (length === 126) {
        if (buf.length < 4) return;
        length = buf.readUInt16BE(2); at = 4;
      } else if (length === 127) {
        if (buf.length < 10) return;
        length = Number(buf.readBigUInt64BE(2)); at = 10;
      }
      if (buf.length < at + 4 + length) return;
      const mask = buf.subarray(at, at + 4), text = Buffer.from(buf.subarray(at + 4, at + 4 + length));
      for (let i = 0; i < length; i++) text[i] ^= mask[i % 4];
      const opcode = buf[0] & 15;
      buf = buf.subarray(at + 4 + length);
      if (opcode !== 1) continue;
      const msg = JSON.parse(text.toString());
      if (msg.type === "hello") hello = msg;
      else if (msg.type === "tab") tabs.set(msg.tab.tabId, msg.tab);
      else if (msg.type === "tabRemoved") tabs.delete(msg.tabId);
    }
  });
});

function send(command) {
  const data = Buffer.from(JSON.stringify(command)); // always under 126 bytes
  socket.write(Buffer.concat([Buffer.from([0x81, data.length]), data]));
}

// ---------------------------------------------------------------- browser, driven over the DevTools pipe

const listeners = new Set();
let browser, nextId = 0;
const pending = new Map();

function call(method, params = {}, sessionId) {
  return new Promise((resolve) => {
    const id = ++nextId;
    const timer = setTimeout(() => { pending.delete(id); resolve({ error: { message: "timeout: " + method } }); }, 60000);
    pending.set(id, (m) => { clearTimeout(timer); resolve(m); });
    browser.stdio[3].write(JSON.stringify({ id, method, params, sessionId }) + "\0");
  });
}

async function launch(bridgePort) {
  const ext = path.join(WORK, "extension");
  fs.cpSync(EXTENSION, ext, { recursive: true });
  fs.rmSync(path.join(ext, "manifest.firefox.json"));
  // A port of its own, so a widget running on this machine isn't disturbed.
  const worker = path.join(ext, "background.js"), code = fs.readFileSync(worker, "utf8");
  if (!code.includes("47321")) fail("background.js no longer contains the default port 47321: update this test.");
  fs.writeFileSync(worker, code.replaceAll("47321", String(bridgePort)));

  browser = spawn(EXE, ["--headless=new", `--user-data-dir=${path.join(WORK, "profile")}`, "--remote-debugging-pipe",
    "--enable-unsafe-extension-debugging", "--autoplay-policy=no-user-gesture-required", "--mute-audio", "--no-first-run",
    "--no-default-browser-check", "--window-size=1280,900", "--lang=en-US", "about:blank"],
  { stdio: ["ignore", "ignore", "ignore", "pipe", "pipe"] });
  browser.stdio[3].on("error", () => {});
  let buf = "";
  browser.stdio[4].setEncoding("utf8").on("data", (d) => {
    buf += d;
    for (let i; (i = buf.indexOf("\0")) >= 0; buf = buf.slice(i + 1)) {
      const msg = JSON.parse(buf.slice(0, i));
      if (msg.id) { pending.get(msg.id)?.(msg); pending.delete(msg.id); } else listeners.forEach((l) => l(msg));
    }
  });
  const loaded = await call("Extensions.loadUnpacked", { path: ext });
  if (loaded.error) throw new Error("extension not loaded: " + loaded.error.message);
  if (!(await within(60000, () => hello))) throw new Error("the extension never connected");
}

// Runs in every frame: remembers each media element that plays, attached to the page or not.
const HOOK = `(() => { if (window.__els) return; const L = window.__els = [];
  const add = (e) => { const i = L.indexOf(e); if (i >= 0) L.splice(i, 1); L.push(e); };
  const play = HTMLMediaElement.prototype.play;
  HTMLMediaElement.prototype.play = function () { add(this); return play.apply(this, arguments); };
  document.addEventListener('playing', (e) => e.target instanceof HTMLMediaElement && add(e.target), true); })()`;

const READ = `(window.__els || []).map((e) => ({ paused: e.paused, time: e.currentTime, volume: e.volume, muted: e.muted, loop: e.loop,
  duration: Number.isFinite(e.duration) ? e.duration : -1, src: String(e.currentSrc || 'stream') }))`;

const PLAY_BUTTONS = ["button[data-play-button]", ".vjs-big-play-button", ".plyr__control--overlaid", ".jw-icon-display",
  "button[aria-label^='Play' i]", "[role=button][aria-label^='Play' i]", "button[title^='Play' i]", "[data-testid*='play' i]", "button[class*='play' i]"];

// Finds a visible play button, also inside shadow roots; returns where to click.
const findPlay = (selectors) => `(() => {
  const shown = (e) => { const r = e.getBoundingClientRect(), s = getComputedStyle(e); return r.width > 6 && r.height > 6 && s.visibility !== 'hidden' && s.display !== 'none'; };
  const look = (root, sel) => { for (const e of root.querySelectorAll(sel)) if (shown(e)) return e;
    for (const h of root.querySelectorAll('*')) if (h.shadowRoot) { const f = look(h.shadowRoot, sel); if (f) return f; } return null; };
  for (const sel of ${JSON.stringify(selectors)}) { const e = look(document, sel); if (!e) continue;
    window.__play = e; e.scrollIntoView({ block: 'center' }); const r = e.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; }
  return null; })()`;

const FIND_VIDEO = `(() => { const r = [...document.querySelectorAll('video')].map((v) => v.getBoundingClientRect()).filter((r) => r.width > 150)
  .sort((a, b) => b.width * b.height - a.width * a.height)[0]; return r ? { x: r.left + r.width / 2, y: Math.min(r.top + r.height / 2, innerHeight - 5) } : null; })()`;

// ---------------------------------------------------------------- one site

async function testSite(name, port) {
  const site = ALL[name], checks = {}, notes = [];
  /** Waits for something that should happen soon. On local pages only its never happening is a failure, not slowness. */
  const soon = (ms, condition) => within(isLocal(name) ? 30000 : ms, condition);
  const before = new Set(tabs.keys());
  const frames = new Map(); // child session -> parent session (cross-origin iframes)
  let gain = false; // has a Web Audio volume control been made in this tab?
  const { result: target } = await call("Target.createTarget", { url: "about:blank" });
  const { result: attached } = await call("Target.attachToTarget", { targetId: target.targetId, flatten: true });
  const page = attached.sessionId;
  const sessions = () => { const all = [page]; for (const s of all) for (const [child, parent] of frames) if (parent === s) all.push(child); return all; };
  const evaluate = async (session, expression, userGesture = false) =>
    (await call("Runtime.evaluate", { expression, returnByValue: true, userGesture }, session)).result?.result?.value;
  // Sent in one go, without waiting in between: a new frame is paused, and answers some of these only once it runs.
  const prepare = (session, then = []) => Promise.all([
    ["Page.enable"],
    ["WebAudio.enable"],
    ["Page.addScriptToEvaluateOnNewDocument", { source: HOOK }],
    ["Target.setAutoAttach", { autoAttach: true, waitForDebuggerOnStart: true, flatten: true }],
    ["Runtime.evaluate", { expression: HOOK }],
    ...then,
  ].map(([method, params]) => call(method, params, session)));
  const onEvent = (m) => {
    if (m.method === "Target.attachedToTarget" && sessions().includes(m.sessionId)) {
      const child = m.params.sessionId;
      frames.set(child, m.sessionId);
      prepare(child, [["Runtime.runIfWaitingForDebugger"]]);
    } else if (m.method === "WebAudio.audioNodeCreated" && m.params.node.nodeType === "Gain" && sessions().includes(m.sessionId)) gain = true;
    else if (m.method === "Target.detachedFromTarget") frames.delete(m.params.sessionId);
  };
  listeners.add(onEvent);

  /** The media element a listener would call "the player". */
  const player = async () => {
    const all = (await Promise.all(sessions().map((s) => evaluate(s, READ)))).flat().filter(Boolean);
    const decoration = (m) => m.muted && m.loop;
    return all.findLast((m) => !m.paused && !decoration(m)) || all.findLast((m) => !m.paused) || all.findLast((m) => !decoration(m)) || all.at(-1) || null;
  };
  const advancing = async () => {
    const a = await player();
    if (!a || a.paused) return false;
    await sleep(1800);
    const b = await player();
    return !!b && !b.paused && b.time > a.time + 0.5;
  };
  // What the page says instead of playing, e.g. YouTube to a data centre: "Sign in to confirm you're not a bot".
  const refusal = async () => {
    const text = (await evaluate(page, `[...document.querySelectorAll(".ytp-error, yt-playability-error-supported-renderers, yt-player-error-message-renderer")]
      .filter((e) => e.offsetParent).map((e) => e.innerText).concat((document.body?.innerText || "").slice(0, 400)).join(" ").replace(/\\s+/g, " ")`)) || "";
    return /confirm you.re not a bot|video unavailable|content isn.t available|not available in your (region|country)/i.exec(text)?.[0] || "";
  };
  const click = async (session, at) => {
    for (const type of ["mouseMoved", "mousePressed", "mouseReleased"]) await call("Input.dispatchMouseEvent", { type, ...at, button: "left", clickCount: 1 }, session);
  };

  try {
    await prepare(page);
    await call("Page.navigate", { url: site.url.replace(/^local:/, `http://127.0.0.1:${port}`) }, page);
    await sleep((site.wait || (isLocal(name) ? 1 : 7)) * 1000);

    // Get it playing: a real click on the play button, the same button from script, then the video itself.
    // First give it time to start by itself: clicking a player that is just starting would pause it.
    let playing = await soon(5000, advancing);
    for (const attempt of ["click", "script", "video", "script"]) {
      if (playing) break;
      for (const session of sessions().reverse()) {
        const at = await evaluate(session, attempt === "video" ? FIND_VIDEO : findPlay([...(site.click || []), ...PLAY_BUTTONS]));
        if (!at) continue;
        if (attempt === "script") await evaluate(session, "window.__play.click()", true);
        else await click(session, at);
        playing = await within(9000, advancing);
        break;
      }
    }
    if (!playing) {
      const text = await evaluate(page, "document.title + ' | ' + (document.body ? document.body.innerText : '').replace(/\\s+/g, ' ').slice(0, 120)");
      return { status: "NO START", checks, detail: text || "" };
    }

    if (isLocal(name)) await evaluate(page, "window.__sameVisit = true");
    const rows = () => [...tabs.values()].filter((t) => !before.has(t.tabId));
    checks.listed = await soon(8000, () => rows().some((t) => !t.paused));
    if (!checks.listed) return { status: "BROKEN", checks, detail: "playing, but the extension doesn't report it" };
    const tabId = rows().find((t) => !t.paused).tabId;
    const row = () => tabs.get(tabId) || {};

    send({ action: "pause", tabId });
    const isPaused = async () => !!(await player())?.paused && row().paused === true;
    await soon(6000, isPaused);
    await sleep(2000); // some pages start again by themselves
    checks.pause = await isPaused();
    const halted = await player();
    if (!checks.pause) notes.push(`pause: media ${halted ? (halted.paused ? "paused" : "still playing") : "gone"}, extension says ${row().paused ? "paused" : "playing"}`);
    if (site.busy) {
      // Too busy to answer is not asleep: the extension must wait, not reload the page.
      call("Runtime.evaluate", { expression: "{ const end = Date.now() + 5000; while (Date.now() < end); }" }, page);
      await sleep(200);
    }
    send({ action: "play", tabId });
    checks.play = await soon(12000, async () => (await advancing()) && row().paused === false);

    const atLevel = async () => {
      const m = await player();
      if (!m || Math.abs((row().volume ?? -1) - LEVEL) > 0.03) return false;
      if (Math.abs(m.volume - LEVEL) < 0.03) return true;
      // Against a page that keeps resetting its volume, the extension leaves the player at 1 and turns the sound down
      // with Web Audio. It then reports that level; without it, it would report the player's 1.
      if (gain && m.volume === 1) return true;
      return /youtube/.test(name) && m.volume > 0.03 && m.volume < LEVEL; // YouTube lowers it further to even out loudness
    };
    send({ action: "setVolume", tabId, volume: LEVEL });
    checks.volume = await soon(4000, atLevel);
    await sleep(8000);
    checks["volume stays"] = await soon(0, atLevel);

    send({ action: "setMute", tabId, muted: true });
    checks.mute = await soon(5000, async () => { const m = await player(); return m && (m.muted || m.volume === 0) && row().muted; });
    send({ action: "setMute", tabId, muted: false });
    checks.unmute = await soon(5000, async () => { const m = await player(); return m && !m.muted && m.volume > 0 && !row().muted; });

    if (isLocal(name)) await soon(0, () => row().duration > 20);
    const length = row().duration;
    if (isLocal(name) || (site.seek !== false && length > 20 && (await player())?.duration > 20)) {
      const to = Math.round(length * 0.4);
      send({ action: "seek", tabId, position: to });
      checks.seek = (await soon(8000, async () => { const m = await player(); return m && m.time > to - 4 && m.time < to + 15; })) && (await soon(12000, advancing));
    }

    for (const which of ["next", "previous"]) {
      const can = which === "next" ? "canNext" : "canPrevious";
      if (site[which] === false) checks[`${which} greyed out`] = row()[can] === false;
      if (!site[which]) continue;
      if (!(await soon(6000, () => row()[can]))) {
        checks[which] = false; // used to be offered here, and is greyed out now
        notes.push(`${which}: greyed out`);
        continue;
      }
      const from = await player(), title = row().title, address = await evaluate(page, "location.href");
      send({ action: which, tabId });
      checks[which] = await soon(15000, async () => {
        const m = await player();
        return m && !m.paused && (m.src !== from.src || row().title !== title || m.time < from.time - 2);
      });
      if (!checks[which]) {
        const now = await evaluate(page, "location.href"), refused = await refusal(), m = await player();
        if (now !== address && refused) {
          // The skip worked: the page moved on. The site then wouldn't play that item on this machine.
          delete checks[which];
          notes.push(`${which} not checked: it moved on, but the site answered "${refused}"`);
          continue;
        }
        notes.push(`${which}: page ${now === address ? "did not change" : "moved to " + now}, ${m ? `media paused=${m.paused} at ${Math.round(m.time)} s` : "no media"}${refused ? `, "${refused}"` : ""}`);
      }
      if (isLocal(name)) {
        // Tracks are 0, 1, 2: Next goes to 1, Previous back to 0. Anything else means the command ran twice.
        await sleep(3000);
        checks[`${which} once`] = (await player()).src.endsWith("track=" + (which === "next" ? 1 : 0));
      }
      if (which === "next") {
        await sleep(5000); // long enough for a page to bring its own volume back
        checks["volume after next"] = await soon(0, atLevel);
      }
    }
    checks["one row"] = await soon(0, () => rows().length === 1);
    if (isLocal(name)) checks["page not reloaded"] = (await evaluate(page, "window.__sameVisit")) === true;
    await call("Target.closeTarget", { targetId: target.targetId });
    checks["removed on close"] = await soon(8000, () => !tabs.has(tabId));

    const bad = Object.keys(checks).filter((k) => !checks[k]);
    return { status: bad.length ? "BROKEN" : "PASS", checks, detail: [bad.length ? "failed: " + bad.join(", ") : "", ...notes].filter(Boolean).join("; ") };
  } finally {
    listeners.delete(onEvent);
    await call("Target.closeTarget", { targetId: target.targetId });
    await sleep(1000);
  }
}

/** Only a control that fails in every try is broken. A site that fails at something else each time is just unsteady. */
async function testWithRetries(name, port) {
  const tries = [], most = isLocal(name) ? 1 : 3;
  let failing = null; // checks no try has seen working yet, among those that failed
  while (tries.length < most) {
    const r = await testSite(name, port);
    tries.push({ status: r.status, detail: r.detail });
    if (r.status === "PASS") return { ...r, detail: [tries.length > 1 ? `passed on try ${tries.length} (first: ${tries[0].detail})` : "", r.detail].filter(Boolean).join("; "), tries };
    if (r.status === "NO START") {
      if (tries.length === 2 && !failing) break; // blocked here: a third try won't help
      continue;
    }
    const bad = Object.keys(r.checks).filter((k) => !r.checks[k]);
    // A check this try never reached hasn't been seen to work, so it stays on the list.
    failing = failing ? failing.filter((k) => r.checks[k] !== true) : bad;
    if (!failing.length) return { ...r, status: "PASS", detail: `unsteady, but every control worked in some try: ${tries.map((t) => t.detail).join(" / ")}`, tries };
  }
  const played = tries.filter((t) => t.status === "BROKEN");
  if (isLocal(name)) return { status: "BROKEN", detail: tries.at(-1).detail || "did not start", tries };
  if (!played.length) return { status: "NO START", detail: tries.at(-1).detail, tries };
  if (played.length === 1) return { status: "NO START", detail: `played only once (${played[0].detail})`, tries };
  return { status: "BROKEN", detail: `failed in all ${played.length} tries that played: ${failing.join(", ")}; last try ${played.at(-1).detail}`, tries };
}

// ---------------------------------------------------------------- run

const results = [];
let exit = 0;
try {
  const port = await listen(pages);
  await launch(await listen(bridge));
  const { result: version } = await call("Browser.getVersion");
  console.log(`${version.product}, extension ${hello.version}, ${names.length} sites\n`);
  for (const name of names) {
    const r = await testWithRetries(name, port);
    results.push({ name, ...r });
    console.log(`${r.status.padEnd(9)} ${name.padEnd(18)} ${r.detail}`);
  }
  const count = (s) => results.filter((r) => r.status === s).length;
  const summary = `${count("PASS")} pass, ${count("BROKEN")} broken, ${count("NO START")} did not start`;
  console.log("\n" + summary);
  const cell = (s) => s.replace(/[|<>@#`\r\n]/g, " ").replace(/\s+/g, " ").slice(0, 160);
  const icon = { PASS: "✅", BROKEN: "❌", "NO START": "➖" };
  const order = ["BROKEN", "NO START", "PASS"];
  const report = `**${summary}** (${version.product}, extension ${hello.version})\n\n| Site | Result | Detail |\n|---|---|---|\n` +
    results.toSorted((a, b) => order.indexOf(a.status) - order.indexOf(b.status)).map((r) =>
      `| ${r.name} | ${icon[r.status]} ${r.status.toLowerCase()} | ${cell(r.detail || ALL[r.name].note || "")} |`).join("\n") +
    "\n\n*Did not start*: the test couldn't get media playing (bot check, region, login or a changed page). That says nothing about the extension.\n";
  fs.writeFileSync(path.join(OUT, "report.md"), report);
  fs.writeFileSync(path.join(OUT, "results.json"), JSON.stringify(results, null, 2));
  if (process.env.GITHUB_STEP_SUMMARY) fs.appendFileSync(process.env.GITHUB_STEP_SUMMARY, report);
  exit = count("BROKEN") ? 1 : 0;
} catch (e) {
  console.error(e);
  exit = 2;
} finally {
  if (browser && browser.exitCode === null) {
    const closed = new Promise((r) => browser.once("exit", r));
    call("Browser.close");
    await Promise.race([closed, sleep(10000)]);
    browser.kill();
  }
  try { fs.rmSync(WORK, { recursive: true, force: true }); } catch { /* still in use: left to the system's temp cleanup */ }
}
process.exit(exit);
