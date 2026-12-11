// Floating Media Controller Bridge — content script (runs in every frame).
// Tracks HTML5 <video>/<audio> elements, reports the "primary" one to the
// service worker, and executes play/pause/volume/mute commands on it.
(() => {
  "use strict";
  // After the extension is reloaded or updated, the copy injected earlier is orphaned (it can no longer reach
  // the service worker) but may share this isolated world. A plain "already installed" flag would then block
  // the fresh copy forever, so every tab that was open before the reload would go silent. Take over instead.
  if (typeof window.__fmcBridgeShutdown === "function") {
    try {
      window.__fmcBridgeShutdown();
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
  const gains = new WeakMap(); // element -> GainNode (Web Audio fallback)
  let primary = null;
  let reportTimer = 0;
  let lastReport = "";
  let alive = true;

  // ---------------------------------------------------------------- discovery

  function track(el) {
    if (el instanceof HTMLMediaElement) tracked.add(el);
  }

  function scan(root) {
    try {
      root.querySelectorAll("video, audio").forEach(track);
      // Open shadow roots (custom players).
      root.querySelectorAll("*").forEach((node) => {
        if (node.shadowRoot) scan(node.shadowRoot);
      });
    } catch (_) {
      /* ignore */
    }
  }

  /** Has this element actually been used as media (not a silent decorative loop)? */
  function isCandidate(el) {
    if (!el.isConnected && el.paused) return false;
    const hasPlayed = !el.paused || (el.played && el.played.length > 0);
    if (!hasPlayed) return false;
    if (el.muted && el.loop && !touched.has(el)) return false; // background hero videos
    if (el.tagName === "VIDEO" && el.videoWidth > 0 && el.videoWidth < 32) return false; // pixel trackers
    return true;
  }

  function pickPrimary() {
    for (const el of tracked) {
      if (!el.isConnected && el.paused) tracked.delete(el);
    }
    const candidates = [...tracked].filter(isCandidate);
    const playing = candidates.filter((el) => !el.paused);
    if (primary && candidates.includes(primary) && (!primary.paused || playing.length === 0)) return primary;
    primary = playing[0] || candidates[candidates.length - 1] || null;
    return primary;
  }

  // ---------------------------------------------------------------- reporting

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
    const gain = gains.get(el);
    const duration = Number.isFinite(el.duration) && el.duration > 0 ? Math.round(el.duration * 10) / 10 : null;
    return {
      hasMedia: true,
      paused: el.paused,
      volume: Math.round((gain ? gain.gain.value : el.volume) * 1000) / 1000,
      muted: el.muted,
      mediaTitle,
      artist,
      // The widget extrapolates the position while playing, so it is only re-sent on media events.
      position: Math.round((el.currentTime || 0) * 10) / 10,
      duration,
    };
  }

  function report(force) {
    if (!alive) return;
    const state = stateOf(pickPrimary());
    const serialized = JSON.stringify(state);
    if (!force && serialized === lastReport) return;
    lastReport = serialized;
    try {
      const p = chrome.runtime.sendMessage({ type: "fmc:state", state });
      if (p && p.catch) p.catch(() => {});
    } catch (_) {
      // Extension was reloaded/removed: this script is orphaned.
      shutdown();
    }
  }

  function scheduleReport() {
    if (reportTimer) return;
    reportTimer = setTimeout(() => {
      reportTimer = 0;
      report(false);
    }, 60);
  }

  function onMediaEvent(event) {
    const el = event.target;
    if (!(el instanceof HTMLMediaElement)) return;
    track(el);
    if (event.type === "play" || event.type === "playing") primary = el;
    scheduleReport();
  }

  // ---------------------------------------------------------------- commands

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
    const gain = gains.get(el);
    if (gain) {
      gain.gain.value = level;
      scheduleReport();
      return;
    }
    el.volume = level;
    setTimeout(() => {
      if (Math.abs(el.volume - level) > 0.02) attachGain(el, level);
    }, 250);
  }

  // Site players that keep their own playlist: click their buttons so skip behaves like the page's own.
  const SKIP_BUTTONS = {
    next: [
      ".ytp-next-button", // YouTube
      "ytmusic-player-bar .next-button", // YouTube Music
      "[data-testid='control-button-skip-forward']", // Spotify
      ".skipControl__next", // SoundCloud
      "[aria-label='Next']",
      "[aria-label='Next track']",
    ],
    previous: [
      ".ytp-prev-button",
      "ytmusic-player-bar .previous-button",
      "[data-testid='control-button-skip-back']",
      ".skipControl__previous",
      "[aria-label='Previous']",
      "[aria-label='Previous track']",
    ],
  };

  function clickSkipButton(which) {
    for (const selector of SKIP_BUTTONS[which]) {
      let button = null;
      try {
        button = document.querySelector(selector);
      } catch (_) {
        continue;
      }
      // Known player buttons may be hidden by the layout yet still work (YouTube keeps the next link in a
      // display:none button); only the generic aria-label matches must be visible to count.
      const generic = selector.startsWith("[aria-label");
      if (button && !button.disabled && button.getAttribute("aria-disabled") !== "true" && (!generic || button.offsetParent !== null)) {
        button.click();
        return true;
      }
    }
    return false;
  }

  function skip(el, which) {
    if (clickSkipButton(which)) return;
    if (!el) return;
    // No playlist controls on the page: restart, or jump to the end (lets autoplay move on).
    if (which === "previous") {
      el.currentTime = 0;
    } else if (Number.isFinite(el.duration) && el.duration > 0) {
      el.currentTime = Math.max(0, el.duration - 0.25);
    }
  }

  function onCommand(msg) {
    if (!msg || msg.type !== "fmc:cmd") return;
    if (msg.cmd === "report") {
      scan(document);
      lastReport = "";
      report(true);
      return;
    }

    let el = pickPrimary();
    if (!el) {
      scan(document);
      el = pickPrimary();
    }

    switch (msg.cmd) {
      case "togglePlay":
        if (el) el.paused ? safePlay(el) : el.pause();
        break;
      case "play":
        if (el) safePlay(el);
        break;
      case "pause":
        for (const m of tracked) if (!m.paused) m.pause();
        break;
      case "setVolume":
        if (el) setVolume(el, msg.volume);
        break;
      case "seek":
        if (el && Number.isFinite(Number(msg.position)) && Number.isFinite(el.duration)) {
          el.currentTime = Math.min(Math.max(0, Number(msg.position)), el.duration);
        }
        break;
      case "next":
      case "previous":
        skip(el, msg.cmd);
        break;
      case "setMute":
        if (el) {
          touched.add(el);
          el.muted = !!msg.muted;
        }
        break;
      default:
        return;
    }
    scheduleReport();
  }

  // ---------------------------------------------------------------- wiring

  function shutdown() {
    if (!alive) return;
    alive = false;
    clearTimeout(reportTimer);
    reportTimer = 0;
    if (window.__fmcBridgeShutdown === shutdown) window.__fmcBridgeShutdown = undefined;
    MEDIA_EVENTS.forEach((type) => document.removeEventListener(type, onMediaEvent, true));
    try {
      chrome.runtime.onMessage.removeListener(onCommand);
    } catch (_) {
      /* ignore */
    }
  }

  window.__fmcBridgeShutdown = shutdown;

  // Media events don't bubble, but they do pass through the capture phase on document.
  MEDIA_EVENTS.forEach((type) => document.addEventListener(type, onMediaEvent, true));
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
    scan(document);
    if (pickPrimary()) report(true);
  };
  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", initialScan, { once: true });
  } else {
    initialScan();
  }
})();
