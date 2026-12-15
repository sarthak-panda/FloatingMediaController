// Checks the extension against real websites, in a real headless browser.
//
//   node tests/sites/site-test.mjs                       all sites in sites.json, in Chrome
//   node tests/sites/site-test.mjs youtube jamendo       only these
//   BROWSER=edge node tests/sites/site-test.mjs          in Edge (BROWSER_PATH=… for any other Chromium browser)
//
// It plays the widget's part: it listens on a local port, gets the extension's reports and sends it commands. After
// each command it looks at the page's own <video>/<audio>, not at what the extension says, to see if it worked.
//
// Outcomes per site:
//   PASS      everything checked works
//   BROKEN    media played, but a control did not work, twice in a row         -> exit code 1
//   NO START  the test could not get media playing (bot check, region, login, changed page). Says nothing about the
//             extension, so it is only reported. A site marked "required" counts as BROKEN instead.
//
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
const BROWSER = process.env.BROWSER || "chrome";
const PATHS = {
  chrome: { win32: "C:/Program Files/Google/Chrome/Application/chrome.exe", linux: "/usr/bin/google-chrome", darwin: "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" },
  edge: { win32: "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe", linux: "/usr/bin/microsoft-edge", darwin: "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge" },
};
const EXE = process.env.BROWSER_PATH || PATHS[BROWSER]?.[process.platform];
const LEVEL = 0.3;

const ALL = JSON.parse(fs.readFileSync(path.join(HERE, "sites.json"), "utf8"));
const names = process.argv.slice(2).length ? process.argv.slice(2) : Object.keys(ALL);
const unknown = names.filter((n) => !ALL[n]);
if (unknown.length) fail(`Unknown site: ${unknown.join(", ")}. Known: ${Object.keys(ALL).join(", ")}`);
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

// ---------------------------------------------------------------- local page: the canary that needs no internet

/** Two minutes of a quiet 440 Hz tone: a track must not end by itself during a check, or a dead Next looks alive. */
function tone() {
  const rate = 8000, samples = rate * 120, wav = Buffer.alloc(44 + samples * 2);
  wav.write("RIFF", 0); wav.writeUInt32LE(36 + samples * 2, 4); wav.write("WAVEfmt ", 8); wav.writeUInt32LE(16, 16);
  wav.writeUInt16LE(1, 20); wav.writeUInt16LE(1, 22); wav.writeUInt32LE(rate, 24); wav.writeUInt32LE(rate * 2, 28);
  wav.writeUInt16LE(2, 32); wav.writeUInt16LE(16, 34); wav.write("data", 36); wav.writeUInt32LE(samples * 2, 40);
  for (let i = 0; i < samples; i++) wav.writeInt16LE(Math.round(Math.sin((i * 440 * 2 * Math.PI) / rate) * 2000), 44 + i * 2);
  return wav;
}

// A playlist whose previous / next exist only as media-key handlers, with nothing labelled in English.
const LOCAL_PAGE = `<!doctype html><title>Media keys</title><audio id=a></audio><script>
  const a = document.getElementById('a'), ms = navigator.mediaSession; let i = 0;
  const go = (n) => { i = (n + 3) % 3; a.src = '/tone.wav?track=' + i; a.play(); ms.metadata = new MediaMetadata({ title: 'Track ' + (i + 1) }); };
  ms.setActionHandler('nexttrack', () => go(i + 1)); ms.setActionHandler('previoustrack', () => go(i - 1));
  a.onended = () => go(i + 1); go(0);
</script>`;

const wav = tone();
const pages = http.createServer((req, res) => {
  const audio = req.url.startsWith("/tone.wav");
  const range = audio && /bytes=(\d+)-(\d*)/.exec(req.headers.range || ""); // without ranges the page can't seek
  if (range) {
    const from = Number(range[1]), to = range[2] ? Number(range[2]) : wav.length - 1;
    res.writeHead(206, { "Content-Type": "audio/wav", "Accept-Ranges": "bytes", "Content-Range": `bytes ${from}-${to}/${wav.length}` });
    res.end(wav.subarray(from, to + 1));
    return;
  }
  res.writeHead(200, { "Content-Type": audio ? "audio/wav" : "text/html; charset=utf-8" });
  res.end(audio ? wav : LOCAL_PAGE);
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
    const timer = setTimeout(() => { pending.delete(id); resolve({ error: { message: "timeout: " + method } }); }, 20000);
    pending.set(id, (m) => { clearTimeout(timer); resolve(m); });
    browser.stdio[3].write(JSON.stringify({ id, method, params, sessionId }) + "\0");
  });
}

async function launch(bridgePort) {
  fs.rmSync(OUT, { recursive: true, force: true });
  const ext = path.join(OUT, "extension");
  fs.cpSync(EXTENSION, ext, { recursive: true });
  fs.rmSync(path.join(ext, "manifest.firefox.json"));
  // A port of its own, so a widget running on this machine isn't disturbed.
  const worker = path.join(ext, "background.js"), code = fs.readFileSync(worker, "utf8");
  if (!code.includes("47321")) fail("background.js no longer contains the default port 47321: update this test.");
  fs.writeFileSync(worker, code.replaceAll("47321", String(bridgePort)));

  browser = spawn(EXE, ["--headless=new", `--user-data-dir=${path.join(OUT, "profile")}`, "--remote-debugging-pipe",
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
  if (!(await within(20000, () => hello))) throw new Error("the extension never connected");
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
  const site = ALL[name], checks = {};
  const before = new Set(tabs.keys());
  const frames = new Map(); // child session -> parent session (cross-origin iframes)
  const { result: target } = await call("Target.createTarget", { url: "about:blank" });
  const { result: attached } = await call("Target.attachToTarget", { targetId: target.targetId, flatten: true });
  const page = attached.sessionId;
  const sessions = () => { const all = [page]; for (const s of all) for (const [child, parent] of frames) if (parent === s) all.push(child); return all; };
  const evaluate = async (session, expression, userGesture = false) =>
    (await call("Runtime.evaluate", { expression, returnByValue: true, userGesture }, session)).result?.result?.value;
  const prepare = async (session) => {
    await call("Page.enable", {}, session);
    await call("Page.addScriptToEvaluateOnNewDocument", { source: HOOK }, session);
    await call("Runtime.evaluate", { expression: HOOK }, session);
    await call("Target.setAutoAttach", { autoAttach: true, waitForDebuggerOnStart: true, flatten: true }, session);
  };
  const onEvent = async (m) => {
    if (m.method === "Target.attachedToTarget" && sessions().includes(m.sessionId)) {
      const child = m.params.sessionId;
      frames.set(child, m.sessionId);
      await prepare(child);
      call("Runtime.runIfWaitingForDebugger", {}, child);
    } else if (m.method === "Target.detachedFromTarget") frames.delete(m.params.sessionId);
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
    await sleep((site.wait || 7) * 1000);

    // Get it playing: a real click on the play button, the same button from script, then the video itself.
    let playing = await advancing();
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

    const rows = () => [...tabs.values()].filter((t) => !before.has(t.tabId));
    checks.listed = await within(8000, () => rows().some((t) => !t.paused));
    if (!checks.listed) return { status: "BROKEN", checks, detail: "playing, but the extension doesn't report it" };
    const tabId = rows().find((t) => !t.paused).tabId;
    const row = () => tabs.get(tabId) || {};

    send({ action: "pause", tabId });
    await within(6000, async () => (await player())?.paused && row().paused);
    await sleep(2000); // some pages start again by themselves
    checks.pause = !!(await player())?.paused && row().paused === true;
    send({ action: "play", tabId });
    checks.play = (await within(12000, advancing)) && row().paused === false;

    const atLevel = async () => {
      const m = await player();
      if (!m || Math.abs((row().volume ?? -1) - LEVEL) > 0.03) return false;
      if (Math.abs(m.volume - LEVEL) < 0.03) return true;
      return /youtube/.test(name) && m.volume > 0.03 && m.volume < LEVEL; // YouTube lowers it further to even out loudness
    };
    send({ action: "setVolume", tabId, volume: LEVEL });
    checks.volume = await within(4000, atLevel);
    await sleep(8000);
    checks["volume stays"] = await atLevel();

    send({ action: "setMute", tabId, muted: true });
    checks.mute = await within(5000, async () => { const m = await player(); return m && (m.muted || m.volume === 0) && row().muted; });
    send({ action: "setMute", tabId, muted: false });
    checks.unmute = await within(5000, async () => { const m = await player(); return m && !m.muted && m.volume > 0 && !row().muted; });

    const length = row().duration;
    if (site.seek !== false && length > 20 && (await player())?.duration > 20) {
      const to = Math.round(length * 0.4);
      send({ action: "seek", tabId, position: to });
      checks.seek = (await within(8000, async () => { const m = await player(); return m && m.time > to - 4 && m.time < to + 15; })) && (await within(12000, advancing));
    }

    const notes = [];
    for (const which of ["next", "previous"]) {
      if (!site[which]) continue;
      const can = which === "next" ? "canNext" : "canPrevious";
      if (!(await within(6000, () => row()[can]))) {
        checks[which] = false; // used to be offered here, and is greyed out now
        continue;
      }
      const from = await player(), title = row().title, address = await evaluate(page, "location.href");
      send({ action: which, tabId });
      checks[which] = await within(15000, async () => {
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
      if (which === "next") {
        await sleep(5000); // long enough for a page to bring its own volume back
        checks["volume after next"] = await atLevel();
      }
    }
    checks["one row"] = rows().length === 1;
    await call("Target.closeTarget", { targetId: target.targetId });
    checks["removed on close"] = await within(8000, () => !tabs.has(tabId));

    const bad = Object.keys(checks).filter((k) => !checks[k]);
    return { status: bad.length ? "BROKEN" : "PASS", checks, detail: [bad.length ? "failed: " + bad.join(", ") : "", ...notes].filter(Boolean).join("; ") };
  } finally {
    listeners.delete(onEvent);
    await call("Target.closeTarget", { targetId: target.targetId });
    await sleep(1000);
  }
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
    let r = await testSite(name, port);
    const first = r;
    if (r.status !== "PASS") r = await testSite(name, port); // once more: real sites have bad moments
    if (r.status === "NO START" && first.status === "BROKEN") r = { ...r, detail: `first try ${first.detail}; then did not start` };
    if (r.status === "NO START" && ALL[name].required) r.status = "BROKEN";
    results.push({ name, ...r, retried: first !== r, firstTry: first.status });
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
  browser?.kill();
}
process.exit(exit);
