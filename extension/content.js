// Floating Media Controller Bridge — content script (runs in every frame).
// Tracks HTML5 <video>/<audio> elements, reports the "primary" one to the
// service worker, and executes play/pause/volume/mute commands on it.
(() => {
  "use strict";
  // After the extension is reloaded or updated, the copy injected earlier is orphaned (it can no longer reach
  // the service worker) but may share this isolated world. A plain "already installed" flag would then block
  // the fresh copy forever, so every tab that was open before the reload would go silent. Take over instead.
  // The old copy hands over the media it knew about: detached media (`new Audio()`) cannot be found again by
  // scanning the page.
  let inherited = [];
  if (typeof window.__fmcBridgeShutdown === "function") {
    try {
      inherited = window.__fmcBridgeShutdown() || [];
    } catch (_) {
      /* orphaned copy */
    }
  }

  const MEDIA_EVENTS = [
    "play", "playing", "pause", "volumechange", "ended", "emptied", "loadedmetadata",
    "seeked", "durationchange", "ratechange",
  ];
  const tracked = new Set();
  const touched = new WeakSet(); // elements the user controlled through the widget
  const SHORT_S = 20; // a sound shorter than this is a message sound (see isPassingSound)
  const SHORT_LOOP_S = 60;
  const PASSING_S = 2.5;
  const loopingSince = new WeakMap(); // element that loops -> when it was first seen to get anywhere
  const watched = new WeakSet(); // elements whose progress is being followed (see followShort)
  const started = new WeakSet(); // elements that really started (see onMediaEvent), even if paused at once
  const gains = new WeakMap(); // element -> GainNode (Web Audio fallback)
  let primary = null;
  let reportTimer = 0;
  let lastReport = "";
  let lastSkip = ""; // previous/next availability in the last report; empty while no media is reported
  let lastCall = false; // was there a call at the last report?
  let lastHeard; // …and could it be heard (Firefox)?
  let alive = true;

  const PAGE = Math.random().toString(36).slice(2); // this load of the page
  const numbers = new WeakMap(); // element -> number, to know it again
  let lastNumber = 0;
  let want = null; // what the widget's row for this tab is about, if the tab slept (see matchOf)
  let hushUntil = 0; // while the tab is being woken, other media the page starts is paused
  let woken = null; // the element that was woken
  let later = null; // { position, duration, until }: where to go on once the media of that length starts

  // ---------------------------------------------------------------- discovery

  // Events of media the document cannot see (detached, or inside a closed shadow root) are heard on the
  // element or the root itself; these remember where listeners are already attached.
  const listenedElements = new WeakSet();
  const listenedRoots = new WeakSet();
  const handledEvents = new WeakSet();
  const detached = []; // detached elements kept alive while they may still be controlled (bounded)
  const MAX_DETACHED = 16;

  function track(el) {
    if (!(el instanceof HTMLMediaElement)) return;
    tracked.add(el);
    if (!el.paused) followShort(el); // also when found while it plays: "playing" may have come and gone
    if (!el.isConnected && !detached.includes(el)) {
      detached.push(el);
      if (detached.length > MAX_DETACHED) {
        const drop = detached.findIndex((d) => d.paused && d !== primary);
        const [old] = detached.splice(drop >= 0 ? drop : 0, 1);
        tracked.delete(old);
      }
    }
    if (!el.isConnected || !(el.getRootNode() instanceof Document)) {
      if (listenedElements.has(el)) return;
      listenedElements.add(el);
      MEDIA_EVENTS.forEach((type) => el.addEventListener(type, onMediaEvent));
    }
  }

  /** Any element's shadow root, open or closed (extension-only APIs; null when it has none). */
  function shadowOf(node) {
    try {
      if (typeof chrome !== "undefined" && chrome.dom && chrome.dom.openOrClosedShadowRoot) {
        return chrome.dom.openOrClosedShadowRoot(node) || null;
      }
      if ("openOrClosedShadowRoot" in node) return node.openOrClosedShadowRoot || null; // Firefox
    } catch (_) {
      /* not an element */
    }
    return node.shadowRoot || null;
  }

  function listenOnRoot(root) {
    if (listenedRoots.has(root)) return;
    listenedRoots.add(root);
    MEDIA_EVENTS.forEach((type) => root.addEventListener(type, onMediaEvent, true));
  }

  // Hosts of closed shadow roots, as announced by the page hook (weakly held: hosts come and go).
  let closedHosts = [];

  function scanShadow(shadow) {
    listenOnRoot(shadow);
    scan(shadow);
  }

  function scan(root) {
    try {
      root.querySelectorAll("video, audio").forEach(track);
      // Shadow roots of custom players: media events stop at a shadow boundary, so listen there. In the
      // document only open roots are visible directly; closed ones come from the page hook's list. Inside a
      // shadow tree (small) every element is probed, which also finds closed roots nested in closed roots.
      const inShadow = root !== document;
      root.querySelectorAll("*").forEach((node) => {
        const shadow = inShadow ? shadowOf(node) : node.shadowRoot;
        if (shadow) scanShadow(shadow);
      });
      if (!inShadow) {
        closedHosts = closedHosts.filter((ref) => {
          const host = ref.deref();
          if (!host) return false;
          const shadow = shadowOf(host);
          if (shadow) scanShadow(shadow);
          return true;
        });
      }
    } catch (_) {
      /* ignore */
    }
  }

  function onClosedRoot(event) {
    const host = event.relatedTarget;
    if (!host || closedHosts.length > 2000) return;
    closedHosts.push(new WeakRef(host));
    const shadow = shadowOf(host);
    if (shadow) listenOnRoot(shadow); // its media may not exist yet; listening on the root is enough
  }

  /** The page hook announced media playing somewhere the document cannot see. */
  function onAnnounce(event) {
    if (event.type === "__fmc_media_detached") {
      if (event.relatedTarget instanceof HTMLMediaElement) {
        track(event.relatedTarget);
        scheduleReport();
      }
      return;
    }
    const host = event.target;
    const shadow = host && shadowOf(host);
    if (shadow) {
      listenOnRoot(shadow);
      scan(shadow);
      scheduleReport();
    }
  }

  /** Has this element actually been used as media (not a silent decorative loop)? */
  function isCandidate(el) {
    if (!el.isConnected && el.paused && !detached.includes(el)) return false;
    // An element paused right after it started (feed players autoplay and pause as you scroll) may not have
    // played a single frame yet; it is still media the user can resume.
    // A background tab restored at startup calls play(), but the browser holds playback until the tab is
    // shown: such an element is "not paused" yet has no data and makes no sound, so it is not media yet.
    const hasPlayed =
      (el.played && el.played.length > 0) || started.has(el) || (!el.paused && el.readyState >= HTMLMediaElement.HAVE_CURRENT_DATA);
    if (!hasPlayed) return false;
    if (el.muted && el.loop && !touched.has(el)) return false; // background hero videos
    if (el.tagName === "VIDEO" && el.videoWidth > 0 && el.videoWidth < 32) return false; // pixel trackers
    if (isCallAudio(el)) return isLiveCall(el);
    return !isPassingSound(el);
  }

  /** Is there something to hear in this stream? Pages leave the player of a call that is over as it is. */
  function isLiveCall(el) {
    if (el.paused || el.ended || (el.muted && !touched.has(el))) return false; // muted by the page: your own camera
    return el.srcObject.getAudioTracks().some((t) => t.readyState === "live");
  }

  // Chrome and Edge say whether a tab can be heard. Firefox does too, but leaves out calls: there, listen to the stream.
  const LISTEN = /\bFirefox\//.test(navigator.userAgent);
  const meters = new Map(); // element -> { stream, ctx, analyser, data, since, heard }

  /** Was there anything to hear in this call in the last seconds? Undefined where the browser can tell (or not yet known). */
  function hears(el) {
    if (!LISTEN) return undefined;
    let m = meters.get(el);
    if (m && m.stream !== el.srcObject) {
      closeMeter(el);
      m = null;
    }
    if (!m) {
      m = { stream: el.srcObject, since: Date.now(), heard: 0 };
      meters.set(el, m);
      try {
        m.ctx = new AudioContext();
        m.analyser = m.ctx.createAnalyser();
        m.analyser.fftSize = 32768; // most of a second
        m.data = new Float32Array(m.analyser.fftSize);
        m.ctx.createMediaStreamSource(m.stream).connect(m.analyser); // and no further: it is not played twice
        m.ctx.resume().catch(() => {});
      } catch (_) {
        m.analyser = null;
      }
    }
    if (!m.analyser || m.ctx.state !== "running") return Date.now() - m.since > 3000; // cannot listen: believe the call
    m.analyser.getFloatTimeDomainData(m.data);
    if (m.data.some((v) => Math.abs(v) > 0.0005)) m.heard = Date.now();
    return Date.now() - m.heard < 4000;
  }

  function closeMeter(el) {
    const m = meters.get(el);
    meters.delete(el);
    if (m && m.ctx) m.ctx.close().catch(() => {});
  }

  /**
   * Message sounds and ringtones: nothing anyone would want to play again. They are not listed once they stop, and while
   * they play only if they go on for a moment (a phone that rings). What was controlled from the widget stays.
   */
  function isPassingSound(el) {
    if (!(el instanceof HTMLAudioElement) || el.controls || touched.has(el) || want) return false;
    const md = navigator.mediaSession && navigator.mediaSession.metadata;
    if (md && md.title) return false;
    // No length: nothing is loaded (any more), or it is a live stream, which counts for as long as it has played.
    const length = Number.isFinite(el.duration) ? el.duration : el.duration === Infinity ? el.currentTime : 0;
    if (length >= (el.loop ? SHORT_LOOP_S : SHORT_S)) return false;
    return el.paused || el.ended || !wentOn(el);
  }

  /**
   * Has this sound gone on for a moment? What counts is how far it got: a sound output can take seconds to open
   * (Bluetooth, a busy machine), and all that time the page is told that it is "playing".
   */
  function wentOn(el) {
    if (!el.loop) return el.currentTime >= PASSING_S;
    return Date.now() - (loopingSince.get(el) ?? Date.now()) >= PASSING_S * 1000; // its position starts over and over
  }

  /** Reports a short sound once it has gone on for long enough. */
  function followShort(el) {
    if (watched.has(el)) return;
    watched.add(el);
    const from = el.currentTime;
    const stop = () => {
      watched.delete(el);
      el.removeEventListener("timeupdate", onProgress);
    };
    const onProgress = () => {
      if (el.paused) return stop();
      if (el.currentTime !== from && !loopingSince.has(el)) loopingSince.set(el, Date.now());
      if (!wentOn(el)) return;
      stop();
      scheduleReport();
    };
    el.addEventListener("timeupdate", onProgress);
  }

  function pickPrimary() {
    for (const el of tracked) {
      // Detached media stays controllable (the page may still hold it, e.g. `new Audio()`), until it ends.
      if (!el.isConnected && el.paused && (!detached.includes(el) || el.ended)) {
        tracked.delete(el);
        const i = detached.indexOf(el);
        if (i >= 0) detached.splice(i, 1);
      }
    }
    const candidates = [...tracked].filter(isCandidate);
    const playing = candidates.filter((el) => !el.paused);
    if (primary && candidates.includes(primary) && (!primary.paused || playing.length === 0)) return primary;
    primary = playing[0] || candidates[candidates.length - 1] || null;
    return primary;
  }

  // ---------------------------------------------------------------- knowing media again after a reload

  function idOf(el) {
    if (!numbers.has(el)) numbers.set(el, ++lastNumber);
    const bare = (url) => {
      if (!url) return null;
      try {
        const u = new URL(url, location.href);
        return u.protocol === "https:" || u.protocol === "http:" ? u.origin + u.pathname : null; // queries hold tokens
      } catch (_) {
        return null;
      }
    };
    return {
      page: PAGE,
      number: numbers.get(el),
      top: window === window.top,
      src: bare(el.currentSrc || el.src),
      poster: el instanceof HTMLVideoElement ? bare(el.poster) : null,
      video: el.closest(".html5-video-player") ? youtubeVideoId() : null,
      duration: Number.isFinite(el.duration) && el.duration > 0 ? el.duration : null,
    };
  }

  /**
   * Is this what played before the tab slept? A feed (X, Reddit) shows other posts after a reload, and starting one of
   * those would play something nobody asked for, in a place nobody can find.
   * "here": the same element of the same page. "same" / "other": as far as can be told, yes / no. "unknown": another
   * length or address, or nothing to compare. That is fine where there is only one player (it may begin with an advert),
   * but among several it means "other".
   */
  function matchOf(el) {
    if (!want) return "unknown";
    const id = idOf(el);
    if (want.page === id.page && want.number === id.number) return "here";
    if (want.top !== id.top) return "other";
    if (want.video && id.video) return want.video === id.video ? "same" : "other";
    const both = (key) => !!want[key] && !!id[key];
    const equal = (key) => both(key) && want[key] === id[key];
    const lengths = both("duration") ? Math.abs(want.duration - id.duration) < 0.5 : null;
    if (both("poster") && !equal("poster")) return "other";
    if (lengths) return "same";
    if (lengths === null && (equal("src") || equal("poster"))) return "same";
    return players().length > 1 ? "other" : "unknown";
  }

  /** The media elements that could be started. */
  function players() {
    return [...tracked].filter((el) =>
      (el.isConnected || detached.includes(el)) && !(el.muted && el.loop && !touched.has(el)) &&
      (el.currentSrc || el.src || el.srcObject || el.querySelector("source")));
  }

  // ---------------------------------------------------------------- reporting

  /** An image URL the widget can load itself (http/https, or a small inline raster image). */
  function loadableImage(url) {
    if (!url) return null;
    try {
      const abs = new URL(url, location.href);
      if (abs.protocol === "https:" || abs.protocol === "http:") return abs.href.length <= 2048 ? abs.href : null;
      if (abs.protocol === "data:" && /^data:image\/(png|jpe?g|webp|gif|bmp)/i.test(abs.href) && abs.href.length <= 400000) return abs.href;
    } catch (_) {
      /* ignore */
    }
    return null;
  }

  function youtubeVideoId() {
    if (!/(^|\.)youtube(-nocookie)?\.com$/.test(location.hostname)) return null;
    const v = new URLSearchParams(location.search).get("v");
    if (v && /^[\w-]{6,20}$/.test(v)) return v;
    const m = /^\/(shorts|embed|live)\/([\w-]{6,20})/.exec(location.pathname);
    return m ? m[2] : null;
  }

  /**
   * Album art / video thumbnail: the page's Media Session artwork (the largest it offers), else the video's
   * poster, else, on YouTube, the video's own thumbnail.
   */
  function artworkOf(el) {
    try {
      const md = navigator.mediaSession && navigator.mediaSession.metadata;
      const list = md && md.artwork ? Array.from(md.artwork) : [];
      let best = null;
      let bestSize = -1;
      for (const art of list) {
        const size = Math.max(0, ...String(art.sizes || "").split(/\s+/).map((s) => parseInt(s, 10) || 0));
        const url = loadableImage(art.src);
        if (url && size >= bestSize) {
          best = url;
          bestSize = size;
        }
      }
      if (best) return best;
    } catch (_) {
      /* ignore */
    }
    if (el instanceof HTMLVideoElement && el.poster) {
      const poster = loadableImage(el.poster);
      if (poster) return poster;
    }
    const yt = youtubeVideoId();
    return yt ? `https://i.ytimg.com/vi/${yt}/mqdefault.jpg` : null;
  }

  /** Call / meeting audio: a live WebRTC stream played through a media element (Google Meet, Teams on the web…). */
  function isCallAudio(el) {
    try {
      return typeof MediaStream !== "undefined" && el.srcObject instanceof MediaStream;
    } catch (_) {
      return false;
    }
  }

  function stateOf(el) {
    if (!el) return { hasMedia: false };
    let mediaTitle = "";
    let artist = "";
    try {
      const md = navigator.mediaSession && navigator.mediaSession.metadata;
      if (md) {
        mediaTitle = md.title || "";
        artist = md.artist || "";
      }
    } catch (_) {
      /* ignore */
    }
    const level = levelOf(el);
    const call = isCallAudio(el);
    if (call) lastHeard = hears(el);
    const duration = Number.isFinite(el.duration) && el.duration > 0 ? Math.round(el.duration * 10) / 10 : null;
    return {
      hasMedia: true,
      paused: el.paused,
      volume: Math.round(level.volume * 1000) / 1000,
      muted: level.muted,
      mediaTitle,
      artist,
      // The widget extrapolates the position while playing, so it is only re-sent on media events.
      position: Math.round((el.currentTime || 0) * 10) / 10,
      duration,
      canPrevious: canSkip("previous"),
      canNext: canSkip("next"),
      artwork: artworkOf(el),
      kind: call ? "call" : "media",
      audible: call ? lastHeard : undefined,
      id: idOf(el),
    };
  }

  /** Tells the background what the page's media does. "woke": the media it asked for with "wake" is this one. */
  function report(force, woke = null) {
    if (!alive) return;
    const el = woke || pickPrimary();
    const state = stateOf(el);
    const serialized = JSON.stringify(state);
    if (!force && serialized === lastReport) return;
    lastReport = serialized;
    lastSkip = state.hasMedia ? `${state.canPrevious}|${state.canNext}` : "";
    lastCall = [...tracked].some((e) => isCallAudio(e) && isCandidate(e));
    try {
      const p = chrome.runtime.sendMessage({ type: "fmc:state", state, woke: !!woke, match: el && want ? matchOf(el) : undefined });
      if (p && p.catch) p.catch(() => {});
    } catch (_) {
      // Extension was reloaded/removed: this script is orphaned.
      shutdown();
    }
  }

  // Players enable and disable their previous/next buttons without any media event (YouTube enables "previous"
  // a few seconds into a playlist's first track), so look again now and then while media is listed.
  const skipTimer = setInterval(() => {
    if (!alive) return;
    // Nothing is fired when the other side joins or leaves a call that the page's player is already connected to.
    const call = [...tracked].find((el) => isCallAudio(el) && isCandidate(el));
    if (!!call !== lastCall || (call && hears(call) !== lastHeard)) scheduleReport();
    for (const el of [...meters.keys()]) if (el !== call) closeMeter(el);
    if (!lastSkip) return;
    if (`${canSkip("previous")}|${canSkip("next")}` !== lastSkip) scheduleReport();
  }, 1500);

  function scheduleReport() {
    if (reportTimer) return;
    reportTimer = setTimeout(() => {
      reportTimer = 0;
      report(false);
    }, 60);
  }

  function onMediaEvent(event) {
    // Connected media can be heard both on the document and on its own listeners: handle each event once.
    if (handledEvents.has(event)) return;
    handledEvents.add(event);
    const el = event.target;
    if (!(el instanceof HTMLMediaElement)) return;
    track(el);
    if ((event.type === "play" || event.type === "playing") && Date.now() < hushUntil && matchOf(el) === "other" &&
        !(navigator.userActivation && navigator.userActivation.isActive)) {
      el.pause(); // a feed starts its top post when the tab is shown, and we are the ones showing it
      return;
    }
    if (event.type === "playing" && later && Math.abs(el.duration - later.duration) <= 1) {
      if (Date.now() < later.until && el.currentTime < later.position) el.currentTime = later.position;
      later = null;
    }
    if (event.type === "pause" || event.type === "emptied") loopingSince.delete(el);
    if (event.type === "playing" || (event.type === "play" && document.visibilityState === "visible")) {
      if (!isCallAudio(el) || isCandidate(el)) primary = el;
      started.add(el);
    }
    if (event.type === "loadedmetadata" || event.type === "play" || event.type === "playing") {
      // A preloaded track starts long after it loaded: guard its first seconds too, e.g. against a fade-in to 100%.
      enforceWanted(el, event.type === "playing" && el.currentTime < 2);
      // Site players update their previous/next buttons a moment after a new track starts.
      setTimeout(() => report(false), 1500);
      setTimeout(() => report(false), 4000);
    }
    // Our own writes match the held level, so any mismatch is the page.
    if (event.type === "volumechange" && reassertHold(el)) return;
    if (event.type === "volumechange") onVolumeChange(el);
    scheduleReport();
  }

  // ---------------------------------------------------------------- remembered volume
  // Players such as YouTube re-apply their own saved level whenever a new track loads, which undid the level
  // chosen in the widget. Remember it for this tab (across same-site page loads) and re-apply it per new track.

  const WANTED_KEY = "__fmcWantedVolume";
  const ENFORCE_MS = 4000;
  let wanted = loadWanted(); // { volume?: number, muted?: boolean } | null
  const enforcedSrc = new WeakMap(); // el -> media URL the wanted level was applied to
  const enforceUntil = new WeakMap(); // el -> time until which page changes count as the player's reset
  let lastOwnWrite = 0;
  let levelBeforeMute = 0; // the volume when the widget last muted this page

  function loadWanted() {
    try {
      return JSON.parse(sessionStorage.getItem(WANTED_KEY) || "null");
    } catch (_) {
      return null;
    }
  }

  function saveWanted(change) {
    wanted = { ...(wanted || {}), ...change };
    try {
      sessionStorage.setItem(WANTED_KEY, JSON.stringify(wanted));
    } catch (_) {
      /* storage blocked */
    }
  }

  function applyWanted(el) {
    if (!wanted || !alive) return;
    lastOwnWrite = Date.now();
    const level = levelOf(el);
    if (typeof wanted.volume === "number" && Math.abs(level.volume - wanted.volume) > 0.01) setVolume(el, wanted.volume);
    if (typeof wanted.muted === "boolean" && level.muted !== wanted.muted) setMuted(el, wanted.muted);
  }

  function enforceWanted(el, starting) {
    if (!wanted) return;
    const src = el.currentSrc || el.src || "";
    if (enforcedSrc.get(el) === src && !starting) return;
    enforcedSrc.set(el, src);
    const until = Date.now() + ENFORCE_MS;
    enforceUntil.set(el, until);
    applyWanted(el);
    // Changes right after our own write are skipped (see onVolumeChange), so check once more at the end.
    setTimeout(() => {
      if (enforceUntil.get(el) === until && !gains.has(el)) applyWanted(el);
    }, ENFORCE_MS - 50);
  }

  function onVolumeChange(el) {
    if (!wanted || Date.now() - lastOwnWrite < 150) return;
    // With two players (crossfade, preloading) only the current one speaks for the user: the other is fading out.
    if (primary && el !== primary && !primary.paused) return;
    if (Date.now() < (enforceUntil.get(el) || 0)) {
      setTimeout(() => applyWanted(el), 0); // the player resetting its level for the new track
    } else if (!gains.has(el)) {
      // The user changed it on the page itself. Read it after the page hook has published the player's level.
      setTimeout(() => {
        const level = levelOf(el);
        // Volume 0 while muted from the widget is the player's way of muting, not a level to remember.
        if (level.volume === 0 && wanted && wanted.muted) return;
        saveWanted({ volume: level.volume, muted: level.muted });
      }, 0);
    }
  }

  // ---------------------------------------------------------------- site adapters (see page-hook.js)

  /** The page hook's adapter state for this frame ({ name, volume, muted }), or null. */
  function adapterState() {
    try {
      const raw = document.documentElement && document.documentElement.getAttribute("data-fmc-adapter");
      return raw ? JSON.parse(raw) : null;
    } catch (_) {
      return null;
    }
  }

  function toPage(cmd) {
    document.dispatchEvent(new CustomEvent("__fmc_page_cmd", { detail: JSON.stringify(cmd) }));
  }

  /** The level the user sees: the site player's own (YouTube) or the element's / gain's. */
  function levelOf(el) {
    const site = el.isConnected ? adapterState() : null;
    if (site) return { volume: site.volume, muted: site.muted };
    const gain = gains.get(el);
    return { volume: gain ? gain.gain.value : el.volume, muted: el.muted };
  }

  function setMuted(el, muted) {
    touched.add(el);
    lastOwnWrite = Date.now();
    if (el.isConnected && adapterState()) {
      toPage({ cmd: "setMute", muted });
      return;
    }
    el.muted = muted;
  }

  // ---------------------------------------------------------------- commands

  /**
   * The background got this sleeping tab running to play it. Finds what it was playing and starts that if the page does
   * not, or says what is in the way: "held" (the browser waits until the tab is shown), "blocked" (autoplay policy),
   * "other" (there is media, but not this), "none". "ready": it is there, and is to stay paused.
   */
  function wakeMedia(msg) {
    want = msg.want || null;
    hushUntil = msg.opened ? 0 : Date.now() + 2500; // until the next "wake", with some room
    scan(document);
    const say = (status) => {
      try {
        chrome.runtime.sendMessage({ type: "fmc:wake", status }).catch(() => {});
      } catch (_) {
        /* extension reloaded */
      }
    };
    const area = (el) => (el instanceof HTMLVideoElement ? el.clientWidth * el.clientHeight : 1);
    const usable = players();
    if (!usable.length) {
      say("none");
      return;
    }
    const best = (list) => list.find((e) => !e.paused) || list.sort((a, b) => area(b) - area(a))[0];
    const matching = (kind) => usable.filter((el) => matchOf(el) === kind);
    const el = best(matching("here")) || best(matching("same")) || best(want ? matching("unknown") : usable);
    if (!el) {
      if (!msg.opened) usable.forEach((other) => other.paused || other.pause());
      say("other");
    } else if (isCandidate(el)) {
      woken = el;
      report(true, el);
    } else if (!msg.play) {
      say("ready");
    } else if (!el.paused) {
      say(el.readyState < HTMLMediaElement.HAVE_CURRENT_DATA ? "held" : "none");
    } else {
      // Firefox neither starts nor refuses it while the tab has not been on screen.
      const waiting = setTimeout(() => say("held"), 700);
      const refused = (e) => {
        clearTimeout(waiting);
        say(e && e.name === "NotAllowedError" ? "blocked" : "none");
      };
      try {
        const p = el.play();
        if (p && p.then) p.then(() => clearTimeout(waiting), refused);
      } catch (e) {
        refused(e);
      }
    }
  }

  function safePlay(el) {
    try {
      const p = el.play();
      if (p && p.catch) p.catch(() => {});
    } catch (_) {
      /* autoplay policy */
    }
  }

  function canUseWebAudio(el) {
    const src = el.currentSrc || el.src || "";
    if (!src) return false;
    if (src.startsWith("blob:") || src.startsWith("data:")) return true;
    try {
      if (new URL(src, location.href).origin === location.origin) return true;
    } catch (_) {
      return false;
    }
    return el.crossOrigin !== null; // CORS-enabled media only, otherwise Web Audio outputs silence
  }

  /** Fallback for sites that fight element.volume: route through a GainNode. */
  function attachGain(el, level) {
    if (gains.has(el) || !canUseWebAudio(el)) return;
    let ctx;
    try {
      ctx = new AudioContext();
    } catch (_) {
      return;
    }
    ctx
      .resume()
      .then(() => {
        if (ctx.state !== "running") {
          ctx.close();
          return; // never re-route into a suspended context (would mute the page)
        }
        const source = ctx.createMediaElementSource(el); // throws if the page already did this
        const gain = ctx.createGain();
        gain.gain.value = level;
        source.connect(gain).connect(ctx.destination);
        gains.set(el, gain);
        el.volume = 1;
        scheduleReport();
      })
      .catch(() => {
        try {
          ctx.close();
        } catch (_) {
          /* ignore */
        }
      });
  }

  function setVolume(el, value) {
    const level = Math.min(1, Math.max(0, Number(value)));
    if (!Number.isFinite(level)) return;
    touched.add(el);
    lastOwnWrite = Date.now();
    if (el.isConnected && adapterState()) {
      toPage({ cmd: "setVolume", volume: level }); // the site's player keeps, saves and shows it
      scheduleReport();
      return;
    }
    const gain = gains.get(el);
    if (gain) {
      gain.gain.value = level;
      scheduleReport();
      return;
    }
    el.volume = level;
    setTimeout(() => {
      if (Math.abs(el.volume - level) <= 0.02) return;
      if (canUseWebAudio(el)) attachGain(el, level);
      else hold(el, level); // cross-origin media: Web Audio would output silence, so hold .volume instead
    }, 250);
  }

  // ---------------------------------------------------------------- holding a level against page resets
  // For media Web Audio cannot touch (cross-origin, no CORS), keep putting the chosen level back whenever the
  // page overrides it. Rate-limited: a page that fights back persistently wins, so the two never loop.

  const HOLD_MAX = 6; // re-applies allowed per window
  const HOLD_WINDOW_MS = 3000;
  const holds = new WeakMap(); // el -> { level, count, since }

  function hold(el, level) {
    holds.set(el, { level, count: 0, since: Date.now() });
    lastOwnWrite = Date.now();
    el.volume = level;
  }

  /** Returns true when a page change was undone. */
  function reassertHold(el) {
    const h = holds.get(el);
    if (!h || Math.abs(el.volume - h.level) <= 0.02) return false;
    const now = Date.now();
    if (now - h.since > HOLD_WINDOW_MS) {
      h.since = now;
      h.count = 0;
    }
    if (++h.count > HOLD_MAX) {
      holds.delete(el); // the page insists: stop and show its level
      return false;
    }
    setTimeout(() => {
      lastOwnWrite = Date.now();
      el.volume = h.level;
    }, 0);
    return true;
  }

  /** Any other player's button called "Next", "Next track", "Play the next track…" and so on, by label or tooltip. */
  function labelled(word) {
    return ["aria-label", "title"]
      .flatMap((attr) => [
        `[${attr}='${word}' i]`,
        `[${attr}*='${word} track' i]`,
        `[${attr}*='${word} song' i]`,
        // only at the end: "Next videos" is a carousel arrow
        `[${attr}$='${word} video' i]`,
        `[${attr}$='${word} station' i]`,
        `[${attr}$='${word} episode' i]`,
      ])
      .map((label) => `:is(button, [role='button'])${label}`)
      .join(",");
  }
  const LABELLED = { next: labelled("next"), previous: labelled("previous") };

  // Site players that keep their own playlist: click their buttons so skip behaves like the page's own.
  const SKIP_BUTTONS = {
    next: [
      "#navigation-button-down button", // YouTube Shorts
      ".ytp-next-button", // YouTube
      "ytmusic-player-bar .next-button", // YouTube Music
      "[data-testid='control-button-skip-forward']", // Spotify
      ".skipControl__next", // SoundCloud
    ],
    previous: [
      "#navigation-button-up button",
      ".ytp-prev-button",
      "ytmusic-player-bar .previous-button",
      "[data-testid='control-button-skip-back']",
      ".skipControl__previous",
    ],
  };

  /** Is this player control usable right now? (Used both to click it and to report whether skipping is possible.) */
  function isUsable(button, generic) {
    if (!button || button.disabled || button.getAttribute("aria-disabled") === "true") return false;
    // YouTube keeps the last video's player in the page, hidden, while Shorts is open: not its buttons.
    const player = button.closest(".html5-video-player");
    if (player && player.offsetParent === null) return false;
    // YouTube's skip controls are links and may sit hidden in the layout. The target URL alone doesn't tell:
    // a few seconds into a playlist track "previous" restarts it, so the link is gone but the button works and
    // says aria-disabled="false". Outside a playlist it says "true" (handled above).
    if (button.tagName === "A") return !!button.getAttribute("href") || button.getAttribute("aria-disabled") === "false";
    // Generic label matches must at least be on screen.
    return !generic || button.offsetParent !== null;
  }

  function knownButtonOff(which) {
    return SKIP_BUTTONS[which].some((selector) => {
      const button = document.querySelector(selector);
      const player = button && button.closest(".html5-video-player");
      if (!button || (player && player.offsetParent === null)) return false;
      return button.disabled || button.getAttribute("aria-disabled") === "true";
    });
  }

  function findSkipButton(which, generic) {
    for (const selector of generic ? [LABELLED[which]] : SKIP_BUTTONS[which]) {
      const onScreen = generic || selector.startsWith("#navigation-button");
      for (const button of document.querySelectorAll(selector)) {
        if (isUsable(button, onScreen)) return button;
      }
    }
    return null;
  }

  /** Does the site handle the keyboard's previous/next media keys (see page-hook.js)? */
  function handlesSkipKey(which) {
    if (knownButtonOff(which)) return false; // its own button says "not now", e.g. outside a playlist
    const root = document.documentElement;
    return ((root && root.getAttribute("data-fmc-skip")) || "").split(",").includes(which);
  }

  function canSkip(which) {
    return !!findSkipButton(which) || handlesSkipKey(which) || !!findSkipButton(which, true);
  }

  /**
   * Known players: click their own previous/next control. Any other site: what it does for the media keys, else a
   * button labelled "Next" / "Previous". Without any of these the widget greys the button out.
   */
  function skip(which) {
    const known = findSkipButton(which);
    if (known) known.click();
    else if (handlesSkipKey(which)) toPage({ cmd: "skip", which });
    else {
      const labelled = findSkipButton(which, true);
      if (labelled) labelled.click();
    }
  }

  /**
   * After the background woke this tab (it was asleep), carries out what the user asked for meanwhile:
   * level changes, the place in the media, then play / pause or a skip.
   */
  function restore(el, msg) {
    if (!el) return;
    if (Number.isFinite(Number(msg.volume)) && msg.volume !== null) {
      const volume = Math.min(1, Math.max(0, Number(msg.volume)));
      saveWanted({ volume });
      setVolume(el, volume);
    }
    if (typeof msg.muted === "boolean") {
      saveWanted({ muted: msg.muted });
      setMuted(el, msg.muted);
    }
    const go = () => {
      if (msg.skip === "next" || msg.skip === "previous") {
        // Site players draw their previous/next buttons a moment after the page loads.
        setTimeout(() => {
          skip(msg.skip);
          scheduleReport();
        }, 1500);
        return;
      }
      const at = Number(msg.position);
      if (at > 1 && msg.duration && Math.abs(el.duration - msg.duration) > 1) {
        later = { position: at, duration: msg.duration, until: Date.now() + 180000 }; // an advert before it, most likely
      } else if (msg.position !== null && Number.isFinite(at) && at > 1 && Number.isFinite(el.duration) && at < el.duration - 1 &&
          Math.abs(el.currentTime - at) > 2) {
        el.currentTime = at;
      }
      if (msg.play === true) safePlay(el);
      else if (msg.play === false && !el.paused) el.pause();
      scheduleReport();
    };
    if (el.readyState >= 1) go();
    else el.addEventListener("loadedmetadata", go, { once: true });
  }

  function onCommand(msg, _sender, sendResponse) {
    if (!msg || msg.type !== "fmc:cmd") return;
    // Acknowledge at once: the background treats a page that never answers as asleep and wakes it.
    try {
      if (typeof sendResponse === "function") sendResponse({ ok: true });
    } catch (_) {
      /* ignore */
    }
    if (msg.cmd === "ping") return; // the answer is all it wants
    if (msg.cmd === "report") {
      if (msg.want) want = msg.want;
      scan(document);
      lastReport = "";
      report(true);
      return;
    }

    if (msg.cmd === "wake") {
      wakeMedia(msg);
      return;
    }

    let el = pickPrimary();
    if (!el) {
      scan(document);
      el = pickPrimary();
    }

    switch (msg.cmd) {
      case "togglePlay":
        if (el) touched.add(el);
        if (el) el.paused ? safePlay(el) : el.pause();
        break;
      case "play":
        if (el) touched.add(el);
        if (el) safePlay(el);
        break;
      case "pause":
        if (el) touched.add(el);
        for (const m of tracked) if (!m.paused && !isCallAudio(m)) m.pause();
        break;
      case "setVolume":
        levelBeforeMute = 0; // a level chosen while muted wins over the one before
        if (Number.isFinite(Number(msg.volume))) {
          // Remembered even with no element right now: the next media on this page starts at this level.
          saveWanted({ volume: Math.min(1, Math.max(0, Number(msg.volume))) });
          if (el) {
            enforcedSrc.set(el, el.currentSrc || el.src || "");
            setVolume(el, msg.volume);
          }
        }
        break;
      case "seek":
        later = null;
        if (el && Number.isFinite(Number(msg.position)) && Number.isFinite(el.duration)) {
          el.currentTime = Math.min(Math.max(0, Number(msg.position)), el.duration);
        }
        break;
      case "next":
      case "previous":
        skip(msg.cmd);
        break;
      case "setMute":
        if (el && msg.muted) {
          const level = levelOf(el);
          if (!level.muted && level.volume > 0) levelBeforeMute = level.volume;
        }
        saveWanted({ muted: !!msg.muted });
        if (el) setMuted(el, !!msg.muted);
        if (el && !msg.muted && levelBeforeMute > 0) {
          // Some players (Apple Music) answer a mute by also dropping their volume to 0, and leave it there.
          const back = levelBeforeMute;
          setTimeout(() => {
            if (!alive || levelOf(el).muted || levelOf(el).volume > 0) return;
            saveWanted({ volume: back });
            setVolume(el, back);
          }, 250);
        }
        break;
      case "restore":
        hushUntil = 0;
        restore(woken && (woken.isConnected || detached.includes(woken)) ? woken : el, msg);
        break;
      default:
        return;
    }
    lastReport = ""; // also when nothing changed: the background has assumed that it did
    if (msg.cmd === "play" || msg.cmd === "pause") report(true); // at once: timers of a page in the background are slow
    scheduleReport();
  }

  // ---------------------------------------------------------------- wiring

  function shutdown() {
    if (!alive) return [];
    alive = false;
    clearInterval(skipTimer);
    [...meters.keys()].forEach(closeMeter);
    clearTimeout(reportTimer);
    reportTimer = 0;
    if (window.__fmcBridgeShutdown === shutdown) window.__fmcBridgeShutdown = undefined;
    MEDIA_EVENTS.forEach((type) => document.removeEventListener(type, onMediaEvent, true));
    document.removeEventListener("freeze", onFreeze);
    document.removeEventListener("resume", onResume);
    document.removeEventListener("__fmc_media", onAnnounce, true);
    document.removeEventListener("__fmc_media_detached", onAnnounce, true);
    document.removeEventListener("__fmc_closed_root", onClosedRoot, true);
    try {
      chrome.runtime.onMessage.removeListener(onCommand);
    } catch (_) {
      /* ignore */
    }
    return [...tracked];
  }

  window.__fmcBridgeShutdown = shutdown;
  // For the background, when the browser does not deliver its messages (see tellPage there).
  window.__fmcBridgeCommand = (msg) => {
    if (!alive) return false;
    onCommand(msg);
    return true;
  };

  // Page Lifecycle: the browser is about to freeze this page (Edge sleeping tabs, Chrome's tab freezing).
  // A frozen page runs no script, so it can neither play nor answer commands: say so while we still can.
  function onFreeze() {
    if (!alive || !lastReport || lastReport === JSON.stringify({ hasMedia: false })) return;
    try {
      const p = chrome.runtime.sendMessage({ type: "fmc:asleep" });
      if (p && p.catch) p.catch(() => {});
    } catch (_) {
      /* ignore */
    }
  }

  function onResume() {
    if (!alive) return;
    lastReport = "";
    report(true);
  }

  // Media events don't bubble, but they do pass through the capture phase on document.
  MEDIA_EVENTS.forEach((type) => document.addEventListener(type, onMediaEvent, true));
  document.addEventListener("freeze", onFreeze);
  document.addEventListener("resume", onResume);
  document.addEventListener("__fmc_media", onAnnounce, true);
  document.addEventListener("__fmc_media_detached", onAnnounce, true);
  document.addEventListener("__fmc_closed_root", onClosedRoot, true);
  chrome.runtime.onMessage.addListener(onCommand);

  window.addEventListener("pagehide", () => {
    if (!alive) return;
    if (lastReport && lastReport !== JSON.stringify({ hasMedia: false })) {
      try {
        chrome.runtime.sendMessage({ type: "fmc:state", state: { hasMedia: false } }).catch(() => {});
      } catch (_) {
        /* ignore */
      }
      lastReport = "";
    }
  });

  const initialScan = () => {
    inherited.forEach(track);
    inherited = [];
    scan(document);
    if (pickPrimary()) report(true);
  };
  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", initialScan, { once: true });
  } else {
    initialScan();
  }
})();
