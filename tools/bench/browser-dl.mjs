// One download by a Chromium browser, started and watched over the DevTools protocol, for the benchmark (tools/bench/README.md).
//   node browser-dl.mjs --browser edge|chrome --url URL --out DIR [--timeout SECONDS]
// Headless (--headless=new), a throw-away profile, the browser's standard settings otherwise: no flag that changes how it downloads. It talks
// to the browser through a pipe (--remote-debugging-pipe), so no port is opened. Prints one JSON line: the seconds from asking the browser to
// open the address to the end of the download, the file, the browser's version. No dependency.
import { spawn, spawnSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, statSync } from "node:fs";
import { join } from "node:path";
import { tmpdir } from "node:os";

const arg = (name, fallback) => {
  const i = process.argv.indexOf(`--${name}`);
  return i >= 0 ? process.argv[i + 1] : fallback;
};
const browser = arg("browser", "edge");
const url = arg("url");
const out = arg("out");
const timeoutMs = Number(arg("timeout", "900")) * 1000;
if (!url || !out) {
  console.error("node browser-dl.mjs --browser edge|chrome --url URL --out DIR [--timeout SECONDS]");
  process.exit(2);
}

const candidates = {
  edge: ["C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe", "C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe"],
  chrome: ["C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe", "C:\\Program Files (x86)\\Google\\Chrome\\Application\\chrome.exe"],
}[browser];
const exe = (candidates ?? []).find(existsSync);
if (!exe) {
  console.error(`browser '${browser}' not found`);
  process.exit(2);
}

// A download manager would take the download over (they hook into headless browsers with a throw-away profile too): refuse to measure.
const known = JSON.parse(readFileSync(new URL("./download-managers.json", import.meta.url), "utf8")).processes;
const runningManagers = () => {
  const names = new Set(
    spawnSync("tasklist", ["/fo", "csv", "/nh"], { encoding: "utf8" })
      .stdout.split(String.fromCharCode(10))
      .map((line) => (line.match(/^"([^"]+)"/) ?? [])[1]?.toLowerCase())
      .filter(Boolean),
  );
  return known.filter((k) => names.has(k.exe)).map((k) => `${k.exe} (${k.product})`);
};
const before = runningManagers();
if (before.length) {
  console.error(`Refusing to measure a browser: download manager(s) running: ${before.join(", ")}. They take the browser's downloads over; close them and run again.`);
  process.exit(3);
}

mkdirSync(out, { recursive: true });
const profile = mkdtempSync(join(tmpdir(), "baton-bench-browser-"));
const child = spawn(
  exe,
  ["--headless=new", "--remote-debugging-pipe", "--disable-extensions", "--disable-component-extensions-with-background-pages", `--user-data-dir=${profile}`, "--no-first-run", "--no-default-browser-check", "about:blank"],
  { stdio: ["ignore", "ignore", "ignore", "pipe", "pipe"] },
);
const [, , , toBrowser, fromBrowser] = child.stdio;

let nextId = 1;
const pending = new Map();
const events = [];
const waiting = [];
let buffer = "";
fromBrowser.on("data", (chunk) => {
  buffer += chunk.toString("utf8");
  let end;
  while ((end = buffer.indexOf("\0")) >= 0) {
    const message = JSON.parse(buffer.slice(0, end));
    buffer = buffer.slice(end + 1);
    if (message.id && pending.has(message.id)) {
      const { resolve, reject } = pending.get(message.id);
      pending.delete(message.id);
      message.error ? reject(new Error(message.error.message)) : resolve(message.result);
    } else if (message.method) {
      events.push({ ...message, at: performance.now() });
      for (const w of [...waiting]) w();
    }
  }
});
const send = (method, params = {}) =>
  new Promise((resolve, reject) => {
    const id = nextId++;
    pending.set(id, { resolve, reject });
    toBrowser.write(JSON.stringify({ id, method, params }) + "\0");
  });
const waitFor = (test, ms) =>
  new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("timeout")), ms);
    const check = () => {
      const hit = test();
      if (hit) {
        clearTimeout(timer);
        waiting.splice(waiting.indexOf(check), 1);
        resolve(hit);
      }
    };
    waiting.push(check);
    check();
  });

let result;
try {
  const version = (await send("Browser.getVersion")).product;
  await send("Browser.setDownloadBehavior", { behavior: "allow", downloadPath: out, eventsEnabled: true });
  const started = performance.now();
  await send("Target.createTarget", { url });
  const begin = await waitFor(() => events.find((e) => e.method === "Browser.downloadWillBegin"), timeoutMs);
  const guid = begin.params.guid;
  const done = await waitFor(
    () => events.find((e) => e.method === "Browser.downloadProgress" && e.params.guid === guid && e.params.state !== "inProgress"),
    timeoutMs,
  );
  const seconds = (done.at - started) / 1000;
  const appeared = runningManagers();
  if (appeared.length) throw new Error(`a download manager started during the run: ${appeared.join(", ")}`);
  const file = join(out, begin.params.suggestedFilename);
  if (done.params.state !== "completed") throw new Error(`download ${done.params.state}`);
  result = { browser, version, seconds, beginMs: begin.at - started, bytes: existsSync(file) ? statSync(file).size : done.params.receivedBytes, file, error: null };
} catch (error) {
  result = { browser, seconds: null, bytes: 0, file: null, error: String(error.message ?? error) };
} finally {
  try {
    await Promise.race([send("Browser.close"), new Promise((r) => setTimeout(r, 3000))]);
  } catch {
    /* closing */
  }
  if (child.exitCode === null) child.kill();
  await new Promise((r) => setTimeout(r, 300));
  try {
    rmSync(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
  } catch {
    /* the profile is in the temp folder; a locked file is not worth a failed run */
  }
}
console.log(JSON.stringify(result));
process.exit(result.error ? 1 : 0);
