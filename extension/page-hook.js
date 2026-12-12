// Floating Media Controller Bridge — page-world hook (runs in every frame, in the page's own JS world).
//
// The content script lives in an isolated world and only sees media that is reachable from the document. This
// small hook closes the gaps it cannot see by itself, and talks to it only through DOM events:
//   * media that is never attached to the page (`new Audio(url).play()`) and media inside closed shadow roots
//     announce themselves when they start playing;
//   * sites whose player owns the volume (YouTube) are driven through the player's own API, so the site's
//     state, saved volume and UI stay in step instead of fighting the widget.
// It never reads page data and never sends anything off the page.
(() => {
  "use strict";
  const FLAG = "__fmcPageHook";
  if (window[FLAG]) return;
  Object.defineProperty(window, FLAG, { value: true });

  const ANNOUNCE = "__fmc_media"; // composed event: target is the (outermost) shadow host
  const ANNOUNCE_DETACHED = "__fmc_media_detached"; // relatedTarget is the detached element
  const CLOSED_ROOT = "__fmc_closed_root"; // relatedTarget is the host (retargeted to the outermost one)
  const COMMAND = "__fmc_page_cmd"; // content script -> page: detail is a JSON string
  const ADAPTER_ATTR = "data-fmc-adapter"; // page -> content script: active site adapter and its state

  // ------------------------------------------------------------ hidden media discovery

  function announce(el) {
    try {
      const root = el.getRootNode();
      if (root instanceof ShadowRoot) {
        // Crosses every shadow boundary; at document level the target is retargeted to the outermost host,
        // whose (open or closed) shadow root the content script can open with its extension-only API.
        el.dispatchEvent(new CustomEvent(ANNOUNCE, { bubbles: true, composed: true }));
      } else if (!el.isConnected) {
        document.dispatchEvent(new MouseEvent(ANNOUNCE_DETACHED, { relatedTarget: el }));
      }
    } catch (_) {
      /* never break the page */
    }
  }

  const proto = HTMLMediaElement.prototype;
  const originalPlay = proto.play;
  // Keep the native function's name, length and toString so sites that sniff it see no difference.
  const patchedPlay = {
    play() {
      announce(this);
      return originalPlay.apply(this, arguments);
    },
  }.play;
  try {
    Object.defineProperty(patchedPlay, "toString", { value: () => originalPlay.toString() });
    Object.defineProperty(proto, "play", { ...Object.getOwnPropertyDescriptor(proto, "play"), value: patchedPlay });
  } catch (_) {
    /* a frozen prototype: fall back to discovery through the document only */
  }

  // Media that starts by itself (autoplay) inside a closed shadow root never calls play() from script.
  const originalAttachShadow = Element.prototype.attachShadow;
  const patchedAttachShadow = {
    attachShadow(init) {
      const root = originalAttachShadow.apply(this, arguments);
      try {
        if (init && init.mode === "closed") {
          root.addEventListener("play", (e) => announce(e.target), true);
          // Tell the content script where this root lives, so its scans need not probe every element.
          document.dispatchEvent(new MouseEvent(CLOSED_ROOT, { relatedTarget: this }));
        }
      } catch (_) {
        /* ignore */
      }
      return root;
    },
  }.attachShadow;
  try {
    Object.defineProperty(patchedAttachShadow, "toString", { value: () => originalAttachShadow.toString() });
    Object.defineProperty(Element.prototype, "attachShadow", {
      ...Object.getOwnPropertyDescriptor(Element.prototype, "attachShadow"),
      value: patchedAttachShadow,
    });
  } catch (_) {
    /* ignore */
  }

  // ------------------------------------------------------------ previous / next through Media Session

  // Sites register what the keyboard's media keys should do (navigator.mediaSession). Remember the previous/next
  // handlers so the widget's buttons can use them on any site, without knowing its page layout.
  const SKIP_ATTR = "data-fmc-skip"; // page -> content script: which of "previous,next" the site handles
  const skipHandlers = { previoustrack: null, nexttrack: null };

  function publishSkip() {
    const root = document.documentElement;
    if (!root) return;
    const can = [skipHandlers.previoustrack && "previous", skipHandlers.nexttrack && "next"].filter(Boolean).join(",");
    if (can) root.setAttribute(SKIP_ATTR, can);
    else root.removeAttribute(SKIP_ATTR);
  }

  try {
    const sessionProto = MediaSession.prototype;
    const originalSetHandler = sessionProto.setActionHandler;
    const patchedSetHandler = {
      setActionHandler(action, handler) {
        const result = originalSetHandler.apply(this, arguments); // throws for unknown actions, as before
        if (action === "previoustrack" || action === "nexttrack") {
          skipHandlers[action] = typeof handler === "function" ? handler : null;
          publishSkip();
        }
        return result;
      },
    }.setActionHandler;
    Object.defineProperty(patchedSetHandler, "toString", { value: () => originalSetHandler.toString() });
    Object.defineProperty(sessionProto, "setActionHandler", {
      ...Object.getOwnPropertyDescriptor(sessionProto, "setActionHandler"),
      value: patchedSetHandler,
    });
  } catch (_) {
    /* no Media Session in this browser */
  }

  document.addEventListener(COMMAND, (event) => {
    try {
      const cmd = JSON.parse(event.detail);
      if (cmd.cmd !== "skip") return;
      const action = cmd.which === "previous" ? "previoustrack" : "nexttrack";
      const handler = skipHandlers[action];
      if (handler) handler({ action });
    } catch (_) {
      /* the site's own handler failed */
    }
  });

  // ------------------------------------------------------------ site adapters

  /** YouTube (www, m., music.): the movie player keeps its own volume and re-applies it to every new video. */
  const youtube = {
    name: "youtube",
    matches: () => /(^|\.)youtube(-nocookie)?\.com$/.test(location.hostname),
    player() {
      // A page can hold several players: after moving from a video to Shorts, the old one stays, hidden and
      // paused. Use the one that is playing, else the one on screen. Muted hover previews come last.
      const players = [...document.querySelectorAll(".html5-video-player")].filter(
        (p) => typeof p.setVolume === "function" && typeof p.getVolume === "function",
      );
      const main = document.getElementById("movie_player");
      players.sort((a, b) => (b === main) - (a === main) || /preview/.test(a.id) - /preview/.test(b.id));
      const playing = (p) => [...p.querySelectorAll("video")].some((v) => !v.paused);
      const shown = (p) => p.offsetParent !== null;
      return players.find((p) => shown(p) && playing(p)) || players.find(playing) || players.find(shown) || players[0] || null;
    },
    read(p) {
      return { volume: p.getVolume() / 100, muted: !!p.isMuted() };
    },
    setVolume(p, value) {
      p.setVolume(Math.round(value * 100));
      if (value > 0 && p.isMuted()) p.unMute();
    },
    setMute(p, muted) {
      if (muted) p.mute();
      else p.unMute();
    },
  };

  const adapters = [youtube];
  const adapter = adapters.find((a) => a.matches()) || null;
  if (!adapter) return;

  /** Publishes the player's own volume (not the element's, which YouTube scales for loudness). */
  function publish() {
    const p = adapter.player();
    if (!p) {
      document.documentElement && document.documentElement.removeAttribute(ADAPTER_ATTR);
      return;
    }
    try {
      const state = adapter.read(p);
      document.documentElement.setAttribute(
        ADAPTER_ATTR,
        JSON.stringify({ name: adapter.name, volume: Math.round(state.volume * 1000) / 1000, muted: state.muted }),
      );
    } catch (_) {
      /* player not ready */
    }
  }

  document.addEventListener("volumechange", publish, true);
  document.addEventListener("loadedmetadata", publish, true);
  document.addEventListener("play", publish, true);

  document.addEventListener(COMMAND, (event) => {
    let cmd;
    try {
      cmd = JSON.parse(event.detail);
    } catch (_) {
      return;
    }
    const p = adapter.player();
    if (!p) return;
    try {
      if (cmd.cmd === "setVolume" && Number.isFinite(cmd.volume)) adapter.setVolume(p, Math.min(1, Math.max(0, cmd.volume)));
      else if (cmd.cmd === "setMute") adapter.setMute(p, !!cmd.muted);
    } catch (_) {
      /* player API changed: the content script falls back on its own */
    }
    publish();
  });
})();
