// Floating Media Controller Bridge — MV3 service worker.
// Aggregates per-tab media state reported by content.js and mirrors it to the
// desktop widget over a loopback WebSocket. Commands from the widget are routed
// back to the exact frame that owns the media element.
"use strict";

const PORT = 47321; // Must match "BridgePort" in %LOCALAPPDATA%\FloatingMediaController\settings.json
const BRIDGE_URL = `ws://127.0.0.1:${PORT}`;
const KEEPALIVE_MS = 20000; // < 30 s so Chrome keeps the service worker alive while connected
const MAX_BACKOFF_MS = 15000;
const RECONNECT_ALARM = "fmc-reconnect";
const ACK_MS = 1500; // a page that has not answered a command by then may not be running (frozen / sleeping)
const BUSY_MS = 15000; // …but if the browser says the tab is awake, it is more likely busy: give it this long
const WAKE_TIMEOUT_MS = 20000; // a woken tab that has loaded and not started by then needs the user to look at it
const LOAD_TIMEOUT_MS = 90000; // how long it may take to load, on a slow connection or a busy computer
const WAKE_PROBE_MS = 1000; // how often a waking page is asked to start its media
const HELD_PROBES = 3; // act after this many "the browser holds / blocks my playback" answers
const OTHER_PROBES = 6; // …and after this many "what played before is not here": a feed may still be loading
const PING_MS = 1000; // a page that runs answers a ping well within this
const THAW_MS = 5000; // a frozen page that is on screen runs again well within this

/** @type {WebSocket | null} */
let socket = null;
let backoff = 1000;
let reconnectTimer = 0;
let keepAliveTimer = 0;
let browserName = "Chrome";
const browserReady = detectBrowser().then((name) => (browserName = name));

/**
 * tabId -> { frames: Map<frameId, state>, title, url, favIconUrl, asleep, idle, waking, pending, needsTab }
 * state = { paused, volume, muted, mediaTitle, artist, ts }
 * asleep:  the page is frozen or discarded, so its media cannot play; the row stays, as a sleeping tab.
 * idle:    the page runs again, but what played before the tab slept has not been started in it.
 * waking:  { intent, timer, probe, held, other, shownOver, opened } while the tab is being brought to carry out a command.
 * pending: level and position changes made while asleep, applied when its media next plays.
 * needsTab: waking it in the background did not get it playing; the next Play opens the tab itself.
 */
const tabs = new Map();

// ------------------------------------------------------------------ browser detection

async function detectBrowser() {
  if (/Firefox\//.test(navigator.userAgent)) return "Firefox";
  try {
    if (navigator.brave && (await navigator.brave.isBrave())) return "Brave";
  } catch (_) {
    /* not Brave */
  }
  const brands = (navigator.userAgentData && navigator.userAgentData.brands) || [];
  const names = brands.map((b) => b.brand);
  if (names.some((n) => /edge/i.test(n))) return "Edge";
  if (names.some((n) => /opera/i.test(n))) return "Opera";
  if (/Vivaldi/i.test(navigator.userAgent)) return "Vivaldi";
  if (/Edg\//.test(navigator.userAgent)) return "Edge";
  return "Chrome";
}

// ------------------------------------------------------------------ connection

function connect() {
  if (socket && (socket.readyState === WebSocket.OPEN || socket.readyState === WebSocket.CONNECTING)) return;
  clearTimeout(reconnectTimer);

  let ws;
  try {
    ws = new WebSocket(BRIDGE_URL);
  } catch (_) {
    scheduleReconnect();
    return;
  }
  socket = ws;

  ws.onopen = async () => {
    backoff = 1000;
    setBadge(true);
    await browserReady;
    await tabsReady;
    send({ type: "hello", browser: browserName, version: chrome.runtime.getManifest().version });
    sendSnapshot();
    requestReportsFromAllTabs();
    startKeepAlive();
  };

  ws.onmessage = (event) => {
    let msg;
    try {
      msg = JSON.parse(event.data);
    } catch (_) {
      return;
    }
    handleCommand(msg);
  };

  ws.onclose = () => {
    if (socket === ws) socket = null;
    setBadge(false);
    stopKeepAlive();
    scheduleReconnect();
  };

  ws.onerror = () => {
    /* onclose follows; desktop app is probably not running */
  };
}

function scheduleReconnect() {
  clearTimeout(reconnectTimer);
  reconnectTimer = setTimeout(connect, backoff);
  backoff = Math.min(backoff * 2, MAX_BACKOFF_MS);
}

function startKeepAlive() {
  stopKeepAlive();
  keepAliveTimer = setInterval(() => {
    send({ type: "ping" });
    // Firefox stops an extension that has been idle for 30 s, socket or not; calling an extension API counts as use.
    chrome.runtime.getPlatformInfo().catch(() => {});
  }, KEEPALIVE_MS);
}

function stopKeepAlive() {
  clearInterval(keepAliveTimer);
  keepAliveTimer = 0;
}

function send(payload) {
  if (socket && socket.readyState === WebSocket.OPEN) {
    socket.send(JSON.stringify(payload));
    return true;
  }
  return false;
}

function setBadge(connected) {
  try {
    chrome.action.setBadgeText({ text: connected ? "ON" : "" });
    chrome.action.setBadgeBackgroundColor({ color: "#16A34A" });
    chrome.action.setTitle({
      title: connected ? "Connected to Floating Media Controller" : "Floating Media Controller not running",
    });
  } catch (_) {
    /* action API unavailable */
  }
}

// ------------------------------------------------------------------ tab state

function cleanTitle(title) {
  return (title || "")
    .replace(/^\(\d+\+?\)\s*/, "") // "(3) Song - YouTube" notification counter
    .replace(/\s+-\s+YouTube( Music)?$/i, "")
    .trim();
}

/** Picks the frame whose media should represent the tab: playing first, then most recent. */
function primaryFrame(entry) {
  let best = null;
  for (const [frameId, state] of entry.frames) {
    if (
      !best ||
      (!state.paused && best.state.paused) ||
      (state.paused === best.state.paused && state.ts > best.state.ts)
    ) {
      best = { frameId, state };
    }
  }
  return best;
}

// ------------------------------------------------------------------ site icons

// Chromium browsers serve every site's favicon, as PNG, from the browser's own cache ("favicon" permission):
// no network request, and it also works for sites whose icon is SVG or that have none in the tab strip.
const FAVICON_API = ((chrome.runtime.getManifest().permissions || []).includes("favicon"));
const favicons = new Map(); // origin -> data: URL | null | Promise

function toBase64(buffer) {
  let binary = "";
  const bytes = new Uint8Array(buffer);
  for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
  return btoa(binary);
}

/** Firefox: its tabs report SVG icons as such, which the widget cannot draw; rasterise them here (event page DOM). */
async function rasterise(url) {
  if (typeof document === "undefined" || typeof Image === "undefined") return null;
  const img = new Image();
  img.src = url;
  await img.decode();
  const canvas = document.createElement("canvas");
  canvas.width = canvas.height = 32;
  canvas.getContext("2d").drawImage(img, 0, 0, 32, 32);
  return canvas.toDataURL("image/png");
}

async function siteIcon(pageUrl, tabIconUrl) {
  let origin;
  try {
    origin = new URL(pageUrl).origin;
  } catch (_) {
    return null;
  }
  if (favicons.has(origin)) return favicons.get(origin);
  const job = (async () => {
    try {
      if (FAVICON_API) {
        const url = new URL(chrome.runtime.getURL("/_favicon/"));
        url.searchParams.set("pageUrl", pageUrl);
        url.searchParams.set("size", "32");
        const response = await fetch(url.toString());
        if (response.ok) return "data:image/png;base64," + toBase64(await response.arrayBuffer());
      }
      if (tabIconUrl && (/^data:image\/svg/i.test(tabIconUrl) || /\.svg(\?|#|$)/i.test(tabIconUrl))) return await rasterise(tabIconUrl);
    } catch (_) {
      /* fall back to the tab's own icon URL */
    }
    return null;
  })();
  favicons.set(origin, job);
  const icon = await job;
  if (favicons.size > 300) favicons.clear();
  favicons.set(origin, icon);
  return icon;
}

function refreshSiteIcon(tabId, entry) {
  let origin = "";
  try {
    origin = new URL(entry.url).origin;
  } catch (_) {
    return;
  }
  if (entry.iconOrigin === origin && entry.iconFor === entry.favIconUrl) return;
  entry.iconOrigin = origin;
  entry.iconFor = entry.favIconUrl;
  siteIcon(entry.url, entry.favIconUrl).then((icon) => {
    if (icon && tabs.get(tabId) === entry && entry.iconOrigin === origin) {
      entry.siteIcon = icon;
      sendTab(tabId);
    }
  });
}

function toWire(tabId, entry) {
  const primary = primaryFrame(entry);
  if (!primary) return null;
  const s = primary.state;
  if (s.kind === "call" && !isHeard(entry, s)) return null;
  const silent = !!entry.asleep || !!entry.waking || !!entry.idle || !!entry.needsTab;
  return {
    tabId,
    frameId: primary.frameId,
    title: s.mediaTitle || cleanTitle(entry.title),
    artist: s.artist || "",
    url: entry.url || "",
    favIconUrl: entry.siteIcon || entry.favIconUrl || null,
    paused: silent || !!s.paused,
    volume: typeof s.volume === "number" ? s.volume : 1,
    muted: !!s.muted,
    position: typeof s.position === "number" ? s.position : 0,
    duration: typeof s.duration === "number" ? s.duration : null,
    canPrevious: !!s.canPrevious,
    canNext: !!s.canNext,
    asleep: !!entry.asleep && !entry.waking,
    waking: !!entry.waking,
    needsTab: !!entry.needsTab && !entry.waking,
    artwork: s.artwork || null,
    kind: s.kind === "call" ? "call" : "media",
  };
}

function sendTab(tabId) {
  const entry = tabs.get(tabId);
  keepSleepers();
  if (!entry) return;
  const tab = toWire(tabId, entry);
  if (tab) send({ type: "tab", tab });
  else if (entry.listed) sendRemoved(tabId);
  entry.listed = !!tab;
}

// ------------------------------------------------------------------ calls
// A live stream in a player is not yet a call: pages also keep one open with nothing in it. The browser knows whether the
// tab can be heard. A call is listed once it has been heard for a moment (a message sound is shorter), and until it has been
// silent for a while. Muted or turned down from the widget it stays: it could not be turned up again otherwise.

const CALL_HEARD_MS = 6000; // Firefox calls a tab audible for four seconds after a ping of one
const CALL_QUIET_MS = 60000;

function isHeard(entry, state) {
  if (entry.asleep || entry.waking || state.paused) return false; // a call does not go on in a page that does not run
  return !!entry.call && (entry.audible || !!state.muted || state.volume === 0 || Date.now() - entry.quietSince < CALL_QUIET_MS);
}

/** Something about the tab's sound changed, or enough time has passed: is it a call now, or no longer? */
function checkCall(tabId, audible) {
  const entry = tabs.get(tabId);
  const primary = entry && primaryFrame(entry);
  if (!primary || primary.state.kind !== "call") {
    if (entry) entry.call = false;
    return;
  }
  if (audible !== undefined && primary.state.audible !== undefined) audible = primary.state.audible; // Firefox: the page listens
  const now = Date.now(), silenced = !!primary.state.muted || primary.state.volume === 0;
  if (audible !== undefined && audible !== entry.audible) {
    entry.audible = audible;
    if (audible) entry.heardSince = now;
    else entry.quietSince = now;
  }
  if (silenced) entry.quietSince = now; // from here on it has to be heard again
  if (entry.audible && now - entry.heardSince >= CALL_HEARD_MS) entry.call = true;
  else if (!entry.audible && !silenced && now - entry.quietSince >= CALL_QUIET_MS) entry.call = false;
  clearTimeout(entry.callTimer);
  const left = entry.audible ? (entry.call ? 0 : entry.heardSince + CALL_HEARD_MS - now)
    : entry.call && !silenced ? entry.quietSince + CALL_QUIET_MS - now : 0;
  if (left > 0) entry.callTimer = setTimeout(() => checkCall(tabId), left + 50);
  if (!!entry.listed !== !!toWire(tabId, entry)) sendTab(tabId);
}

function sendRemoved(tabId) {
  send({ type: "tabRemoved", tabId });
}

function sendSnapshot() {
  const list = [];
  for (const [tabId, entry] of tabs) {
    const tab = toWire(tabId, entry);
    entry.listed = !!tab;
    if (tab) list.push(tab);
  }
  send({ type: "snapshot", tabs: list });
}

async function requestReportsFromAllTabs() {
  try {
    const all = await chrome.tabs.query({});
    for (const t of all) {
      if (t.id !== undefined && t.id >= 0) {
        chrome.tabs.sendMessage(t.id, { type: "fmc:cmd", cmd: "report" }).catch(() => {});
      }
    }
  } catch (_) {
    /* ignore */
  }
}

function dropTab(tabId) {
  const entry = tabs.get(tabId);
  if (entry && entry.waking) stopWaking(tabId, entry);
  if (tabs.delete(tabId)) sendRemoved(tabId);
  keepSleepers();
}

/** The widget's Refresh: look at every tab again, reconnect pages that lost their script, drop rows with nothing behind them. */
async function refreshAll() {
  const started = Date.now();
  await sweepTabs();
  const all = await chrome.tabs.query({ url: ["http://*/*", "https://*/*", "file:///*"] }).catch(() => []);
  await Promise.all(all.map(async (tab) => {
    if (tab.id === undefined || tab.id < 0 || isAsleep(tab)) return;
    const ask = { type: "fmc:cmd", cmd: "report" };
    if ((await deliver(tab.id, ask)) !== "gone") return;
    try {
      await injectInto(tab.id);
      await deliver(tab.id, ask);
    } catch (_) {
      /* a page scripts cannot run in */
    }
  }));
  await new Promise((resolve) => setTimeout(resolve, 500)); // the reports themselves arrive as separate messages
  for (const [tabId, entry] of [...tabs]) {
    if (entry.asleep || entry.waking) continue;
    if (entry.idle) entry.frames.clear(); // it runs, and has nothing playing
    for (const [frameId, state] of [...entry.frames]) if (state.ts < started) entry.frames.delete(frameId);
    if (entry.frames.size === 0) {
      dropTab(tabId); // awake, and no page in it has media any more
    }
  }
  sendSnapshot();
}

// Reports from content scripts (one per frame).
chrome.runtime.onMessage.addListener((msg, sender) => {
  if (!msg || !sender.tab || sender.tab.id === undefined) return;
  tabsReady.then(() => onPageMessage(msg, sender));
});

function onPageMessage(msg, sender) {
  const tabId = sender.tab.id;
  if (msg.type === "fmc:asleep") {
    markAsleep(tabId, true);
    return;
  }
  if (msg.type === "fmc:wake") {
    onWakeStatus(tabId, msg.status);
    return;
  }
  if (msg.type !== "fmc:state") return;
  const frameId = sender.frameId || 0;
  const state = msg.state || {};
  let entry = tabs.get(tabId);

  if (entry && entry.waking && !msg.woke) return; // only the answer to our own "wake" says that the right media is there
  if (!state.hasMedia) {
    // The old page unloading and a new one starting say "no media": keep the row of a tab that slept or is waking.
    if (!entry || entry.asleep || entry.idle || entry.needsTab) return;
    if (entry.frames.delete(frameId)) {
      if (entry.frames.size === 0) dropTab(tabId);
      else sendTab(tabId);
    }
    return;
  }
  // After a reload a feed holds other posts: a paused one of those is not what this row is about.
  if (entry && (entry.needsTab || entry.idle) && state.paused && msg.match === "other") return;

  if (!entry) {
    entry = { frames: new Map() };
    tabs.set(tabId, entry);
  }
  // A report can be overtaken by the tab falling asleep, or come from a page that has just gone.
  if (entry.asleep || entry.frames.size === 0) setTimeout(() => markAsleep(tabId), 0);
  let intent = null;
  if (entry.asleep || entry.waking || entry.idle || entry.needsTab) {
    // A running page is reporting again: what was kept from before the tab slept is stale.
    const slept = wantOf(entry);
    entry.frames.clear();
    if (entry.waking) {
      intent = { ...entry.waking.intent };
      stopWaking(tabId, entry);
    } else if (entry.pending) {
      intent = { ...entry.pending, play: undefined }; // woken by the user: only re-apply level changes
    }
    // Not a place in something else, and not a place the page never left.
    if (intent && (msg.match === "other" || (msg.match === "here" && !intent.moved))) delete intent.position;
    if (intent && slept) intent.duration = slept.duration; // the page may put an advert first
    entry.asleep = false;
    entry.idle = false;
    entry.waking = null;
    entry.pending = null;
    entry.needsTab = false;
  }
  entry.title = sender.tab.title;
  entry.url = sender.tab.url;
  entry.favIconUrl = sender.tab.favIconUrl;
  entry.frames.set(frameId, { ...state, ts: Date.now() });
  checkCall(tabId, state.audible ?? !!sender.tab.audible);
  sendTab(tabId);
  refreshSiteIcon(tabId, entry);
  if (intent) {
    // Carry out what the user asked for while the tab was asleep, in the frame that has the media now.
    tellPage(tabId, { type: "fmc:cmd", cmd: "restore", ...intent }, { frameId }).catch(() => {});
  }
}

// ------------------------------------------------------------------ sleeping tabs
// Whether a tab sleeps is for its page to say: it answers, or it does not. Events come late, twice or not at all, and the
// browser's own word can be wrong for good: a tab that Edge or Chrome froze, then discarded (the usual order) and loaded
// again keeps "frozen: true" while it plays. Listed as asleep, it would be "woken", that is reloaded, by a press on Pause.

/** Does the browser say that the tab sleeps (discarded, or frozen by Edge/Chrome)? Only "discarded" can be relied on. */
function isAsleep(tab) {
  return !!(tab && (tab.discarded || tab.frozen));
}

/**
 * Sends our content script in that tab a message. Rejects if there is none.
 * A tab that Firefox discards just as it is being loaded again ends up loaded and running, but Firefox goes on taking it
 * for one that is not restored yet and delivers no messages to it. Scripts still run there, so the message goes that way.
 */
async function tellPage(tabId, payload, options) {
  try {
    return await chrome.tabs.sendMessage(tabId, payload, options);
  } catch (e) {
    if (browserName !== "Firefox") throw e;
    const tab = await chrome.tabs.get(tabId);
    if (isAsleep(tab) || tab.status !== "complete") throw e;
    const target = options && options.frameId !== undefined ? { tabId, frameIds: [options.frameId] } : { tabId, allFrames: true };
    const func = (msg) => typeof window.__fmcBridgeCommand === "function" && window.__fmcBridgeCommand(msg);
    const results = await chrome.scripting.executeScript({ target, func, args: [payload] });
    if (!results.some((r) => r.result)) throw e;
    return { ok: true };
  }
}

/** Does the page run? "ok", "gone" (it runs, or is loading, without our script) or "timeout" (it does not, or is busy). */
function ping(tabId, ms = PING_MS) {
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve("timeout"), ms);
    tellPage(tabId, { type: "fmc:cmd", cmd: "ping" }).then(() => resolve("ok"), () => resolve("gone")).then(() => clearTimeout(timer));
  });
}

/**
 * Something suggests that the tab fell asleep or woke up: see for ourselves, and correct its row. Resolves when the row
 * is right. "told": the page itself said that it is being frozen (Chrome before 132 has no other sign of it).
 */
function markAsleep(tabId, told = false) {
  const entry = tabs.get(tabId);
  if (!entry || entry.waking) return Promise.resolve();
  if (entry.checking) {
    entry.checkAgain = true; // what that check has read may be out of date by now
    return entry.checking;
  }
  entry.checking = (async () => {
    do {
      entry.checkAgain = false;
      await checkSleep(tabId, entry, told);
    } while (entry.checkAgain && tabs.get(tabId) === entry && !entry.waking);
  })().catch(() => {}).then(() => { entry.checking = null; });
  return entry.checking;
}

async function checkSleep(tabId, entry, told) {
  const current = () => tabs.get(tabId) === entry && !entry.waking;
  const tab = await chrome.tabs.get(tabId).catch(() => null);
  if (!current()) return;
  if (!tab) {
    dropTab(tabId);
    return;
  }
  if (tab.discarded) {
    fallAsleep(tabId, entry);
    return;
  }
  const answer = await ping(tabId);
  if (!current()) return;
  if (answer === "ok") {
    wokeUp(tabId, entry);
  } else if (answer === "timeout") {
    const now = await chrome.tabs.get(tabId).catch(() => null);
    if (current() && now && (isAsleep(now) || (told && now.frozen === undefined))) fallAsleep(tabId, entry); // otherwise it is only busy
  }
}

/** Reports come with media events only: works out how far playing media has got since, and stops the clock. */
function stopClock(state) {
  if (!state.paused && typeof state.position === "number") {
    const at = Math.min(state.position + (Date.now() - state.ts) / 1000, state.duration || Infinity);
    state.position = Math.round(at * 10) / 10;
  }
  state.paused = true;
}

function fallAsleep(tabId, entry) {
  if (!entry.asleep) {
    entry.asleep = true;
    entry.idle = false;
    entry.needsTab = false;
    entry.frames.forEach(stopClock);
    sendTab(tabId);
  }
  if (entry.watched) return;
  // A frozen page gets its messages when it runs again, so this one is answered at that moment.
  entry.watched = true;
  tellPage(tabId, { type: "fmc:cmd", cmd: "ping" }).then(() => true, () => false).then((answered) => {
    entry.watched = false;
    if (answered) markAsleep(tabId);
  });
}

/** The page runs. It reports what it has; if that is nothing it has played yet, the row stays, as paused. */
function wokeUp(tabId, entry) {
  if (!entry.asleep) return;
  entry.asleep = false;
  entry.idle = true;
  sendTab(tabId);
  tellPage(tabId, { type: "fmc:cmd", cmd: "report", want: wantOf(entry) }).catch(() => {});
}

/** What the row is about, so that after a reload the page starts that and nothing else. */
function wantOf(entry) {
  const primary = primaryFrame(entry);
  return (primary && primary.state.id) || null;
}

// The browser may stop the extension in between. Running pages report again; sleeping ones cannot, so those are kept.
const SLEEPERS = "sleepers";
let keepTimer = 0;
function keepSleepers() {
  if (keepTimer) return;
  keepTimer = setTimeout(() => {
    keepTimer = 0;
    const list = [];
    for (const [tabId, e] of tabs) {
      if (!e.asleep && !e.waking && !e.idle && !e.needsTab) continue;
      const pending = e.waking ? { ...e.waking.intent, play: undefined, skip: undefined } : e.pending;
      list.push({ tabId, frames: [...e.frames], title: e.title, url: e.url, favIconUrl: e.favIconUrl, siteIcon: e.siteIcon, needsTab: !!e.needsTab, pending });
    }
    const text = JSON.stringify(list);
    if (text === keepSleepers.last) return;
    keepSleepers.last = text;
    chrome.storage.session.set({ [SLEEPERS]: list }).catch(() => {}); // too large, say: they are listed until the next stop
  }, 100);
}

const tabsReady = (async () => {
  const kept = await chrome.storage.session.get(SLEEPERS).catch(() => ({}));
  for (const { tabId, frames, ...entry } of kept[SLEEPERS] || []) {
    tabs.set(tabId, { ...entry, frames: new Map(frames), asleep: true });
  }
  await Promise.all([...tabs.keys()].map((tabId) => markAsleep(tabId)));
})().catch(() => {});

/** What a command to a sleeping tab should do once the tab is running again. */
function intentFor(msg, entry) {
  const primary = primaryFrame(entry);
  const last = primary ? primary.state : {};
  const intent = { ...((entry.waking && entry.waking.intent) || entry.pending || {}) };
  switch (msg.action) {
    case "togglePlay":
      intent.play = !(entry.waking && intent.play); // a second toggle while waking cancels the first
      if (!intent.play) delete intent.skip;
      break;
    case "play":
      intent.play = true;
      break;
    case "pause":
      intent.play = false;
      delete intent.skip;
      break;
    case "seek":
      intent.position = Number(msg.position);
      intent.moved = true;
      if (intent.play === undefined) intent.play = false; // stay paused where the user put it
      break;
    case "next":
    case "previous":
      intent.skip = msg.action;
      intent.play = true;
      break;
    case "setVolume":
      intent.volume = Number(msg.volume);
      break;
    case "setMute":
      intent.muted = !!msg.muted;
      break;
  }
  if (intent.position === undefined && !intent.skip && typeof last.position === "number") intent.position = last.position;
  return intent;
}

/**
 * Applies a command to a sleeping tab. Level changes are remembered (and shown) without waking it;
 * anything that needs the page running reloads the tab in the background, keeping its place.
 */
function commandAsleep(tabId, entry, msg) {
  const intent = intentFor(msg, entry);
  const needsPage = !!intent.play || !!intent.skip; // a seek is kept like a level: it applies when the tab next plays
  const primary = primaryFrame(entry);
  if (primary) {
    if (msg.action === "setVolume") primary.state.volume = intent.volume;
    if (msg.action === "setMute") primary.state.muted = intent.muted;
    if (msg.action === "seek") primary.state.position = intent.position;
  }

  if (entry.waking) {
    entry.waking.intent = intent;
  } else if (needsPage) {
    startWaking(tabId, entry, intent);
  } else {
    entry.pending = intent;
  }
  sendTab(tabId);
}

/**
 * Gets a sleeping tab running and playing. A page that is only frozen is put on screen for a moment, which lets it go on
 * where it was; only a discarded one is loaded again. Browsers hold the playback of a tab that was discarded until it has
 * been on screen, and a reloaded page may wait for a click: so the page is asked to start its media, the tab is
 * shown for a moment if the browser holds it back, and if that fails too the widget is told (needsTab) rather than
 * left "waking". The next Play then opens the tab for the user.
 */
function startWaking(tabId, entry, intent) {
  const opened = !!entry.needsTab;
  entry.pending = null;
  entry.needsTab = false;
  const waking = { intent, held: 0, other: 0, shownOver: null, opened, want: wantOf(entry), slept: entry.asleep };
  entry.waking = waking;
  entry.asleep = true;
  entry.idle = false;
  const began = Date.now();
  const timeUp = async () => {
    const tab = await chrome.tabs.get(tabId).catch(() => null);
    if (!isWaking(tabId, entry, waking)) return;
    if (tab && tab.status === "loading" && Date.now() - began < LOAD_TIMEOUT_MS) waking.timer = setTimeout(timeUp, WAKE_TIMEOUT_MS / 4);
    else giveUpWaking(tabId, entry, waking);
  };
  waking.timer = setTimeout(timeUp, WAKE_TIMEOUT_MS);
  waking.restart = () => { // it has loaded: now it gets the full time to start
    clearTimeout(waking.timer);
    waking.timer = setTimeout(timeUp, WAKE_TIMEOUT_MS);
  };
  getRunning(tabId, entry, waking)
    .then(() => {
      if (!isWaking(tabId, entry, waking)) return;
      const ask = () => {
        if (!isWaking(tabId, entry, waking)) clearInterval(waking.probe);
        else tellPage(tabId, { type: "fmc:cmd", cmd: "wake", want: waking.want, play: !!(waking.intent.play || waking.intent.skip), opened }).catch(() => {});
      };
      waking.probe = setInterval(ask, WAKE_PROBE_MS);
      ask();
    })
    .catch(() => dropTab(tabId)); // no such tab any more
}

function isWaking(tabId, entry, waking) {
  return tabs.get(tabId) === entry && entry.waking === waking;
}

/** Makes the page run, with as little disturbance as possible. Throws if the tab is gone. */
async function getRunning(tabId, entry, waking) {
  const tab = await chrome.tabs.get(tabId);
  if (waking.opened) {
    await chrome.tabs.update(tabId, { active: true });
    await chrome.windows.update(tab.windowId, { focused: true });
    return;
  }
  if (!tab.discarded) {
    // It runs, though it may be busy: it starts when it is done. (Chrome before 132 doesn't say whether it is frozen.)
    if (!waking.slept) return;
    if (!tab.frozen && (tab.frozen === false || browserName === "Firefox" || (await ping(tabId)) !== "timeout")) return;
    await showBriefly(tabId, entry, waking);
    if ((await ping(tabId, THAW_MS)) !== "timeout" || !isWaking(tabId, entry, waking)) return;
  }
  await chrome.tabs.reload(tabId);
}

/** Puts the tab in front of its window (which is not raised). stopWaking brings back the tab that was there. */
async function showBriefly(tabId, entry, waking) {
  const tab = await chrome.tabs.get(tabId);
  if (tab.active || waking.shownOver !== null) return; // showing it changes nothing
  const [front] = await chrome.tabs.query({ windowId: tab.windowId, active: true });
  if (!front || waking.shownOver !== null || !isWaking(tabId, entry, waking)) return;
  waking.shownOver = front.id;
  await chrome.tabs.update(tabId, { active: true });
}

/** The tab did not start playing: say so, or, if the user already has it in front of them, let it go. */
function giveUpWaking(tabId, entry, waking) {
  if (!isWaking(tabId, entry, waking)) return;
  if (waking.opened) {
    dropTab(tabId); // what the row was about is not there any more: don't leave a ghost
    requestReport(tabId);
    return;
  }
  stopWaking(tabId, entry);
  entry.waking = null;
  entry.needsTab = !!(waking.intent.play || waking.intent.skip);
  entry.asleep = !entry.needsTab;
  entry.pending = { ...waking.intent, play: undefined, skip: undefined };
  sendTab(tabId);
  markAsleep(tabId); // it may have been discarded again meanwhile
}

/** The page has the media, ready but not started: that is all there is to do (the user paused again, or must click). */
function rest(tabId, entry, waking) {
  stopWaking(tabId, entry);
  entry.waking = null;
  entry.asleep = false;
  entry.idle = true;
  entry.pending = { ...waking.intent, play: undefined, skip: undefined };
  sendTab(tabId);
}

function requestReport(tabId) {
  tellPage(tabId, { type: "fmc:cmd", cmd: "report" }).catch(() => {});
}

/** Ends a wake, however it went, and goes back to the tab the user was on if this one was shown over it. */
function stopWaking(tabId, entry) {
  const { timer, probe, shownOver } = entry.waking;
  clearTimeout(timer);
  clearInterval(probe);
  if (shownOver === null) return;
  setTimeout(async () => {
    const tab = await chrome.tabs.get(tabId).catch(() => null);
    if (tab && tab.active) chrome.tabs.update(shownOver, { active: true }).catch(() => {}); // unless the user moved on
  }, 800);
}

/** A waking page says why its media is not playing yet. */
function onWakeStatus(tabId, status) {
  const entry = tabs.get(tabId);
  const waking = entry && entry.waking;
  if (!waking) return;
  if (status === "ready") {
    if (!waking.intent.play && !waking.intent.skip) rest(tabId, entry, waking);
  } else if (status === "other") {
    waking.other += 1;
    if (waking.other >= OTHER_PROBES) giveUpWaking(tabId, entry, waking);
  } else if (status === "held" || status === "blocked") {
    waking.held += 1;
    if (waking.held !== HELD_PROBES) return;
    if (status === "held") showBriefly(tabId, entry, waking).catch(() => {});
    else if (waking.opened) rest(tabId, entry, waking); // the tab is in front of the user, and takes a click
    else giveUpWaking(tabId, entry, waking); // autoplay with sound is off for this site: it takes a click in the page
  }
}

/**
 * Sends a command and reports "ok", "gone" (no content script) or "timeout" (page not running). A page that is only
 * busy still gets the command once it is done, so waking it, which reloads it, would lose the user's place for nothing.
 */
function deliver(tabId, payload, options) {
  return new Promise((resolve) => {
    let settled = false;
    const finish = (result) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      resolve(result);
    };
    let timer = setTimeout(async () => {
      const tab = await chrome.tabs.get(tabId).catch(() => null);
      if (!tab || isAsleep(tab)) finish("timeout");
      else if (!settled) timer = setTimeout(() => finish("timeout"), BUSY_MS - ACK_MS);
    }, ACK_MS);
    // Content scripts before 1.3 do not acknowledge; they resolve with undefined, which still means "alive".
    tellPage(tabId, payload, options).then(() => finish("ok"), () => finish("gone"));
  });
}

async function injectInto(tabId) {
  await chrome.scripting.executeScript({ target: { tabId, allFrames: true }, files: ["page-hook.js"], world: "MAIN" });
  await chrome.scripting.executeScript({ target: { tabId, allFrames: true }, files: ["content.js"] });
}

chrome.tabs.onRemoved.addListener((tabId) => dropTab(tabId));

// Discarding can give a tab a new id.
chrome.tabs.onReplaced.addListener((addedTabId, removedTabId) => {
  const entry = tabs.get(removedTabId);
  if (!entry) return;
  dropTab(removedTabId);
  entry.waking = null;
  entry.watched = false;
  entry.checking = null; // that was about the old id
  tabs.set(addedTabId, entry);
  fallAsleep(addedTabId, entry);
  sendTab(addedTabId); // also if it was asleep before: first frozen, now discarded
  markAsleep(addedTabId);
});

chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  // Discarded, frozen, running again, sounding, or loaded again by the user: each time, look what the row should say.
  if (changeInfo.discarded !== undefined || changeInfo.frozen !== undefined || changeInfo.audible || changeInfo.status === "complete") {
    const row = tabs.get(tabId);
    if (changeInfo.status === "complete" && row && row.waking) row.waking.restart();
    if (changeInfo.discarded && row && row.waking && !row.waking.again) {
      row.waking.again = true; // discarded again before it could start: once more, then giveUpWaking has the last word
      chrome.tabs.reload(tabId).catch(() => {});
    }
    if (changeInfo.discarded || changeInfo.frozen || (row && row.asleep)) markAsleep(tabId);
    else if (changeInfo.discarded === false || changeInfo.frozen === false) requestReport(tabId);
  }
  const entry = tabs.get(tabId);
  if (!entry) return;
  if (changeInfo.status === "loading" && changeInfo.url && changeInfo.url !== entry.url && !entry.waking) {
    // The URL changed. For a full navigation the old page's media is gone, but single-page apps such as
    // YouTube also change the URL while the same video keeps playing, and their content script only
    // reports again when the media state changes. So drop the tab, then ask the page to report afresh:
    // a page that still has media puts it straight back.
    dropTab(tabId);
    tellPage(tabId, { type: "fmc:cmd", cmd: "report" }).catch(() => {});
    return;
  }
  if (changeInfo.audible !== undefined) checkCall(tabId, changeInfo.audible);
  if (entry.asleep || entry.waking) return; // a page being loaded again: its address as title, no icon
  if (changeInfo.title !== undefined || changeInfo.favIconUrl !== undefined || changeInfo.url !== undefined) {
    entry.title = tab.title;
    entry.url = tab.url;
    entry.favIconUrl = tab.favIconUrl;
    sendTab(tabId);
  }
});

// ------------------------------------------------------------------ commands from the widget

const COMMANDS = new Set(["togglePlay", "play", "pause", "setVolume", "setMute", "seek", "next", "previous"]);

function handleCommand(msg) {
  if (!msg || typeof msg !== "object") return;
  if (msg.action === "requestSnapshot") {
    sendSnapshot();
    requestReportsFromAllTabs();
    return;
  }
  if (msg.action === "refresh") {
    refreshAll();
    return;
  }
  if (!COMMANDS.has(msg.action) || typeof msg.tabId !== "number") return;
  runCommand(msg);
}

async function runCommand(msg) {
  await tabsReady;
  const tabId = msg.tabId;
  let entry = tabs.get(tabId);
  if (entry && !entry.waking) await markAsleep(tabId); // the row may be wrong, and a sleeping page does not answer
  entry = tabs.get(tabId);
  if (entry && (entry.asleep || entry.waking || entry.idle || entry.needsTab)) {
    commandAsleep(tabId, entry, msg);
    return;
  }

  const primary = entry && primaryFrame(entry);
  let cmd = msg.action;
  if (cmd === "togglePlay" && primary) {
    // Say which one: a command that arrives late or twice must not undo itself.
    cmd = primary.state.paused ? "play" : "pause";
    if (cmd === "pause") stopClock(primary.state); // for a second press before the page has answered; its report follows
    else primary.state.paused = false;
    primary.state.ts = Date.now();
  }
  const payload = { type: "fmc:cmd", cmd, volume: msg.volume, muted: msg.muted, position: msg.position };
  // "pause" goes to every frame so Pause All really silences the tab.
  const options = cmd === "pause" || !primary ? undefined : { frameId: primary.frameId };

  const result = await deliver(tabId, payload, options);
  if (result === "gone") {
    // No content script (orphaned by an extension update, or the frame changed): put it back and retry.
    try {
      await injectInto(tabId);
      await deliver(tabId, payload, undefined);
    } catch (_) {
      /* scripts cannot run in it */
    }
  } else if (result === "timeout") {
    markAsleep(tabId); // it fell asleep just now, or hangs: then there is nothing to do but wait
  }
}

// ------------------------------------------------------------------ lifecycle

chrome.runtime.onInstalled.addListener(async () => {
  // Inject into tabs that were already open before install/update.
  try {
    const all = await chrome.tabs.query({ url: ["http://*/*", "https://*/*", "file:///*"] });
    for (const t of all) {
      if (t.id === undefined) continue;
      // The page hook first: the content script relies on it for hidden media and site players.
      chrome.scripting
        .executeScript({ target: { tabId: t.id, allFrames: true }, files: ["page-hook.js"], world: "MAIN" })
        .catch(() => {})
        .then(() => chrome.scripting.executeScript({ target: { tabId: t.id, allFrames: true }, files: ["content.js"] }))
        .catch(() => {});
    }
  } catch (_) {
    /* ignore */
  }
  connect();
});

chrome.runtime.onStartup.addListener(connect);

// Wakes the worker periodically so it reconnects after the desktop app starts.
chrome.alarms.create(RECONNECT_ALARM, { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name !== RECONNECT_ALARM) return;
  connect();
  sweepTabs();
});

/** Safety net for missed events: forget closed tabs, mark sleeping ones. */
async function sweepTabs() {
  for (const tabId of [...tabs.keys()]) {
    try {
      const tab = await chrome.tabs.get(tabId);
      const entry = tabs.get(tabId);
      // A frozen page is not asked again and again: the message sent when it froze is still waiting in it.
      if (entry && (entry.asleep ? !isAsleep(tab) || tab.audible : isAsleep(tab))) markAsleep(tabId);
    } catch (_) {
      dropTab(tabId); // no such tab any more
    }
  }
}

setBadge(false);
connect();
