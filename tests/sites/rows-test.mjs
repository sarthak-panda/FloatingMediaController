// Checks that a tab is only listed while there is something to control: no rows for calls that are over, for message
// sounds, or for pages that merely keep their sound output open.
//
//   node tests/sites/rows-test.mjs                  in Chrome; BROWSER=edge / firefox, BROWSER_PATH=… for another one
//   node tests/sites/rows-test.mjs call             only the tests whose name contains one of these words
//   LOG=1                                           everything the extension says, as it happens
import { sleep, start, within } from "./rig.mjs";

const BROWSER = process.env.BROWSER || "chrome";
const SETTLE = 60000; // plenty, so that a slow machine is not a failure

class Failed extends Error {}
const check = (ok, what) => { if (!ok) throw new Failed(what); };
const says = (row) => (row ? `${row.kind}, ${row.paused ? "paused" : "playing"}` : "nothing");

/** Was the tab listed at any time since it was opened? */
const everListed = (r, id) => r.history.some((h) => h.tabId === id && !h.removed);
/** Has the page's media really played? */
const played = (r, page) => (r.lastSaid(page)?.media || []).some((m) => m.time > 0);

async function opened(r, page) {
  const id = await r.open(page);
  check(await within(SETTLE, () => played(r, page)), "the test page's media did not start");
  return id;
}

const TESTS = {
  async "message sounds are never listed"(r) {
    const id = await opened(r, "ping");
    await sleep(15000);
    check(!everListed(r, id), "a message sound got a row");
  },

  async "a message sound on a slow sound output"(r) {
    const id = await opened(r, "slow");
    check(await within(SETTLE, () => r.lastSaid("slow").media.every((m) => m.paused)), "the sound did not end");
    await sleep(1000);
    check(!everListed(r, id), "a message sound got a row");
  },

  async "a missed call leaves nothing behind"(r) {
    const id = await opened(r, "missed");
    check(await within(SETTLE, () => everListed(r, id)), "a ringing tab was not listed");
    check(await within(SETTLE, () => !r.playing("missed").length), "the test page did not stop ringing");
    check(await within(SETTLE, () => !r.row(id)), `it stopped ringing, the row says ${says(r.row(id))}`);
    r.send({ action: "refresh" });
    await sleep(5000);
    check(!r.row(id), "Refresh brought it back");
  },

  async "a missed call whose ringtone was unloaded"(r) {
    const id = await opened(r, "unloaded");
    check(await within(SETTLE, () => everListed(r, id)), "a ringing tab was not listed");
    check(await within(SETTLE, () => !r.row(id)), `it stopped ringing, the row says ${says(r.row(id))}`);
  },

  async "a sound paused from the widget can be started again"(r) {
    const id = await opened(r, "ringing");
    check(await within(SETTLE, () => r.row(id)), "a ringing tab was not listed");
    r.send({ action: "pause", tabId: id });
    check(await within(SETTLE, () => r.row(id)?.paused), "pause did nothing");
    await sleep(3000);
    check(r.row(id)?.paused, "the row went away although the user paused it here");
    r.send({ action: "play", tabId: id });
    check(await within(SETTLE, () => r.playing("ringing").length === 1 && r.row(id) && !r.row(id).paused), "play did nothing");
  },

  async "a voice message stays listed when paused"(r) {
    const id = await opened(r, "voice");
    check(await within(SETTLE, () => r.row(id) && !r.row(id).paused), "it was not listed");
    await sleep(6000); // the page pauses it, as a click in the chat would
    check(await within(SETTLE, () => r.row(id)?.paused), `the row says ${says(r.row(id))}`);
    check(r.row(id).kind === "media", "it is called a call");
  },

  async "a call is listed, and still is while muted here"(r) {
    const id = await opened(r, "call");
    check(await within(SETTLE, () => r.row(id)?.kind === "call"), `the row says ${says(r.row(id))}`);
    r.send({ action: "setMute", tabId: id, muted: true });
    check(await within(SETTLE, () => r.row(id)?.muted), "mute did nothing");
    await sleep(75000); // longer than a silent call is kept
    check(r.row(id)?.muted, "the muted call lost its row, so it cannot be unmuted");
    r.send({ action: "setMute", tabId: id, muted: false });
    check(await within(SETTLE, () => r.row(id) && !r.row(id).muted), "unmute did nothing");
  },

  async "a call that ended is not listed"(r) {
    const id = await opened(r, "hangup");
    check(await within(SETTLE, () => r.history.some((h) => h.tabId === id && h.kind === "call")), `the row says ${says(r.row(id))}`);
    check(await within(SETTLE, () => !r.row(id)), `they hung up, the row says ${says(r.row(id))}`);
  },

  async "a page that only keeps its sound output open"(r) {
    const id = await opened(r, "silent");
    await sleep(20000);
    check(!everListed(r, id), "a page without any sound got a row");
  },

  async "message sounds on a page that keeps its sound output open"(r) {
    const id = await opened(r, "chat");
    await sleep(8000);
    check(!everListed(r, id), "a message sound was taken for a call");
  },

  async "the user's own camera picture"(r) {
    const id = await opened(r, "camera");
    await sleep(8000);
    check(!everListed(r, id), "a picture without sound got a row");
  },
};

const words = process.argv.slice(2);
const names = Object.keys(TESTS).filter((n) => !words.length || words.some((w) => n.includes(w)));
let failed = 0;
for (const name of names) {
  const lines = [], began = Date.now();
  let rig = null, problem = null;
  try {
    rig = await start({ browser: BROWSER, extension: process.env.EXTENSION, mute: false, // muted browsers never call a tab audible; the tones are too faint to notice
      log: (s) => lines.push(s) });
    await TESTS[name](rig);
  } catch (e) {
    problem = e instanceof Failed ? e.message : e.stack;
  } finally {
    await rig?.stop();
  }
  if (problem) failed++;
  console.log(`${problem ? "FAIL" : "PASS"}  ${name}  (${Math.round((Date.now() - began) / 1000)} s)${problem ? "  " + problem : ""}`);
  if (process.env.LOG || problem) console.log(lines.map((l) => "        " + l).join("\n"));
}
console.log(`${names.length - failed} of ${names.length} passed in ${BROWSER}`);
process.exit(failed ? 1 : 0);
