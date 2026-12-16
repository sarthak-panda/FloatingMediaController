// A real browser (Chrome, Edge, any other Chromium, or Firefox) with the extension, the widget's side of the bridge, and
// test pages that tell this process themselves what their media is doing. Used by sleep-test.mjs.
//
// The copy of the extension under test gets its own port, so a running widget is not disturbed, and a small hook that
// lets the test open, show, discard and list tabs the same way in every browser. Each run uses a new browser profile.
import { spawn } from "node:child_process";
import crypto from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const PATHS = {
  chrome: { win32: "C:/Program Files/Google/Chrome/Application/chrome.exe", linux: "/usr/bin/google-chrome", darwin: "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" },
  edge: { win32: "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe", linux: "/usr/bin/microsoft-edge", darwin: "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge" },
  firefox: { win32: "C:/Program Files/Mozilla Firefox/firefox.exe", linux: "/usr/bin/firefox", darwin: "/Applications/Firefox.app/Contents/MacOS/firefox" },
};

export const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** Polls until the (async) condition holds; false after the given time. */
export async function within(ms, condition) {
  const end = Date.now() + ms;
  do {
    if (await condition()) return true;
    await sleep(100);
  } while (Date.now() < end);
  return false;
}

const listen = (server) => new Promise((r) => server.listen(0, "127.0.0.1", () => r(server.address().port)));

// ---------------------------------------------------------------- pages

/** A quiet tone of the given length. Its length is also what tells one track from another. */
function tone(seconds, loudness) {
  const rate = 8000, samples = Math.round(rate * seconds), wav = Buffer.alloc(44 + samples);
  wav.write("RIFF", 0); wav.writeUInt32LE(36 + samples, 4); wav.write("WAVEfmt ", 8); wav.writeUInt32LE(16, 16);
  wav.writeUInt16LE(1, 20); wav.writeUInt16LE(1, 22); wav.writeUInt32LE(rate, 24); wav.writeUInt32LE(rate, 28);
  wav.writeUInt16LE(1, 32); wav.writeUInt16LE(8, 34); wav.write("data", 36); wav.writeUInt32LE(samples, 40);
  for (let i = 0; i < samples; i++) wav[44 + i] = 128 + Math.round(Math.sin((i * 440 * 2 * Math.PI) / rate) * loudness);
  return wav;
}
const tones = new Map();

// Every page tells the test what its media does, at once when it changes, and five times a second while it runs (a frozen page
// cannot).
const BEACON = `<script>(() => {
  const visit = Math.random().toString(36).slice(2), name = location.pathname.slice(1) + location.search;
  const extra = []; window.__add = (e) => (extra.push(e), e.addEventListener('playing', () => tell()), e.addEventListener('pause', () => tell()), e);
  const tell = () => { const all = [...document.querySelectorAll('audio,video'), ...extra];
    navigator.sendBeacon('/beacon', JSON.stringify({ name, visit, shown: document.visibilityState === 'visible',
      media: all.map((e) => ({ id: e.dataset.id || '', paused: e.paused, time: e.currentTime, volume: e.volume, muted: e.muted, ready: e.readyState })) })); };
  // A worker's clock: browsers slow down the timers of a page in the background, to once a minute in the end.
  const clock = new Worker(URL.createObjectURL(new Blob(['setInterval(() => postMessage(0), 200)'])));
  clock.onmessage = tell;
  for (const type of ['playing', 'pause']) { document.addEventListener(type, tell, true); }
})()</script>`;

// Does something a while after the sound really began, however long that took.
const AFTER = (el, ms, what) => `${el}.addEventListener('timeupdate', function begun() { if (!${el}.currentTime) return;
    ${el}.removeEventListener('timeupdate', begun); setTimeout(() => { ${what} }, ${ms}); });`;
const RING = (then) => `<script>const a = __add(new Audio('/tone.wav?s=3')); a.dataset.id = 'ring'; a.loop = true; a.play().catch(() => {}); ${then}</script>`;
const STREAM = (level, then) => `<audio data-id=call></audio><script>
    const ctx = new AudioContext(), tone = ctx.createOscillator(), gain = ctx.createGain(), out = ctx.createMediaStreamDestination(), stream = out.stream;
    gain.gain.value = ${level}; tone.connect(gain).connect(out); tone.start(); ctx.resume();
    const el = document.querySelector('audio'); el.srcObject = stream; el.play().catch(() => {}); ${then}
  </script>`;

// A real connection, as in a call: one end of it talks to the other inside the page.
const CALL = (level, then) => `<audio data-id=call></audio><script>(async () => {
    const ctx = new AudioContext(), tone = ctx.createOscillator(), gain = ctx.createGain(), mic = ctx.createMediaStreamDestination();
    gain.gain.value = ${level}; tone.connect(gain).connect(mic); tone.start(); ctx.resume();
    const a = new RTCPeerConnection(), b = new RTCPeerConnection(), el = document.querySelector('audio');
    a.onicecandidate = (e) => e.candidate && b.addIceCandidate(e.candidate); b.onicecandidate = (e) => e.candidate && a.addIceCandidate(e.candidate);
    b.ontrack = (e) => { el.srcObject = e.streams[0]; el.play().catch(() => {}); };
    a.addTrack(mic.stream.getAudioTracks()[0], mic.stream);
    await a.setLocalDescription(await a.createOffer()); await b.setRemoteDescription(a.localDescription);
    await b.setLocalDescription(await b.createAnswer()); await a.setRemoteDescription(b.localDescription); ${then}
  })()</script>`;

const PAGES = {
  // Starts by itself, as YouTube does.
  player: () => `<audio data-id=song src="/tone.wav?s=300" autoplay></audio>`,
  // Waits for a click, as most podcast and news pages do.
  still: () => `<audio data-id=song src="/tone.wav?s=300"></audio><script>if (!sessionStorage.seen) { sessionStorage.seen = 1; document.querySelector('audio').play(); }</script>`,
  // A social feed (X, Reddit…): other posts on every load, and whichever is on top starts by itself once the page is seen.
  feed: (visit) => `<div id=posts></div><script>
    const n = ${visit}, posts = document.getElementById('posts');
    for (let i = 0; i < 3; i++) { const id = 'post' + (n * 10 + i);
      posts.insertAdjacentHTML('beforeend', '<video data-id=' + id + ' width=300 height=200 poster="/poster/' + id + '.png" src="/tone.wav?s=' + (100 + n * 10 + i) + '"></video>'); }
    const go = () => document.visibilityState === 'visible' && posts.firstChild.play().catch(() => {});
    document.addEventListener('visibilitychange', go, { once: true }); go();
  </script>`,
  // A feed that shows the same posts again, but another one on top.
  shuffled: (visit) => `<div id=posts></div><script>
    const n = ${visit}, posts = document.getElementById('posts'), ids = n % 2 ? [1, 2, 3] : [3, 2, 1];
    for (const i of ids) posts.insertAdjacentHTML('beforeend', '<video data-id=post' + i + ' width=300 height=200 poster="/poster/' + i + '.png" src="/tone.wav?s=' + (200 + i) + '"></video>');
    if (n === 1) posts.firstChild.play();
  </script>`,
  // A video site that puts an advert, of another length, before the video.
  advert: (visit) => `<audio data-id=${visit > 1 ? "advert" : "song"} src="/tone.wav?s=${visit > 1 ? 5 : 300}" autoplay></audio><script>
    const a = document.querySelector('audio'); a.onended = () => { a.dataset.id = 'song'; a.src = '/tone.wav?s=300'; a.play(); };
  </script>`,
  // Sound that is never part of the page.
  detached: () => `<script>const a = __add(new Audio('/tone.wav?s=300')); a.dataset.id = 'song'; a.play().catch(() => {});</script>`,
  // A chat site's message sound: short, never part of the page, and soon over.
  ping: () => `<script>const ping = () => { const a = __add(new Audio('/tone.wav?s=1')); a.dataset.id = 'ping'; a.play().catch(() => {}); };
    ping(); setInterval(ping, 15000);</script>`,
  // The same where the sound output is slow to open (Bluetooth, a busy machine): "playing" long before it gets anywhere.
  // Played slowly, the position falls behind the clock in the same way, on every machine.
  slow: () => `<script>const a = __add(new Audio('/tone.wav?s=1')); a.dataset.id = 'ping'; a.playbackRate = 0.2; a.play().catch(() => {});</script>`,
  // A call that rings and is missed. The site stops the ringtone, and may unload it.
  ringing: () => RING(''),
  missed: () => RING(AFTER('a', 7000, 'a.pause();')),
  unloaded: () => RING(AFTER('a', 7000, "a.pause(); a.removeAttribute('src'); a.load();")),
  // A voice message: longer than a ping, and worth playing again.
  voice: () => `<script>const a = __add(new Audio('/tone.wav?s=40')); a.dataset.id = 'voice'; a.play().catch(() => {}); ${AFTER('a', 7000, 'a.pause();')}</script>`,
  // Calls: a live stream in a media element. "call" is heard, "silent" never is (a page that keeps its sound output open).
  call: () => CALL(0.004, ""),
  silent: () => STREAM(0, ""),
  // Both at once, as a chat site may do: the output is kept open, and now and then a message comes in.
  chat: () => STREAM(0, "") + PAGES.ping(),
  // The other side hangs up: the stream ends, and the page leaves its player as it is.
  hangup: () => CALL(0.004, AFTER('el', 18000, 'a.close(); b.close();')),
  // The user's own camera picture before joining: live, but there is nothing to hear.
  camera: () => `<video data-id=self width=300 height=200 muted autoplay></video><canvas></canvas><script>
    const c = document.querySelector('canvas'), g = c.getContext('2d'); setInterval(() => g.fillRect(Math.random() * 99, 9, 9, 9), 100);
    document.querySelector('video').srcObject = c.captureStream(10);</script>`,
  other: () => `another tab`,
};

// ---------------------------------------------------------------- the rig

export async function start({ browser = "chrome", extension = path.join(HERE, "..", "..", "extension"), headful = false, mute = true, log = () => {} } = {}) {
  const exe = process.env.BROWSER_PATH || PATHS[browser]?.[process.platform];
  if (!exe || !fs.lstatSync(exe, { throwIfNoEntry: false })) throw new Error(`Browser not found: ${exe}. Set BROWSER_PATH.`);
  const firefox = browser === "firefox";
  const work = fs.mkdtempSync(path.join(os.tmpdir(), "fmc-sleep-"));
  const began = Date.now();
  const note = (s) => log(`${((Date.now() - began) / 1000).toFixed(1).padStart(7)}s  ${s}`);

  // pages and what they say
  const visits = new Map(), said = new Map();
  const pages = http.createServer((req, res) => {
    const url = new URL(req.url, "http://x"), name = url.pathname.slice(1);
    if (name === "beacon") {
      let body = "";
      req.on("data", (d) => (body += d)).on("end", () => { const b = JSON.parse(body); said.set(b.name, { ...b, at: Date.now() }); res.writeHead(204).end(); });
      return;
    }
    if (name === "tone.wav") {
      const seconds = Number(url.searchParams.get("s")) || 60;
      if (!tones.has(seconds)) tones.set(seconds, tone(seconds, mute ? 12 : 1));
      const wav = tones.get(seconds), range = /bytes=(\d+)-(\d*)/.exec(req.headers.range || "");
      const from = range ? Number(range[1]) : 0, to = range && range[2] ? Number(range[2]) : wav.length - 1;
      res.writeHead(range ? 206 : 200, { "Content-Type": "audio/wav", "Accept-Ranges": "bytes", ...(range && { "Content-Range": `bytes ${from}-${to}/${wav.length}` }) });
      res.end(wav.subarray(from, to + 1));
      return;
    }
    if (!PAGES[name]) return res.writeHead(404).end();
    const key = name + url.search, visit = (visits.get(key) || 0) + 1;
    visits.set(key, visit);
    res.writeHead(200, { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" });
    res.end(`<!doctype html><title>${key}</title>${BEACON}${PAGES[name](visit)}`);
  });
  const pagesPort = await listen(pages);

  // the widget's part
  const tabs = new Map(), replies = new Map(), history = [], sockets = new Set();
  let socket = null, hello = null, connections = 0, nextReply = 0;
  const bridge = http.createServer();
  bridge.on("upgrade", (req, s) => {
    const accept = crypto.createHash("sha1").update(req.headers["sec-websocket-key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").digest("base64");
    s.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\n\r\n`);
    socket = s; connections++; sockets.add(s); tabs.clear(); note("connected");
    let buf = Buffer.alloc(0);
    s.on("error", () => {});
    s.on("close", () => { sockets.delete(s); note("disconnected"); if (socket === s) { socket = null; tabs.clear(); } }); // as the widget does
    s.on("data", (data) => {
      buf = Buffer.concat([buf, data]);
      while (buf.length >= 2) {
        let length = buf[1] & 127, at = 2;
        if (length === 126) { if (buf.length < 4) return; length = buf.readUInt16BE(2); at = 4; }
        else if (length === 127) { if (buf.length < 10) return; length = Number(buf.readBigUInt64BE(2)); at = 10; }
        if (buf.length < at + 4 + length) return;
        const mask = buf.subarray(at, at + 4), text = Buffer.from(buf.subarray(at + 4, at + 4 + length)), opcode = buf[0] & 15;
        for (let i = 0; i < length; i++) text[i] ^= mask[i % 4];
        buf = buf.subarray(at + 4 + length);
        if (opcode === 8) { s.end(); continue; }
        if (opcode === 1) onMessage(JSON.parse(text.toString()));
      }
    });
  });
  const put = (t) => {
    tabs.set(t.tabId, t);
    history.push({ at: Date.now(), ...t });
    note(`row ${t.tabId} ${t.waking ? "WAKING" : t.needsTab ? "NEEDS-TAB" : t.asleep ? "ASLEEP" : t.paused ? "paused" : "playing"} ${t.position}/${t.duration} vol=${t.volume} "${t.title}"`);
  };
  function onMessage(msg) {
    if (msg.type === "hello") hello = msg;
    else if (msg.type === "snapshot") { tabs.clear(); msg.tabs.forEach(put); }
    else if (msg.type === "tab") put(msg.tab);
    else if (msg.type === "tabRemoved") { tabs.delete(msg.tabId); history.push({ at: Date.now(), tabId: msg.tabId, removed: true }); note(`row ${msg.tabId} removed`); }
    else if (msg.type === "test") { replies.get(msg.id)?.(msg); replies.delete(msg.id); }
    else if (msg.type === "event") note(`  event ${msg.text}`);
  }
  function send(command) {
    if (!socket) throw new Error("the extension is not connected");
    if (command.action !== "test") note(`>> ${command.action}${command.volume ?? command.position ?? ""} ${command.tabId ?? ""}`);
    const data = Buffer.from(JSON.stringify(command));
    const head = data.length < 126 ? Buffer.from([0x81, data.length]) : Buffer.from([0x81, 126, data.length >> 8, data.length & 255]);
    socket.write(Buffer.concat([head, data]));
  }
  /** Asks the hook in the extension copy to call a tabs function. */
  function tabsApi(op, ...args) {
    return new Promise((resolve, reject) => {
      const id = ++nextReply;
      const timer = setTimeout(() => { replies.delete(id); reject(new Error(`no answer: ${op}`)); }, 60000);
      replies.set(id, (m) => { clearTimeout(timer); m.error ? reject(new Error(`${op}: ${m.error}`)) : resolve(m.result); });
      send({ action: "test", id, op, args });
    });
  }
  const bridgePort = await listen(bridge);

  // the extension under test
  const ext = path.join(work, "extension");
  fs.cpSync(extension, ext, { recursive: true });
  if (firefox) fs.copyFileSync(path.join(ext, "manifest.firefox.json"), path.join(ext, "manifest.json"));
  fs.rmSync(path.join(ext, "manifest.firefox.json"), { force: true });
  const worker = path.join(ext, "background.js"), code = fs.readFileSync(worker, "utf8");
  if (!code.includes("47321") || !code.includes("function handleCommand(")) throw new Error("background.js changed: update rig.mjs");
  fs.writeFileSync(worker, code.replaceAll("47321", String(bridgePort)) + `
;(() => {
  const real = handleCommand;
  handleCommand = (msg) => {
    if (!msg || msg.action !== "test") return real(msg);
    const run = { lateSleepSignal: (id) => void markAsleep(id) }[msg.op] || chrome.tabs[msg.op].bind(chrome.tabs);
    Promise.resolve().then(() => run(...msg.args)).then((result) => send({ type: "test", id: msg.id, result }), (e) => send({ type: "test", id: msg.id, error: String(e) }));
  };
  chrome.tabs.onUpdated.addListener((id, c) => send({ type: "event", text: "updated " + id + " " + JSON.stringify({ ...c, favIconUrl: undefined }) }));
  chrome.tabs.onReplaced.addListener((a, r) => send({ type: "event", text: "replaced " + r + " by " + a }));
})();`);

  // the browser
  let child, call, marionette;
  if (firefox) ({ child, marionette } = await startFirefox(exe, work, ext, headful, mute));
  else ({ child, call } = await startChromium(exe, work, ext, headful, mute));
  if (!(await within(60000, () => hello))) { child.kill(); throw new Error("the extension never connected"); }

  const rig = {
    browser, firefox, tabs, history, note, send, tabsApi, call, marionette,
    get connections() { return connections; },
    get connected() { return !!socket; },
    get version() { return hello.version; },
    url: (page) => `http://127.0.0.1:${pagesPort}/${page}`,
    /** What the page itself says: null if it has not spoken for a while (not running). */
    page(page) { const s = said.get(page); return s && Date.now() - s.at < 8000 ? s : null; },
    lastSaid: (page) => said.get(page),
    playing(page) { return (rig.page(page)?.media || []).filter((m) => !m.paused && m.ready >= 2); },
    row: (id) => tabs.get(id),
    /** Firefox only: changes a setting while it runs. */
    async setPref(name, value) {
      await marionette("Marionette:SetContext", { value: "chrome" });
      await marionette("WebDriver:ExecuteScript", { script: `Services.prefs.setIntPref(arguments[0], arguments[1]);`, args: [name, value] });
    },
    /** Closes the bridge as a restarting widget would. */
    dropConnection() { socket?.destroy(); socket = null; tabs.clear(); },
    async open(page, active = true) {
      const tab = await tabsApi("create", { url: rig.url(page), active });
      return tab.id;
    },
    tab: (id) => tabsApi("get", id),
    show: (id) => tabsApi("update", id, { active: true }),
    /** Freezes the page as the browser's own sleeping tabs do (Chromium only). */
    async freeze(page, frozen = true) {
      const { result } = await call("Target.getTargets");
      const target = result.targetInfos.find((t) => t.type === "page" && t.url === rig.url(page));
      const { result: a } = await call("Target.attachToTarget", { targetId: target.targetId, flatten: true });
      const r = await call("Page.setWebLifecycleState", { state: frozen ? "frozen" : "active" }, a.sessionId);
      if (r.error) throw new Error(r.error.message);
    },
    async stop() {
      for (const s of sockets) s.destroy();
      const gone = new Promise((r) => (child.exitCode === null ? child.once("exit", r) : r()));
      if (firefox) marionette("Marionette:Quit", { flags: ["eForceQuit"] }).catch(() => {});
      else call("Browser.close");
      await Promise.race([gone, sleep(10000)]);
      child.kill();
      pages.close(); bridge.close();
      try { fs.rmSync(work, { recursive: true, force: true, maxRetries: 5, retryDelay: 300 }); } catch { /* still in use: left to the system's temp cleanup */ }
    },
  };
  return rig;
}

async function startChromium(exe, work, ext, headful, mute) {
  const child = spawn(exe, [...(headful ? ["--window-position=-2400,0"] : ["--headless=new"]), `--user-data-dir=${path.join(work, "profile")}`, "--remote-debugging-pipe",
    "--enable-unsafe-extension-debugging", "--autoplay-policy=no-user-gesture-required", ...(mute ? ["--mute-audio"] : []), "--no-first-run",
    "--no-default-browser-check", "--window-size=1280,900", "--lang=en-US", "--edge-skip-compat-layer-relaunch", "about:blank"], { stdio: ["ignore", "ignore", "ignore", "pipe", "pipe"] });
  const pending = new Map();
  let nextId = 0, buf = "";
  child.stdio[3].on("error", () => {});
  child.stdio[4].on("error", () => {});
  child.stdio[4].setEncoding("utf8").on("data", (d) => {
    buf += d;
    for (let i; (i = buf.indexOf("\0")) >= 0; buf = buf.slice(i + 1)) {
      const msg = JSON.parse(buf.slice(0, i));
      if (msg.id) { pending.get(msg.id)?.(msg); pending.delete(msg.id); }
    }
  });
  const call = (method, params = {}, sessionId) => new Promise((resolve) => {
    const id = ++nextId;
    const timer = setTimeout(() => { pending.delete(id); resolve({ error: { message: "timeout: " + method } }); }, 30000);
    pending.set(id, (m) => { clearTimeout(timer); resolve(m); });
    child.stdio[3].write(JSON.stringify({ id, method, params, sessionId }) + "\0");
  });
  const loaded = await call("Extensions.loadUnpacked", { path: ext });
  if (loaded.error) { child.kill(); throw new Error("extension not loaded: " + loaded.error.message); }
  return { child, call };
}

async function startFirefox(exe, work, ext, headful, mute) {
  const profile = path.join(work, "profile"), probe = net.createServer(), port = await listen(probe);
  await new Promise((r) => probe.close(r));
  fs.mkdirSync(profile);
  const prefs = { "marionette.port": port, ...(mute && { "media.volume_scale": "0.0" }), "media.autoplay.default": 0, "browser.shell.checkDefaultBrowser": false,
    "browser.aboutwelcome.enabled": false, "datareporting.policy.dataSubmissionEnabled": false, "toolkit.telemetry.reportingpolicy.firstRun": false,
    "browser.startup.page": 0, "browser.sessionstore.resume_from_crash": false, "app.update.auto": false, "app.normandy.enabled": false,
    "extensions.originControls.grantByDefault": true, ...JSON.parse(process.env.FIREFOX_PREFS || "{}") };
  fs.writeFileSync(path.join(profile, "user.js"), Object.entries(prefs).map(([k, v]) => `user_pref(${JSON.stringify(k)}, ${JSON.stringify(v)});`).join("\n"));
  const child = spawn(exe, ["--marionette", ...(headful ? [] : ["--headless"]), "--no-remote", "--profile", profile],
    { stdio: "ignore", env: { ...process.env, MOZ_REMOTE_ALLOW_SYSTEM_ACCESS: "1" } });
  let socket = null;
  if (!(await within(60000, () => new Promise((r) => { const s = net.connect(port, "127.0.0.1", () => { socket = s; r(true); }); s.on("error", () => r(false)); })))) throw new Error("Firefox did not start");
  const pending = new Map();
  let nextId = 0, buf = Buffer.alloc(0);
  socket.on("data", (d) => {
    buf = Buffer.concat([buf, d]);
    for (;;) {
      const colon = buf.indexOf(":"), length = Number(buf.subarray(0, Math.max(0, colon)));
      if (colon < 1 || buf.length < colon + 1 + length) return;
      const msg = JSON.parse(buf.subarray(colon + 1, colon + 1 + length));
      buf = buf.subarray(colon + 1 + length);
      if (Array.isArray(msg)) { const p = pending.get(msg[1]); pending.delete(msg[1]); msg[2] ? p?.reject(new Error(msg[2].message)) : p?.resolve(msg[3]); }
    }
  });
  const marionette = (name, params = {}) => new Promise((resolve, reject) => {
    const id = ++nextId, data = JSON.stringify([0, id, name, params]);
    pending.set(id, { resolve, reject });
    socket.write(`${Buffer.byteLength(data)}:${data}`);
  });
  await marionette("WebDriver:NewSession", {});
  await marionette("Addon:Install", { path: ext, temporary: true });
  return { child, marionette };
}
