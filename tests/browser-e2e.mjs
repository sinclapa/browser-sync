// Syncs real bookmarks between real Chrome and Edge, in throwaway headless profiles:
//   .\scripts\test-mode.ps1 -BuildOnly; node tests/browser-e2e.mjs
// Uses the test host, the test extension and a temp folder. Never touches your own profiles.
//
// A new Edge profile imports a COPY of your Windows favourites on first run. Harmless (it is
// deleted with the profile), but it means the profile isn't empty, so only the contents of one
// folder made by this script are compared.
import { spawn } from "node:child_process";
import { existsSync, mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import assert from "node:assert/strict";

const root = join(import.meta.dirname, "..");
const extension = join(root, "artifacts", "extension-test");
const hostExe = join(root, "artifacts", "test-host", "BrowserSync.Host.exe");
const FOLDER = "BrowserSync e2e";
const EXTENSION_ID = "llcghpkkkibpjndemngncjdplcepnacd";
const pf = process.env.ProgramFiles, pf86 = process.env["ProgramFiles(x86)"];
const exes = {
  chrome: [`${pf}\\Google\\Chrome\\Application\\chrome.exe`, `${pf86}\\Google\\Chrome\\Application\\chrome.exe`, `${process.env.LOCALAPPDATA}\\Google\\Chrome\\Application\\chrome.exe`].find(existsSync),
  edge: [`${pf86}\\Microsoft\\Edge\\Application\\msedge.exe`, `${pf}\\Microsoft\\Edge\\Application\\msedge.exe`].find(existsSync),
};
const work = mkdtempSync(join(tmpdir(), "browsersync-e2e-"));
const children = [];
const opened = [];
const wait = (ms) => new Promise((r) => setTimeout(r, ms));
const exited = (child) => child.exitCode !== null || child.signalCode !== null ? Promise.resolve() : new Promise((r) => child.once("exit", r));

function startHost() {
  const child = spawn(hostExe, ["--test-mode", "--test-data-dir", join(work, "host")], { stdio: "ignore" });
  children.push(child);
  return child;
}

async function openBrowser(name) {
  // Driven over a pipe, the only way current Chrome lets automation load an unpacked extension.
  const child = spawn(exes[name], [
    `--user-data-dir=${join(work, name)}`, "--headless=new", "--remote-debugging-pipe", "--enable-unsafe-extension-debugging",
    "--no-first-run", "--no-default-browser-check", "--disable-sync", "about:blank",
  ], { stdio: ["ignore", "ignore", "ignore", "pipe", "pipe"] });
  children.push(child);

  let id = 0, buffered = "";
  const waiting = new Map();
  child.stdio[4].on("data", (chunk) => {
    buffered += chunk;
    const parts = buffered.split("\0");
    buffered = parts.pop();
    for (const part of parts) {
      const m = JSON.parse(part);
      const w = waiting.get(m.id);
      if (!w) continue;
      waiting.delete(m.id);
      m.error ? w.reject(new Error(`${name}: ${m.error.message}`)) : w.resolve(m.result);
    }
  });
  child.on("exit", (code) => {
    waiting.forEach((w) => w.reject(new Error(`${name} exited unexpectedly (${code})`)));
    waiting.clear();
  });
  child.stdio[3].on("error", () => {}); // reported by the exit handler
  const call = (method, params = {}, sessionId) => new Promise((resolve, reject) => {
    const callId = ++id;
    waiting.set(callId, { resolve, reject });
    setTimeout(() => waiting.delete(callId) && reject(new Error(`${name}: ${method} timed out`)), 15000).unref();
    child.stdio[3].write(JSON.stringify({ id: callId, method, params, sessionId }) + "\0");
  });

  const loaded = await call("Extensions.loadUnpacked", { path: extension });
  assert.equal(loaded.id, EXTENSION_ID, "wrong extension ID; is artifacts/extension-test up to date?");
  // Attaching can succeed before the worker's script has loaded, and that session may never
  // become usable, so attach afresh until one can see the extension API.
  let sessionId;
  for (let i = 0; i < 40 && !sessionId; i++) {
    const worker = (await call("Target.getTargets")).targetInfos.find((t) => t.type === "service_worker" && t.url.includes(EXTENSION_ID));
    if (worker) {
      const attached = await call("Target.attachToTarget", { targetId: worker.targetId, flatten: true });
      const probe = call("Runtime.evaluate", { expression: "Boolean(globalThis.chrome?.bookmarks)" }, attached.sessionId).catch(() => null);
      if ((await Promise.race([probe, wait(1000)]))?.result?.value) sessionId = attached.sessionId;
    }
    if (!sessionId) await wait(250);
  }
  assert.ok(sessionId, `${name}: extension did not start`);

  const run = async (fn, ...args) => {
    const r = await call("Runtime.evaluate", { expression: `(${fn})(...${JSON.stringify(args)})`, awaitPromise: true, returnByValue: true }, sessionId);
    if (r.exceptionDetails) throw new Error(`${name}: ${r.exceptionDetails.exception?.description}`);
    return r.result.value;
  };
  const browser = {
    name, run, child,
    close: () => call("Browser.close").catch(() => {}),
    /// Titles in the script's folder, or null while there is no such folder.
    titles: () => run(async (folder) => {
      const [found] = await chrome.bookmarks.search({ title: folder });
      return found ? (await chrome.bookmarks.getChildren(found.id)).map((n) => n.title) : null;
    }, FOLDER),
  };
  opened.push(browser);
  return browser;
}

async function converge(browsers, expected, step) {
  let trees;
  for (let i = 0; i < 100; i++) {
    trees = await Promise.all(browsers.map((b) => b.titles()));
    if (trees.every((t) => JSON.stringify(t) === JSON.stringify(expected))) {
      await wait(500); // must also stay that way
      trees = await Promise.all(browsers.map((b) => b.titles()));
      trees.forEach((t, k) => assert.deepEqual(t, expected, `${step}: ${browsers[k].name} did not stay in sync`));
      console.log("ok  ", `${((Date.now() - started) / 1000).toFixed(0)}s`, step);
      return;
    }
    await wait(100);
  }
  trees.forEach((t, k) => assert.deepEqual(t, expected, `${step}: ${browsers[k].name}`));
}

const add = (title, folder) => chrome.bookmarks.search({ title: folder })
  .then(([parent]) => chrome.bookmarks.create({ parentId: parent.id, title, url: `https://${title}.test/` })).then(() => {});
const byTitle = "const find = async (t) => (await chrome.bookmarks.search({ title: t }))[0].id;";
const act = (browser, body) => browser.run(`async () => { ${byTitle} ${body} }`);

const started = Date.now();
setTimeout(() => {
  console.error("FAIL gave up after 90s");
  children.forEach((c) => c.kill());
  process.exit(1);
}, 90_000).unref();

try {
  let host = startHost();
  const both = await Promise.all(["chrome", "edge"].map(openBrowser));
  const [chrome_, edge] = both;
  await wait(3000); // let Edge's import and the first merge go through
  await chrome_.run((title) => chrome.bookmarks.create({ parentId: "1", title }).then(() => {}), FOLDER);
  await converge(both, [], "new folder in Chrome reaches Edge");

  for (const t of ["a", "b", "c", "d"]) await chrome_.run(add, t, FOLDER);
  await converge(both, ["a", "b", "c", "d"], "add in Chrome reaches Edge");
  await act(edge, `await chrome.bookmarks.update(await find("b"), { title: "bee" });`);
  await converge(both, ["a", "bee", "c", "d"], "rename in Edge reaches Chrome");
  await act(chrome_, `await chrome.bookmarks.move(await find("d"), { index: 0 });`);
  await converge(both, ["d", "a", "bee", "c"], "reorder in Chrome reaches Edge");
  await act(edge, `await Promise.all([await find("a"), await find("c")].map((id) => chrome.bookmarks.remove(id)));`);
  await converge(both, ["d", "bee"], "deleting two at once in Edge reaches Chrome");

  host.kill();
  await exited(host);
  await wait(500);
  await act(chrome_, `await Promise.all([await find("d"), await find("bee")].map((id) => chrome.bookmarks.remove(id)));`);
  await edge.run(add, "offline", FOLDER);
  await wait(500);
  startHost();
  // Reconnecting is the extension's own 3s retry / 1min alarm.
  for (let i = 0; i < 40 && (await chrome_.titles()).length === 0; i++) await wait(1000);
  await converge(both, ["offline"], "deletes and adds made while the host was off both arrive");
  console.log("PASS");
} catch (err) {
  console.error("FAIL", err.message);
  process.exitCode = 1;
} finally {
  // Closed properly first: killing a browser leaves helpers behind that hold its profile open.
  await Promise.race([Promise.all(opened.map((b) => b.close().then(() => exited(b.child)))), wait(8000)]);
  children.forEach((c) => c.kill());
  await Promise.all(children.map(exited));
  // Windows releases a profile's files a while after the browser has gone.
  for (let i = 0; i < 5 && existsSync(work); i++) {
    try { rmSync(work, { recursive: true, force: true }); } catch { await wait(1000); }
  }
  if (existsSync(work)) console.warn("left behind:", work);
}
