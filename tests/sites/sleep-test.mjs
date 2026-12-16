// Checks that a tab the browser put to sleep is shown as what it is, wakes up as itself, and then obeys the widget.
//
//   node tests/sites/sleep-test.mjs                      in Chrome (no internet needed)
//   BROWSER=edge node tests/sites/sleep-test.mjs         in Edge; BROWSER=firefox in Firefox (BROWSER_PATH=… if it is elsewhere)
//   node tests/sites/sleep-test.mjs feed stress          only the tests whose name contains one of these words
//   SEED=7 ROUNDS=60 node tests/sites/sleep-test.mjs stress      a longer or different random run
//   LOG=1                                                everything the extension says, as it happens
//
// Two things are compared: the row the extension sends to the widget, and what the test page itself says its media is doing.
import { sleep, start, within } from "./rig.mjs";

const BROWSER = process.env.BROWSER || "chrome";
// Plenty of time, so that a slow machine is not a failure, only something that never happens.
const SETTLE = 60000; // for the row to agree with the page
const WAKE = 150000; // for a tab to wake up, or for the extension to give up on it

class Failed extends Error {}
const check = (ok, what) => { if (!ok) throw new Failed(what); };

/** What the row says, in one word. */
const shows = (row) => !row ? "nothing" : row.waking ? "waking" : row.needsTab ? "needs tab" : row.asleep ? "asleep" : row.paused ? "paused" : "playing";

const TESTS = {
  async "wake a discarded tab, then pause and play it"(r) {
    const { id, page, visit } = await asleep(r, "player", "discard");
    const was = r.row(id).position;
    await wakes(r, id, page);
    const woken = r.lastSaid(page);
    check(woken.visit !== visit, "a discarded page has to be a new one");
    check(woken.media[0].time >= was - 1, `the place was lost: ${woken.media[0].time} s, was ${was} s`);
    await obeys(r, id, page);
  },

  async "wake a frozen tab without reloading it"(r) {
    if (r.firefox) return "Firefox does not freeze tabs";
    const { id, page, visit } = await asleep(r, "player", "freeze");
    await wakes(r, id, page);
    check(r.lastSaid(page).visit === visit, "the page was reloaded");
    await obeys(r, id, page);
  },

  async "a late sleep signal does not stick to a playing tab"(r) {
    const { id, page, visit } = await listed(r, "player");
    await r.open("other");
    for (let i = 0; i < 3; i++) {
      await r.tabsApi("lateSleepSignal", id);
      await sleep(1500 * i);
      check(await within(SETTLE, () => shows(r.row(id)) === "playing"), `the page plays, the row says ${shows(r.row(id))}`);
    }
    await r.tabsApi("lateSleepSignal", id); // and pressed at once, while the row may still be wrong
    r.send({ action: "pause", tabId: id });
    check(await within(SETTLE, () => !r.playing(page).length && shows(r.row(id)) === "paused"), `pause: the row says ${shows(r.row(id))}, ${r.playing(page).length} playing`);
    await sleep(3000);
    check(r.lastSaid(page)?.visit === visit, "the page was reloaded");
    check(!r.playing(page).length, "it started again by itself");
  },

  async "pause while it is still waking"(r) {
    const { id, page } = await asleep(r, "player", "discard");
    r.send({ action: "togglePlay", tabId: id });
    check(await within(SETTLE, () => shows(r.row(id)) !== "asleep"), "play did nothing");
    r.send({ action: "togglePlay", tabId: id });
    check(await within(WAKE, () => shows(r.row(id)) === "paused" && r.page(page)), `the row says ${shows(r.row(id))}`);
    await sleep(3000);
    check(!r.playing(page).length, "it plays although it was paused again");
    check(shows(r.row(id)) === "paused", `then the row says ${shows(r.row(id))}`);
    await wakes(r, id, page);
    await obeys(r, id, page);
  },

  async "the browser discards it again while it wakes"(r) {
    const tab = await asleep(r, "still", "discard");
    r.send({ action: "togglePlay", tabId: tab.id });
    check(await within(SETTLE, async () => shows(r.row(tab.id)) !== "asleep" && !(await r.tab(tab.id)).discarded), "play did nothing");
    const t = await r.tabsApi("discard", tab.id).catch(() => null), id = t?.id ?? tab.id; // Chrome and Edge: a new id, and asleep again
    const settled = () => r.playing(tab.page).length === 1 ? shows(r.row(id)) === "playing" : shows(r.row(id)) === "asleep";
    check(await within(WAKE, settled), `the row says ${shows(r.row(id))}`);
    if (!r.playing(tab.page).length) await wakes(r, id, tab.page);
    await obeys(r, id, tab.page);
  },

  async "pressing play again and again while it wakes"(r) {
    const { id, page } = await asleep(r, "player", "discard");
    for (let i = 0; i < 7; i++) { r.send({ action: "togglePlay", tabId: id }); await sleep(120); }
    check(await within(WAKE, () => shows(r.row(id)) === "playing" && r.playing(page).length === 1), `seven presses: the row says ${shows(r.row(id))}, ${r.playing(page).length} playing`);
    await obeys(r, id, page);
  },

  async "a page that does not start by itself"(r) {
    const { id, page } = await asleep(r, "still", "discard");
    await wakes(r, id, page);
    await obeys(r, id, page);
  },

  async "sound that is not part of the page"(r) {
    const { id, page } = await asleep(r, "detached", "discard");
    await wakes(r, id, page);
    await obeys(r, id, page);
  },

  async "volume and position set while asleep"(r) {
    const { id, page } = await asleep(r, "player", "discard");
    r.send({ action: "setVolume", tabId: id, volume: 0.4 });
    r.send({ action: "seek", tabId: id, position: 120 });
    check(await within(SETTLE, () => r.row(id)?.volume === 0.4 && r.row(id)?.position === 120), "the row does not show the new level and place");
    check(shows(r.row(id)) === "asleep", "changing the level woke it");
    await wakes(r, id, page);
    check(await within(SETTLE, () => { const m = r.playing(page)[0]; return m && Math.abs(m.volume - 0.4) < 0.02 && m.time >= 119; }), `it has ${JSON.stringify(r.page(page)?.media)}`);
  },

  async "an advert before the video does not lose the place"(r) {
    const { id, page } = await asleep(r, "advert", "discard");
    r.send({ action: "seek", tabId: id, position: 120 });
    r.send({ action: "togglePlay", tabId: id });
    check(await within(WAKE, () => r.playing(page)[0]?.id === "advert"), "the advert did not start");
    const jumped = () => r.playing(page)[0]?.id === "advert" && r.playing(page)[0].time > 5;
    check(!jumped(), "the advert was skipped");
    check(await within(WAKE, () => { const m = r.playing(page)[0]; return m?.id === "song" && m.time >= 119; }), `it has ${JSON.stringify(r.page(page)?.media)}`);
    check(await within(SETTLE, () => shows(r.row(id)) === "playing" && r.row(id).duration === 300), "the row does not show the video");
  },

  async "the browser freezes a tab and later discards it"(r) {
    if (r.firefox) return "Firefox does not freeze tabs";
    const { id: first, page } = await asleep(r, "player", "freeze"); // the usual order of Edge's sleeping tabs
    const id = (await r.tabsApi("discard", first))?.id ?? first;
    check(await within(SETTLE, () => shows(r.row(id)) === "asleep" && r.tabs.size === 1), `the row says ${shows(r.row(id))}, ${r.tabs.size} rows`);
    await wakes(r, id, page);
    // Edge and Chrome go on saying "frozen" about it. The extension looks at all tabs every 30 s.
    await sleep(35000);
    check(r.playing(page).length === 1 && shows(r.row(id)) === "playing", `it plays, the row says ${shows(r.row(id))}`);
    await obeys(r, id, page);
    return `the browser says frozen: ${(await r.tab(id)).frozen}`;
  },

  async "the user opens the sleeping tab"(r) {
    for (const how of ways(r)) {
      const { id, page } = await asleep(r, "player", how);
      await r.show(id);
      // The player starts by itself when its page is loaded again; a page that was only frozen is still paused.
      check(await within(SETTLE, () => r.page(page) && shows(r.row(id)) === (r.playing(page).length ? "playing" : "paused")), `${how}: the row says ${shows(r.row(id))}, ${r.playing(page).length} playing`);
      await r.tabsApi("remove", id);
    }
  },

  async "a tab that sleeps while playing"(r) {
    if (r.firefox) return "Firefox does not freeze tabs";
    const { id, page, visit } = await listed(r, "player");
    await r.open("other");
    await r.freeze(page);
    check(await within(SETTLE, () => shows(r.row(id)) === "asleep"), `frozen: the row says ${shows(r.row(id))}`);
    await r.freeze(page, false);
    check(await within(SETTLE, () => r.page(page) && shows(r.row(id)) === (r.playing(page).length ? "playing" : "paused")), `running again: the row says ${shows(r.row(id))}, ${r.playing(page).length} playing`);
    if (!r.playing(page).length) await wakes(r, id, page);
    await obeys(r, id, page);
    check(r.lastSaid(page).visit === visit, "the page was reloaded");
  },

  async "the tab the user was on comes back"(r) {
    for (const how of ways(r)) {
      const { id, page, other } = await asleep(r, "player", how);
      await wakes(r, id, page);
      check(await within(SETTLE, async () => (await r.tab(other)).active), `${how}: the user was left on the woken tab`);
      await sleep(2000);
      check(r.playing(page).length === 1 && shows(r.row(id)) === "playing", `${how}: it stopped in the background`);
      await r.tabsApi("remove", id);
    }
  },

  async "feed: a frozen post goes on, not another one"(r) {
    if (r.firefox) return "Firefox does not freeze tabs";
    const { id, page, visit, playing } = await asleep(r, "feed", "freeze");
    await wakes(r, id, page);
    check(r.lastSaid(page).visit === visit, "the page was reloaded");
    check(r.playing(page).every((m) => m.id === playing), `${r.playing(page).map((m) => m.id)} plays instead of ${playing}`);
    await obeys(r, id, page);
  },

  async "feed: the post is on another place after a reload"(r) {
    const { id, page, playing } = await asleep(r, "shuffled", "discard");
    const heard = listenTo(r, page);
    await wakes(r, id, page);
    await sleep(3000);
    check([...heard()].every((m) => m === playing), `played ${[...heard()]}, wanted ${playing}`);
    await obeys(r, id, page);
  },

  async "feed: a post that is gone is not replaced by another"(r) {
    const { id, page } = await asleep(r, "feed", "discard");
    r.send({ action: "togglePlay", tabId: id });
    check(await within(WAKE, () => shows(r.row(id)) === "needs tab"), `the row says ${shows(r.row(id))}`);
    await sleep(3000);
    check(!r.playing(page).length, `${r.playing(page).map((m) => m.id)} plays, which nobody asked for`);
    check(shows(r.row(id)) === "needs tab", `then the row says ${shows(r.row(id))}`);
    r.send({ action: "togglePlay", tabId: id }); // the next press shows the tab
    check(await within(SETTLE, async () => (await r.tab(id)).active), "the tab was not opened");
    check(await within(WAKE, () => shows(r.row(id)) === (r.playing(page).length ? "playing" : "nothing")), `opened: the row says ${shows(r.row(id))}, ${r.playing(page).length} playing`);
  },

  async "Firefox blocks sound until the user clicks in the page"(r) {
    if (!r.firefox) return "only Firefox can change this while it runs";
    const { id, page } = await asleep(r, "player", "discard");
    await r.setPref("media.autoplay.default", 1); // what Firefox does unless told otherwise
    for (let i = 0; i < 2; i++) {
      r.send({ action: "togglePlay", tabId: id });
      check(await within(WAKE, () => shows(r.row(id)) === "needs tab"), `round ${i + 1}: the row says ${shows(r.row(id))}`);
      r.send({ action: "togglePlay", tabId: id });
      check(await within(SETTLE, async () => (await r.tab(id)).active), "the tab was not opened");
      check(await within(WAKE, () => shows(r.row(id)) === "paused"), `round ${i + 1}, opened: the row says ${shows(r.row(id))}`);
    }
    await r.setPref("media.autoplay.default", 0); // stands for the click
    await wakes(r, id, page);
    await obeys(r, id, page);
  },

  async "a sleeping tab survives a new connection"(r) {
    const { id, page } = await asleep(r, "player", "discard");
    r.dropConnection();
    check(await within(60000, () => r.connected && shows(r.row(id)) === "asleep"), `the row says ${shows(r.row(id))}`);
    await wakes(r, id, page);
  },

  async "the extension keeps its connection and its sleeping tabs"(r) {
    const { id, page } = await asleep(r, "player", "discard");
    const before = r.connections;
    await sleep(100000); // Firefox stops an idle extension after 30 s
    check(r.connections === before, `it connected ${r.connections - before} more times`);
    check(shows(r.row(id)) === "asleep", `the row says ${shows(r.row(id))}`);
    await wakes(r, id, page);
    await obeys(r, id, page);
  },

  async "stress: random sleeping, waking, pressing and switching"(r) {
    let seed = Number(process.env.SEED) || 1;
    const random = (n) => { seed = (seed * 1103515245 + 12345) & 0x7fffffff; return (seed >> 8) % n; };
    const rounds = Number(process.env.ROUNDS) || 25;
    const pages = ["player?a", "still?b", "detached?c"], rows = [];
    for (const p of pages) rows.push((await listed(r, p)).id);
    const other = await r.open("other");
    const acts = {
      play: (i) => r.send({ action: "play", tabId: rows[i] }),
      pause: (i) => r.send({ action: "pause", tabId: rows[i] }),
      toggle: (i) => r.send({ action: "togglePlay", tabId: rows[i] }),
      discard: async (i) => { if ((await r.tab(rows[i])).active) return; const t = await r.tabsApi("discard", rows[i]).catch(() => null); if (t?.id) rows[i] = t.id; },
      freeze: async (i) => { if (!r.firefox && r.page(pages[i]) && !(await r.tab(rows[i])).active) await r.freeze(pages[i]).catch(() => {}); },
      show: (i) => r.show(rows[i]),
      away: () => r.show(other),
      late: (i) => r.tabsApi("lateSleepSignal", rows[i]),
      drop: () => r.dropConnection(),
    };
    const names = ["play", "pause", "toggle", "toggle", "discard", "freeze", "show", "away", "late", "drop"];
    const agrees = async () => {
      for (const i of pages.keys()) {
        const tab = await r.tab(rows[i]).catch(() => null), says = shows(r.row(rows[i]));
        if (!tab) return `tab ${i} is gone`;
        const running = !!r.page(pages[i]), plays = r.playing(pages[i]).length > 0;
        const right = tab.discarded || !running ? says === "asleep" : plays ? says === "playing" : says === "paused" || says === "needs tab";
        if (!right) return `${pages[i]} is ${tab.discarded ? "discarded" : !running ? "frozen" : plays ? "playing" : "paused"}, its row says ${says}`;
      }
      return "";
    };
    for (let round = 1; round <= rounds; round++) {
      const done = [];
      for (let n = 1 + random(4); n > 0; n--) {
        const act = names[random(names.length)], i = random(pages.length);
        done.push(`${act} ${i}`);
        r.note(`-- round ${round}: ${act} ${pages[i]}`);
        if (!r.connected) await within(60000, () => r.connected);
        await acts[act](i);
        await sleep(random(900));
      }
      let wrong = "";
      // Right twice, some time apart: a command may still be on its way to a page the browser has slowed down.
      const steady = async () => {
        for (let n = 0; n < 2; n++) { if (n) await sleep(2500); if (!r.connected || (wrong = await agrees())) return false; }
        return true;
      };
      check(await within(WAKE, steady), `seed ${process.env.SEED || 1}, round ${round} (${done.join(", ")}): ${wrong}`);
      // Whatever happened before, the buttons work.
      const i = random(pages.length);
      if (shows(r.row(rows[i])) === "playing") {
        r.send({ action: "togglePlay", tabId: rows[i] });
        check(await within(SETTLE, () => !r.playing(pages[i]).length && shows(r.row(rows[i])) === "paused"), `round ${round} (${done.join(", ")}): pause on ${pages[i]}: the row says ${shows(r.row(rows[i]))}`);
      } else {
        r.send({ action: "togglePlay", tabId: rows[i] });
        check(await within(WAKE, () => r.playing(pages[i]).length === 1 && shows(r.row(rows[i])) === "playing"), `round ${round} (${done.join(", ")}): play on ${pages[i]}: the row says ${shows(r.row(rows[i]))}, ${r.playing(pages[i]).length} playing`);
      }
    }
    return `${rounds} rounds`;
  },
};

const ways = (r) => (r.firefox ? ["discard"] : ["discard", "freeze"]);

/** Opens a page in front and waits until it is listed as playing. */
async function listed(r, page) {
  const id = await r.open(page);
  check(await within(WAKE, () => r.playing(page).length && shows(r.row(id)) === "playing"), `${page} did not start (the row says ${shows(r.row(id))})`);
  await sleep(1500);
  return { id, page, visit: r.lastSaid(page).visit, playing: r.playing(page)[0].id };
}

/** A page that played, was paused, is behind another tab, and then sleeps. */
async function asleep(r, page, how) {
  const tab = await listed(r, page);
  r.send({ action: "pause", tabId: tab.id });
  check(await within(SETTLE, () => !r.playing(page).length && shows(r.row(tab.id)) === "paused"), "could not pause it");
  tab.other = await r.open("other");
  await sleep(500);
  if (how === "freeze") await r.freeze(page);
  else {
    const t = await r.tabsApi("discard", tab.id);
    if (t?.id) tab.id = t.id; // discarding can give the tab another id
  }
  check(await within(SETTLE, () => shows(r.row(tab.id)) === "asleep" && !r.page(page)), `${how}: the row says ${shows(r.row(tab.id))}`);
  return tab;
}

/** Play: exactly one thing plays, the row says so, and that stays true. */
async function wakes(r, id, page) {
  r.send({ action: "togglePlay", tabId: id });
  const ok = () => r.playing(page).length === 1 && shows(r.row(id)) === "playing";
  check(await within(WAKE, ok), `play: the row says ${shows(r.row(id))}, ${r.page(page) ? r.playing(page).length + " playing" : "the page does not run"}`);
  await sleep(1500);
  check(await within(SETTLE, ok), `it did not last: the row says ${shows(r.row(id))}, ${r.playing(page).length} playing`);
}

/** Pause pauses and Play plays, in the page that is there: no "waking", no reload. */
async function obeys(r, id, page) {
  const { visit } = r.lastSaid(page), from = r.history.length;
  for (let i = 0; i < 3; i++) {
    r.send({ action: "togglePlay", tabId: id });
    check(await within(SETTLE, () => !r.playing(page).length && shows(r.row(id)) === "paused"), `pause ${i + 1}: the row says ${shows(r.row(id))}, ${r.playing(page).length} playing`);
    const at = r.lastSaid(page).media.find((m) => m.time > 0)?.time;
    await sleep(800);
    check(r.lastSaid(page).media.find((m) => m.time > 0)?.time === at, "it did not stay paused");
    r.send({ action: "togglePlay", tabId: id });
    check(await within(SETTLE, () => r.playing(page).length === 1 && shows(r.row(id)) === "playing"), `play ${i + 1}: the row says ${shows(r.row(id))}, ${r.playing(page).length} playing`);
  }
  check(r.lastSaid(page).visit === visit, "the page was reloaded by pause or play");
  const wrong = r.history.slice(from).find((h) => h.tabId === id && (h.removed || ["asleep", "waking", "needs tab"].includes(shows(h))));
  check(!wrong, `in between the row said ${wrong?.removed ? "nothing" : shows(wrong)}`);
}

/** Collects everything the page plays from now on. */
function listenTo(r, page) {
  const heard = new Set(), timer = setInterval(() => r.playing(page).forEach((m) => heard.add(m.id)), 50);
  return () => { clearInterval(timer); return heard; };
}

// ---------------------------------------------------------------- run

const words = process.argv.slice(2);
const names = Object.keys(TESTS).filter((n) => !words.length || words.some((w) => n.includes(w)));
if (!names.length) { console.error("No such test. Known:\n  " + Object.keys(TESTS).join("\n  ")); process.exit(2); }
let failed = 0;
for (const name of names) {
  // A browser of its own for each test, so nothing carries over.
  const lines = [], began = Date.now();
  let r, result = "PASS", detail = "";
  try {
    r = await start({ browser: BROWSER, extension: process.env.EXTENSION || undefined, headful: !!process.env.HEADFUL, log: (s) => (process.env.LOG ? console.log(s) : lines.push(s)) });
    detail = (await TESTS[name](r)) || "";
  } catch (e) {
    result = "FAIL";
    detail = e instanceof Failed ? e.message : String(e.stack || e);
    failed++;
  } finally {
    await r?.stop();
  }
  console.log(`${result}  ${name}  (${Math.round((Date.now() - began) / 1000)} s)${detail ? "  " + detail : ""}`);
  if (result === "FAIL" && !process.env.LOG && !process.env.BRIEF) console.log(lines.slice(-60).map((l) => "      " + l).join("\n"));
}
console.log(`\n${names.length - failed} of ${names.length} passed in ${BROWSER}`);
process.exit(failed ? 1 : 0);
