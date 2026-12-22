// Takes the README and website screenshots from the real apps (nothing is mocked):
// the Windows app, an iPhone-sized WebKit page paired with it, and the macOS/Linux app window.
//   node docs-shots.mjs            → docs/screenshots/*.png
import { execFileSync, spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { devices, webkit } from 'playwright';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..', '..');
const out = path.join(root, 'docs', 'screenshots');
fs.mkdirSync(out, { recursive: true });
const winExe = path.join(root, 'AirBridge.Desktop', 'bin', 'x64', 'Release', 'net10.0-windows10.0.22621.0', 'win-x64', 'AirBridge.exe');
const guiExe = path.join(root, 'AirBridge.Gui', 'bin', 'Release', 'net10.0', 'AirBridge.exe');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'airbridge-shots-'));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const PORT = 8793;

function lanIp() {
  const all = Object.entries(os.networkInterfaces()).flatMap(([name, list]) =>
    (list ?? []).filter((a) => a.family === 'IPv4' && !a.internal).map((a) => ({ name, address: a.address })));
  const priv = all.filter((a) => /^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)/.test(a.address) && !/vethernet|virtual|vmware|wsl/i.test(a.name));
  return (priv.find((a) => /wi-?fi|wlan|wireless/i.test(a.name)) ?? priv[0])?.address;
}
const uia = (pid, Action, { id = '', Name = '', Value = '' } = {}) =>
  execFileSync('powershell', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(here, 'uia.ps1'),
    '-ProcessId', String(pid), '-Action', Action, '-Id', id, '-Name', Name, '-Value', Value, '-TimeoutMs', '20000'], { encoding: 'utf8' }).trim();
const shot = (pid, file) => {
  execFileSync('powershell', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(here, 'shot.ps1'), '-ProcessId', String(pid), '-Out', path.join(out, file)], { encoding: 'utf8' });
  console.log('  saved', file);
};
const waitFor = async (fn, ms, what) => {
  const t = Date.now();
  while (Date.now() - t < ms) { try { if (await fn()) return; } catch { } await sleep(300); }
  throw new Error(`timed out: ${what}`);
};

const browser = await webkit.launch();
const page = await (await browser.newContext({ ...devices['iPhone 15'], acceptDownloads: true })).newPage();
const procs = [];
try {
  // ---------------------------------------------------------------- Windows app + iPhone
  const dataDir = path.join(work, 'win');
  fs.mkdirSync(dataDir);
  fs.writeFileSync(path.join(dataDir, 'settings.json'), JSON.stringify({
    DownloadDir: path.join(work, 'received'), Port: PORT, Language: 'en', DeviceName: 'My Laptop',
    AutoStartServer: true, AutoEnablePairing: true, RememberWindowPlacement: false, TrayHintShown: true, Backdrop: 'Mica',
  }));
  const win = spawn(winExe, [], { env: { ...process.env, AIRBRIDGE_DATA_DIR: dataDir }, stdio: 'ignore' });
  procs.push(win);
  const base = `http://${lanIp()}:${PORT}`;
  await waitFor(async () => (await fetch(`${base}/api/health`))?.ok, 40000, 'Windows app');
  await waitFor(() => uia(win.pid, 'exists', { id: 'QrCode' }) === 'true', 20000, 'home screen');
  await sleep(1500);
  shot(win.pid, 'windows-home.png');

  await page.goto(base);
  await page.click('[data-testid=pair-start]', { timeout: 20000 });
  await page.waitForSelector('[data-testid=pair-code]', { timeout: 20000 });
  await sleep(800);
  await page.screenshot({ path: path.join(out, 'iphone-pair.png') });
  console.log('  saved iphone-pair.png');
  await sleep(1200);
  shot(win.pid, 'windows-pair.png');
  await page.click('[data-testid=pair-confirm]');
  uia(win.pid, 'invoke', { id: 'ConfirmPairingButton' });
  await page.waitForSelector('[data-testid=send-card]', { timeout: 20000 });
  await sleep(1000);
  await page.screenshot({ path: path.join(out, 'iphone-send.png') });
  console.log('  saved iphone-send.png');

  uia(win.pid, 'invoke', { id: 'SettingsButton' });
  uia(win.pid, 'invoke', { id: 'CatSecurity' });
  await sleep(1500);
  shot(win.pid, 'windows-security.png');
  uia(win.pid, 'close');
  await Promise.race([new Promise((r) => win.on('exit', r)), sleep(8000)]);

  // ---------------------------------------------------------------- macOS / Linux app (same window on every system)
  const gui = spawn(guiExe, ['--data-dir', path.join(work, 'gui')], { stdio: 'ignore' });
  procs.push(gui);
  await waitFor(() => /http:\/\//.test(uia(gui.pid, 'names')), 60000, 'desktop app');
  await sleep(1500);
  shot(gui.pid, 'desktop-app-connect.png');
} finally {
  for (const p of procs) if (p.exitCode === null) { try { uia(p.pid, 'close'); } catch { } }
  await sleep(4000);
  for (const p of procs) if (p.exitCode === null) p.kill();
  await browser.close();
  try { fs.rmSync(work, { recursive: true, force: true }); } catch { /* a log file may still be closing */ }
}
