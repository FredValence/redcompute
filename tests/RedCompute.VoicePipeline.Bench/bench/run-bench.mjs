// Browser bench of the VoicePipeline plugin: Chromium headless against a small .NET host that runs the provider directly
// (fake coordinator, deterministic fake STT and TTS), on 127.0.0.1 only. Exit code 0 only if every check is true and
// the server never listened outside the loopback.
//
//   dotnet build tests/RedCompute.VoicePipeline.Bench -c Release --artifacts-path <dir>
//   cd tests/RedCompute.VoicePipeline.Bench/bench && npm install   (PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1: installed browsers are reused)
//   BENCH_EXE=<dir>/bin/RedCompute.VoicePipeline.Bench/release/RedCompute.VoicePipeline.Bench.exe node run-bench.mjs
//
// Variables: BENCH_BARGE_MS (the provider's bargeInMs, default 240), BENCH_EXE (the host), VP_PORT (HTTP, 18090), CHROMIUM_EXE, PLAYWRIGHT_MODULE (path of an installed playwright
// index.mjs, instead of `npm install`), BENCH_REPORT_DIR (reports, default ./reports), VP_ONLY (one scenario by name).
import { spawn, execFileSync, execFile } from "node:child_process";
import { promisify } from "node:util";
import { existsSync, mkdirSync, writeFileSync, readdirSync } from "node:fs";
import { join, dirname, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const execFileAsync = promisify(execFile);
const here = dirname(fileURLToPath(import.meta.url));
const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ? pathToFileURL(process.env.PLAYWRIGHT_MODULE).href : "playwright");
const exe = process.env.BENCH_EXE;
const HTTP_PORT = Number(process.env.VP_PORT ?? 18090);
const pwDir = join(process.env.LOCALAPPDATA ?? "", "ms-playwright");
const reportDir = process.env.BENCH_REPORT_DIR ?? join(here, "reports");

// Chromium: CHROMIUM_EXE, else an installed headless shell. The revisions that already have a Windows firewall rule come first.
function findChromium() {
  if (process.env.CHROMIUM_EXE) return process.env.CHROMIUM_EXE;
  const dirs = existsSync(pwDir) ? readdirSync(pwDir).filter(d => d.startsWith("chromium_headless_shell-")) : [];
  const pref = ["chromium_headless_shell-1248", "chromium_headless_shell-1194"];
  const ordered = [...pref.filter(p => dirs.includes(p)), ...dirs.filter(d => !pref.includes(d)).sort().reverse()];
  for (const d of ordered) {
    const sub = readdirSync(join(pwDir, d)).find(s => s.startsWith("chrome-headless-shell") || s.startsWith("chrome-win"));
    if (!sub) continue;
    for (const name of ["chrome-headless-shell.exe", "headless_shell.exe"]) {
      const p = join(pwDir, d, sub, name);
      if (existsSync(p)) return p;
    }
  }
  return undefined;
}

if (!exe || !existsSync(exe)) { console.error("BENCH_EXE: the built host was not found"); process.exit(2); }
if (!existsSync(join(dirname(exe), "datachannel.dll"))) { console.error("datachannel.dll is missing beside the host: run plugins/RedCompute.Plugin.VoicePipeline/scripts/fetch-native.ps1 and rebuild"); process.exit(2); }

const report = { startedAt: new Date().toISOString(), exe, httpPort: HTTP_PORT, pass: false };
const BARGE_MS = Number(process.env.BENCH_BARGE_MS ?? 240);
report.bargeInMs = BARGE_MS;
const server = spawn(exe, ["--port", String(HTTP_PORT), "--barge-in-ms", String(BARGE_MS)], { windowsHide: true, stdio: ["ignore", "pipe", "pipe"] });
const serverOut = [];
server.stderr.on("data", d => serverOut.push(String(d)));
await new Promise((res, rej) => {
  const to = setTimeout(() => rej(new Error("the host does not answer")), 25000);
  server.stdout.on("data", d => { if (String(d).includes("LISTENING")) { clearTimeout(to); res(); } });
  server.on("exit", c => rej(new Error("the host stopped (code " + c + ")")));
});

// Sockets of the host process (netstat, TCP and UDP, IPv4 and IPv6), sampled all along.
const seen = new Set();
let sampling = true, samples = 0;
async function sampleSockets() {
  let out = "";
  try { out = (await execFileAsync("netstat", ["-ano"], { encoding: "utf8", windowsHide: true, timeout: 15000 })).stdout; } catch { return; }
  samples++;
  for (const line of out.split(/\r?\n/)) {
    const c = line.trim().split(/\s+/);
    if (c[0] !== "TCP" && c[0] !== "UDP") continue;
    if (c[c.length - 1] !== String(server.pid)) continue;
    seen.add(`${c[0]} ${c[1]}`);
  }
}
await sampleSockets();
const samplerDone = (async () => { while (sampling) { await sampleSockets(); await new Promise(r => setTimeout(r, 5)); } })();

let result = null, health = null, hostLog = [], fatal = null, version = null;
let hostAliveAtEnd = false;
try {
  const browser = await chromium.launch({
    headless: true,
    executablePath: findChromium(),
    args: ["--allow-loopback-in-peer-connection", "--autoplay-policy=no-user-gesture-required", "--mute-audio"],
  });
  version = browser.version();
  try {
    const ctx = await browser.newContext({ permissions: ["microphone"] });
    const page = await ctx.newPage();
    const pageErrors = [];
    page.on("pageerror", e => pageErrors.push(String(e)));
    await page.goto(`http://127.0.0.1:${HTTP_PORT}/` + (process.env.VP_ONLY ? `?only=${process.env.VP_ONLY}` : ""));
    await page.waitForFunction(() => window.__done === true, null, { timeout: 240000 });
    result = await page.evaluate(() => window.__result);
    result.pageErrors = pageErrors;
  } finally { await browser.close().catch(() => {}); }
  try {
    health = await (await fetch(`http://127.0.0.1:${HTTP_PORT}/health`)).json();
    hostLog = await (await fetch(`http://127.0.0.1:${HTTP_PORT}/log`)).json();
    hostAliveAtEnd = true;
  } catch { hostAliveAtEnd = false; }
} catch (e) {
  fatal = String(e && e.message || e);
} finally {
  await sampleSockets();
  sampling = false;
  await samplerDone;
  try { execFileSync("taskkill", ["/PID", String(server.pid), "/T", "/F"], { windowsHide: true, stdio: "ignore" }); } catch {}
}

const sockets = [...seen].sort();
const nonLoop = sockets.filter(s => !/^(TCP|UDP) (127\.0\.0\.1|\[::1\]):/.test(s));
report.browser = { version, executable: findChromium() };
report.loopback = { samples, sockets, nonLoopback: nonLoop, loopbackOnly: nonLoop.length === 0 && sockets.length > 0 };
report.result = result;
report.health = health;
report.hostAliveAtEnd = hostAliveAtEnd;
report.hostLogTail = hostLog.slice(-40);
report.serverStderrTail = serverOut.join("").split("\n").slice(-30);
if (fatal) report.fatal = fatal;

const checks = [];
const add = (name, ok) => checks.push({ check: name, ok: !!ok });
add("host stayed alive until the end", hostAliveAtEnd);
add("the server never listened outside the loopback", report.loopback.loopbackOnly);
add("libdatachannel initialized once for the whole run, never cleaned up by a session", health?.nativeInitCalls === 1 && health?.nativeCleanupCalls === 0);
add("no session left at the end", health?.sessions === 0);
add("no page error", result && result.pageErrors.length === 0 && result.errors.length === 0);
const names = ["scenarioLatency", "scenarioBargeIn", "scenarioHalfDuplex", "scenarioTwoSessions"];
for (const sc of result?.scenarios ?? []) {
  add(`${sc.name}: no error`, !sc.errors?.length);
  for (const [k, v] of Object.entries(sc.checks ?? {})) add(`${sc.name}: ${k}`, v);
}
if (!process.env.VP_ONLY) add("the four scenarios ran", (result?.scenarios?.length ?? 0) === names.length);
report.checks = checks;
report.pass = !fatal && checks.every(c => c.ok);

mkdirSync(reportDir, { recursive: true });
const file = join(reportDir, `bench-${new Date().toISOString().replace(/[:.]/g, "-")}.json`);
writeFileSync(file, JSON.stringify(report, null, 2));
writeFileSync(join(reportDir, "latest.json"), JSON.stringify(report, null, 2));
for (const sc of result?.scenarios ?? []) {
  console.log(`\n== ${sc.name}`);
  for (const k of ["heard", "endOfSpeechToFirstAudioMs", "breakdownMs", "cutMs", "serverBargeInMs", "fromServerDecisionToToneGoneMs", "toneLevelBeforeDb", "interrupts", "bTonePresentRatioAfterAClosed", "order"]) if (sc[k] !== undefined) console.log(`  ${k}:`, JSON.stringify(sc[k]));
  if (sc.errors?.length) console.log("  errors:", sc.errors.join("; "));
}
console.log("\n" + checks.map(c => `${c.ok ? "OK  " : "FAIL"} ${c.check}`).join("\n"));
console.log("\nsockets:", sockets.join(" | "));
console.log("report:", file);
console.log(report.pass ? "BENCH: OK" : "BENCH: FAILED");
process.exit(report.pass ? 0 : 1);
