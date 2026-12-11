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

/** @type {WebSocket | null} */
let socket = null;
let backoff = 1000;
let reconnectTimer = 0;
let keepAliveTimer = 0;
let browserName = "Chrome";
const browserReady = detectBrowser().then((name) => (browserName = name));

/**
 * tabId -> { frames: Map<frameId, state>, title, url, favIconUrl }
 * state = { paused, volume, muted, mediaTitle, artist, ts }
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
  keepAliveTimer = setInterval(() => send({ type: "ping" }), KEEPALIVE_MS);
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

function toWire(tabId, entry) {
  const primary = primaryFrame(entry);
  if (!primary) return null;
  const s = primary.state;
  return {
    tabId,
    frameId: primary.frameId,
    title: s.mediaTitle || cleanTitle(entry.title),
    artist: s.artist || "",
    url: entry.url || "",
    favIconUrl: entry.favIconUrl || null,
    paused: !!s.paused,
    volume: typeof s.volume === "number" ? s.volume : 1,
    muted: !!s.muted,
    position: typeof s.position === "number" ? s.position : 0,
    duration: typeof s.duration === "number" ? s.duration : null,
    canPrevious: !!s.canPrevious,
    canNext: !!s.canNext,
  };
}

function sendTab(tabId) {
  const entry = tabs.get(tabId);
  const tab = entry && toWire(tabId, entry);
  if (tab) send({ type: "tab", tab });
}

function sendRemoved(tabId) {
  send({ type: "tabRemoved", tabId });
}

function sendSnapshot() {
  const list = [];
  for (const [tabId, entry] of tabs) {
    const tab = toWire(tabId, entry);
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
  if (tabs.delete(tabId)) sendRemoved(tabId);
}

// Reports from content scripts (one per frame).
chrome.runtime.onMessage.addListener((msg, sender) => {
  if (!msg || msg.type !== "fmc:state" || !sender.tab || sender.tab.id === undefined) return;
  const tabId = sender.tab.id;
  const frameId = sender.frameId || 0;
  const state = msg.state || {};
  let entry = tabs.get(tabId);

  if (!state.hasMedia) {
    if (entry && entry.frames.delete(frameId)) {
      if (entry.frames.size === 0) dropTab(tabId);
      else sendTab(tabId);
    }
    return;
  }

  if (!entry) {
    entry = { frames: new Map() };
    tabs.set(tabId, entry);
  }
  entry.title = sender.tab.title;
  entry.url = sender.tab.url;
  entry.favIconUrl = sender.tab.favIconUrl;
  entry.frames.set(frameId, { ...state, ts: Date.now() });
  sendTab(tabId);
});

chrome.tabs.onRemoved.addListener((tabId) => dropTab(tabId));

/** Sleeping tabs (discarded, or frozen by Edge/Chrome) have no running page, so their media is gone. */
function isAsleep(tab) {
  return !!(tab && (tab.discarded || tab.frozen));
}

chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  if (changeInfo.discarded === true || changeInfo.frozen === true) {
    dropTab(tabId);
    return;
  }
  if (changeInfo.discarded === false || changeInfo.frozen === false) {
    // Woke up: let the page report whatever it is playing now.
    chrome.tabs.sendMessage(tabId, { type: "fmc:cmd", cmd: "report" }).catch(() => {});
  }
  const entry = tabs.get(tabId);
  if (!entry) return;
  if (changeInfo.status === "loading" && changeInfo.url && changeInfo.url !== entry.url) {
    // The URL changed. For a full navigation the old page's media is gone, but single-page apps such as
    // YouTube also change the URL while the same video keeps playing, and their content script only
    // reports again when the media state changes. So drop the tab, then ask the page to report afresh:
    // a page that still has media puts it straight back.
    dropTab(tabId);
    chrome.tabs.sendMessage(tabId, { type: "fmc:cmd", cmd: "report" }).catch(() => {});
    return;
  }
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
  if (!COMMANDS.has(msg.action) || typeof msg.tabId !== "number") return;

  const payload = { type: "fmc:cmd", cmd: msg.action, volume: msg.volume, muted: msg.muted, position: msg.position };
  const entry = tabs.get(msg.tabId);
  const primary = entry && primaryFrame(entry);

  // "pause" goes to every frame so Pause All really silences the tab.
  const options = msg.action === "pause" || !primary ? undefined : { frameId: primary.frameId };
  chrome.tabs.sendMessage(msg.tabId, payload, options).catch(() => {});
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

/** Safety net for missed events: forget tabs that were closed or have gone to sleep. */
async function sweepTabs() {
  for (const tabId of [...tabs.keys()]) {
    try {
      const tab = await chrome.tabs.get(tabId);
      if (isAsleep(tab)) dropTab(tabId);
    } catch (_) {
      dropTab(tabId); // no such tab any more
    }
  }
}

setBadge(false);
connect();
