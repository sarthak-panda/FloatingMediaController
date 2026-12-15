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
const WAKE_TIMEOUT_MS = 20000; // a woken tab that has not started by then needs the user to look at it
const WAKE_PROBE_MS = 1000; // how often a waking page is asked to start its media
const HELD_PROBES = 3; // act after this many "the browser holds / blocks my playback" answers

/** @type {WebSocket | null} */
let socket = null;
let backoff = 1000;
let reconnectTimer = 0;
let keepAliveTimer = 0;
let browserName = "Chrome";
const browserReady = detectBrowser().then((name) => (browserName = name));

/**
 * tabId -> { frames: Map<frameId, state>, title, url, favIconUrl, asleep, waking, pending, needsTab }
 * state = { paused, volume, muted, mediaTitle, artist, ts }
 * asleep:  the page is frozen or discarded, so its media cannot play; the row stays, as a sleeping tab.
 * waking:  { intent, timer, probe, held, shownOver, opened } while a sleeping tab is reloaded to carry out a command.
 * pending: level and position changes made while asleep, applied when the tab next wakes.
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
  const asleep = !!entry.asleep || !!entry.waking;
  return {
    tabId,
    frameId: primary.frameId,
    title: s.mediaTitle || cleanTitle(entry.title),
    artist: s.artist || "",
    url: entry.url || "",
    favIconUrl: entry.siteIcon || entry.favIconUrl || null,
    paused: asleep || !!s.paused,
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
  const entry = tabs.get(tabId);
  if (entry && entry.waking) stopWaking(tabId, entry);
  if (tabs.delete(tabId)) sendRemoved(tabId);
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
  if (msg.type === "fmc:asleep") {
    markAsleep(sender.tab.id);
    return;
  }
  if (msg.type === "fmc:wake") {
    onWakeStatus(sender.tab.id, msg.status);
    return;
  }
  if (msg.type !== "fmc:state") return;
  const tabId = sender.tab.id;
  const frameId = sender.frameId || 0;
  const state = msg.state || {};
  let entry = tabs.get(tabId);

  // While a sleeping tab reloads, the old page unloading and the new one starting say "no media":
  // keep the row until the media is back (or the wake times out). Likewise for one waiting to be opened.
  if (!state.hasMedia && entry && (entry.waking || entry.needsTab)) return;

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
  let intent = null;
  if (entry.asleep || entry.waking) {
    // A running page is reporting again: what was kept from before the tab slept is stale.
    entry.frames.clear();
    if (entry.waking) {
      intent = entry.waking.intent;
      stopWaking(tabId, entry);
    } else if (entry.pending) {
      intent = { ...entry.pending, play: undefined }; // woken by the user: only re-apply level changes
    }
    entry.asleep = false;
    entry.waking = null;
    entry.pending = null;
    entry.needsTab = false;
  }
  entry.title = sender.tab.title;
  entry.url = sender.tab.url;
  entry.favIconUrl = sender.tab.favIconUrl;
  entry.frames.set(frameId, { ...state, ts: Date.now() });
  sendTab(tabId);
  refreshSiteIcon(tabId, entry);
  if (intent) {
    // Carry out what the user asked for while the tab was asleep, in the frame that has the media now.
    chrome.tabs.sendMessage(tabId, { type: "fmc:cmd", cmd: "restore", ...intent }, { frameId }).catch(() => {});
  }
});

// ------------------------------------------------------------------ sleeping tabs

/** Sleeping tabs (discarded, or frozen by Edge/Chrome) have no running page: their media cannot play. */
function isAsleep(tab) {
  return !!(tab && (tab.discarded || tab.frozen));
}

/** Keeps a sleeping tab listed, as paused and asleep, so it can be woken from the widget. */
function markAsleep(tabId) {
  const entry = tabs.get(tabId);
  if (!entry || entry.asleep || entry.waking) return;
  entry.asleep = true;
  sendTab(tabId);
}

/** What a command to a sleeping tab should do once the tab is running again. */
function intentFor(msg, entry) {
  const primary = primaryFrame(entry);
  const last = primary ? primary.state : {};
  const intent = { ...((entry.waking && entry.waking.intent) || entry.pending || {}) };
  switch (msg.action) {
    case "togglePlay":
      intent.play = !(entry.waking && intent.play); // a second toggle while waking cancels the first
      break;
    case "play":
      intent.play = true;
      break;
    case "pause":
      intent.play = false;
      break;
    case "seek":
      intent.position = Number(msg.position);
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
    wake(tabId, entry, intent);
  } else {
    entry.pending = intent;
  }
  sendTab(tabId);
}

/**
 * Gets a sleeping tab running and playing. Browsers hold the playback of a tab that was discarded until it has
 * been on screen, and a reloaded page may wait for a click: so the page is asked to start its media, the tab is
 * shown for a moment if the browser holds it back, and if that fails too the widget is told (needsTab) rather than
 * left "waking". The next Play then opens the tab for the user.
 */
function wake(tabId, entry, intent) {
  const opened = !!entry.needsTab;
  entry.pending = null;
  entry.needsTab = false;
  const waking = { intent, held: 0, shownOver: null, opened };
  entry.waking = waking;
  waking.timer = setTimeout(() => giveUpWaking(tabId, entry, waking), WAKE_TIMEOUT_MS);
  waking.probe = setInterval(() => {
    if (tabs.get(tabId) !== entry || entry.waking !== waking) clearInterval(waking.probe);
    else if (waking.intent.play) chrome.tabs.sendMessage(tabId, { type: "fmc:cmd", cmd: "wake" }).catch(() => {});
  }, WAKE_PROBE_MS);
  if (opened) {
    chrome.tabs.update(tabId, { active: true })
      .then((tab) => chrome.windows.update(tab.windowId, { focused: true }))
      .catch(() => dropTab(tabId));
  } else {
    chrome.tabs.reload(tabId).catch(() => dropTab(tabId));
  }
}

/** The tab did not start playing: say so, or, if the user already has it in front of them, let it go. */
function giveUpWaking(tabId, entry, waking) {
  if (tabs.get(tabId) !== entry || entry.waking !== waking) return;
  if (waking.opened) {
    dropTab(tabId); // it has no media: don't leave a ghost
    return;
  }
  stopWaking(tabId, entry);
  entry.waking = null;
  entry.asleep = true;
  entry.needsTab = !!(waking.intent.play || waking.intent.skip);
  entry.pending = { ...waking.intent, play: undefined, skip: undefined };
  sendTab(tabId);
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
async function onWakeStatus(tabId, status) {
  const entry = tabs.get(tabId);
  const waking = entry && entry.waking;
  if (!waking || waking.opened || waking.shownOver !== null || (status !== "held" && status !== "blocked")) return;
  waking.held += 1;
  if (waking.held !== HELD_PROBES) return;
  if (status === "blocked") {
    giveUpWaking(tabId, entry, waking); // autoplay with sound is off for this site: it takes a click in the page
    return;
  }
  const tab = await chrome.tabs.get(tabId).catch(() => null);
  if (!tab || tab.active) return; // already in front of its window: showing it changes nothing
  const [front] = await chrome.tabs.query({ windowId: tab.windowId, active: true }).catch(() => []);
  if (!front || entry.waking !== waking) return;
  waking.shownOver = front.id;
  chrome.tabs.update(tabId, { active: true }).catch(() => {});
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
    chrome.tabs.sendMessage(tabId, payload, options).then(() => finish("ok"), () => finish("gone"));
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
  tabs.set(addedTabId, entry);
  entry.asleep = true;
  sendTab(addedTabId);
});

chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  if (changeInfo.discarded === true || changeInfo.frozen === true) {
    markAsleep(tabId);
    return;
  }
  if (changeInfo.discarded === false || changeInfo.frozen === false) {
    // Woke up: let the page report whatever it is playing now.
    chrome.tabs.sendMessage(tabId, { type: "fmc:cmd", cmd: "report" }).catch(() => {});
  }
  const entry = tabs.get(tabId);
  if (!entry) return;
  if (changeInfo.status === "loading" && changeInfo.url && changeInfo.url !== entry.url && !entry.waking) {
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
  if (msg.action === "refresh") {
    refreshAll();
    return;
  }
  if (!COMMANDS.has(msg.action) || typeof msg.tabId !== "number") return;
  runCommand(msg);
}

async function runCommand(msg) {
  const tabId = msg.tabId;
  const entry = tabs.get(tabId);
  if (entry && (entry.asleep || entry.waking)) {
    commandAsleep(tabId, entry, msg);
    return;
  }
  if (entry) {
    // The browser may have put the tab to sleep without telling us (no event, or a missed one).
    const tab = await chrome.tabs.get(tabId).catch(() => null);
    if (!tab) {
      dropTab(tabId);
      return;
    }
    if (isAsleep(tab)) {
      entry.asleep = true;
      commandAsleep(tabId, entry, msg);
      return;
    }
  }

  const payload = { type: "fmc:cmd", cmd: msg.action, volume: msg.volume, muted: msg.muted, position: msg.position };
  const primary = entry && primaryFrame(entry);
  // "pause" goes to every frame so Pause All really silences the tab.
  const options = msg.action === "pause" || !primary ? undefined : { frameId: primary.frameId };

  let result = await deliver(tabId, payload, options);
  if (result === "gone") {
    // No content script (orphaned by an extension update, or the frame changed): put it back and retry.
    try {
      await injectInto(tabId);
      result = await deliver(tabId, payload, undefined);
    } catch (_) {
      result = "timeout"; // scripts cannot run in it: treat it like a sleeping page
    }
  }
  if (result !== "ok" && entry && tabs.get(tabId) === entry && !entry.asleep && !entry.waking) {
    // The page did not answer: it is frozen or otherwise not running. Treat it as asleep and wake it.
    entry.asleep = true;
    commandAsleep(tabId, entry, msg);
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
      if (isAsleep(tab)) markAsleep(tabId);
    } catch (_) {
      dropTab(tabId); // no such tab any more
    }
  }
}

setBadge(false);
connect();
