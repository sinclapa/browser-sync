// Runs the extension's own modules against a fake chrome API: node --test tests/extension/
import { test } from "node:test";
import assert from "node:assert/strict";

const store = {};
const listeners = {};
const sent = [];
const tick = (ms = 1) => new Promise((r) => setTimeout(r, ms));
const on = (name) => ({ addListener: (fn) => (listeners[name] = fn) });
const nodes = new Map();
let nextId = 100;
let createDelay = 0;

globalThis.chrome = {
  storage: { local: {
    async get(k) { await tick(); return structuredClone({ [k]: store[k] }); },
    async set(o) { await tick(); Object.assign(store, structuredClone(o)); },
  } },
  bookmarks: {
    onCreated: on("created"), onRemoved: on("removed"), onChanged: on("changed"), onMoved: on("moved"), onChildrenReordered: on("reordered"),
    async get(id) { return [nodes.get(id)]; },
    async getChildren(id) { return [...nodes.values()].filter((n) => n.parentId === id); },
    async create(p) {
      if (p.index > (await this.getChildren(p.parentId)).length) throw new Error("Index out of bounds.");
      const node = { id: String(nextId++), ...p };
      nodes.set(node.id, node);
      listeners.created(node.id, node); // the event can precede the call returning
      await tick(createDelay);
      return node;
    },
    async update(id, c) { await tick(); listeners.changed(id, { title: c.title, url: c.url }); },
    async move(id, d) { await tick(); Object.assign(nodes.get(id) ?? {}, d); listeners.moved(id, d); },
    async removeTree(id) { await tick(); listeners.removed(id); },
  },
};
globalThis.WebSocket = class {
  static OPEN = 1;
  readyState = 1;
  addEventListener() {}
  send(json) { sent.push(JSON.parse(json)); }
};

const deletions = await import("../../extension/src/pending-deletions.js");
const modified = await import("../../extension/src/modified-tracker.js");
const { applyCommand } = await import("../../extension/src/apply-remote.js");
const sync = await import("../../extension/src/bookmark-sync.js");
sync.registerBookmarkListeners();

const events = () => sent.filter((m) => m.type === "event").map((m) => `${m.op}:${m.nativeId}`);
const reset = () => { sent.length = 0; delete store.browserSyncPendingDeletions; };

test("a burst of deletions is queued in full", async () => {
  reset();
  await Promise.all(Array.from({ length: 10 }, (_, i) => deletions.enqueue(String(i), "t")));
  assert.equal((await deletions.getAll()).length, 10);
});

test("a burst of edits all keep their timestamps", async () => {
  await Promise.all(Array.from({ length: 10 }, (_, i) => modified.touch(`m${i}`)));
  assert.equal(Object.keys(await modified.getAll()).filter((k) => k.startsWith("m")).length, 10);
});

test("a deletion stays queued until the host acknowledges it", async () => {
  reset();
  await listeners.removed("77");
  assert.deepEqual(events(), ["removed:77"]);
  assert.equal((await deletions.getAll()).length, 1);
  await sync.onRemovedAck(["77"]);
  assert.equal((await deletions.getAll()).length, 0);
});

test("changes made by the host are not echoed back", async () => {
  reset();
  nodes.set("20", { id: "20", parentId: "1", index: 0 });
  await applyCommand({ batchId: "b", ops: [
    { op: "create", canonicalId: "c", parentNativeId: "1", title: "A", url: "https://a.test", index: 0 },
    { op: "update", nativeId: "20", title: "B", url: "https://b.test" },
    { op: "move", nativeId: "20", parentNativeId: "5", index: 1 },
    { op: "remove", nativeId: "20" },
  ] });
  await tick(50);
  assert.deepEqual(events(), []);
  assert.equal(sent.find((m) => m.type === "ack").created.length, 1);
});

test("the user's own edits during a host batch are still sent", async () => {
  reset();
  createDelay = 40;
  const batch = applyCommand({ batchId: "b", ops: [{ op: "create", canonicalId: "c", parentNativeId: "1", title: "A", index: 0 }] });
  await tick(5);
  listeners.removed("501");
  listeners.changed("502", { title: "mine" });
  listeners.created("503", { id: "503", parentId: "1", title: "mine too" });
  await batch;
  await tick(100);
  createDelay = 0;
  assert.deepEqual(events().sort(), ["changed:502", "created:503", "removed:501"]);
});

test("a bookmark whose position is past the end of this browser's folder still arrives", async () => {
  reset();
  await applyCommand({ batchId: "b", ops: [{ op: "create", canonicalId: "c", parentNativeId: "empty", title: "A", index: 7 }] });
  assert.equal(sent.find((m) => m.type === "ack")?.created.length, 1);
});

test("reorder leaves items alone that are already in place", async () => {
  reset();
  ["a", "b", "c"].forEach((id, index) => nodes.set(id, { id, parentId: "1", index }));
  const moved = [];
  const original = chrome.bookmarks.move;
  chrome.bookmarks.move = async (id) => { moved.push(id); };
  await applyCommand({ batchId: "b", ops: [{ op: "reorder", parentNativeId: "1", orderedNativeIds: ["a", "c", "b"] }] });
  chrome.bookmarks.move = original;
  assert.ok(!moved.includes("a"));
  assert.ok(moved.includes("c"));
});

test("a folder is not removed when moving a bookmark out of it failed", async () => {
  nodes.set("900", { id: "900", parentId: "1" });
  const { move, removeTree } = chrome.bookmarks;
  const removed = [];
  chrome.bookmarks.move = async () => { throw new Error("Can't find parent bookmark for id."); };
  chrome.bookmarks.removeTree = async (id) => { removed.push(id); };
  try {
    const remove = { op: "remove", nativeId: "900" };
    await applyCommand({ batchId: "x", ops: [{ op: "move", nativeId: "901", parentNativeId: "902", index: 0 }, remove] });
    assert.deepEqual(removed, []);
    await applyCommand({ batchId: "y", ops: [remove] });
    assert.deepEqual(removed, ["900"]);
  } finally {
    Object.assign(chrome.bookmarks, { move, removeTree });
  }
});
