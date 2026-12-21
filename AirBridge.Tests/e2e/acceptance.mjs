// AirBridge acceptance test (spec items 1–21).
//
// Runs the real AirBridge.exe (built Debug or Release output) with an isolated data folder,
// drives its window through Windows UI Automation (uia.ps1), and plays the iPhone with
// Playwright WebKit (iPhone device emulation) over this laptop's real Wi-Fi address.
//
//   node acceptance.mjs [path\to\AirBridge.exe]
//
// Items that cannot be automated honestly (the notification-area menu) are reported as MANUAL.
import { execFileSync, spawn } from 'node:child_process';
import { createHash, randomFillSync } from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import jsQR from 'jsqr';
import { PNG } from 'pngjs';
import { devices, webkit } from 'playwright';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..', '..');
const exe =
  process.argv[2] ??
  [
    path.join(root, 'AirBridge.Desktop', 'bin', 'x64', 'Release', 'net10.0-windows10.0.22621.0', 'win-x64', 'AirBridge.exe'),
    path.join(root, 'AirBridge.Desktop', 'bin', 'x64', 'Debug', 'net10.0-windows10.0.22621.0', 'win-x64', 'AirBridge.exe'),
  ].find((p) => fs.existsSync(p));
if (!exe || !fs.existsSync(exe)) throw new Error('AirBridge.exe not found – build AirBridge.Desktop first');

const PORT = 8791;
const LARGE = Number(process.env.AIRBRIDGE_E2E_LARGE_MB ?? 700) * 1024 * 1024;
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'airbridge-e2e-'));
const dataDir = path.join(work, 'data');
const downloads = path.join(work, 'received');
const src = path.join(work, 'src');
const shots = path.join(here, 'artifacts');
for (const d of [dataDir, downloads, src, shots]) fs.mkdirSync(d, { recursive: true });

const results = [];
const record = (n, name, status, detail = '') => {
  results.push({ n, name, status, detail });
  console.log(`${status.padEnd(6)} ${String(n).padStart(2)}. ${name}${detail ? ' – ' + detail : ''}`);
};

// ------------------------------------------------------------------ helpers

function lanIp() {
  const all = Object.entries(os.networkInterfaces()).flatMap(([name, list]) =>
    (list ?? []).filter((a) => a.family === 'IPv4' && !a.internal).map((a) => ({ name, address: a.address })),
  );
  const priv = all.filter((a) => /^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)/.test(a.address) && !/vethernet|virtual|vmware|wsl/i.test(a.name));
  return (priv.find((a) => /wi-?fi|wlan|wireless/i.test(a.name)) ?? priv[0])?.address;
}

let appPid = 0;
function uia(action, { id = '', name = '', value = '', timeout = 15000 } = {}) {
  const args = ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(here, 'uia.ps1'), '-ProcessId', String(appPid), '-Action', action, '-TimeoutMs', String(timeout)];
  if (id) args.push('-Id', id);
  if (name) args.push('-Name', name);
  if (value) args.push('-Value', value);
  return execFileSync('powershell.exe', args, { encoding: 'utf8', timeout: timeout + 20000 }).trim();
}
const exists = (id, timeout = 3000) => uia('exists', { id, timeout }) === 'true';

function shot(file) {
  try {
    execFileSync('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(here, 'shot.ps1'), '-ProcessId', String(appPid), '-Out', path.join(shots, file)], { encoding: 'utf8' });
  } catch {
    /* window hidden */
  }
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function waitFor(cond, timeout = 20000, what = 'condition') {
  const end = Date.now() + timeout;
  for (;;) {
    const v = await cond();
    if (v) return v;
    if (Date.now() > end) throw new Error(`Timed out waiting for ${what}`);
    await sleep(250);
  }
}

function makeFile(name, size) {
  const p = path.join(src, name);
  const fd = fs.openSync(p, 'w');
  const buf = Buffer.alloc(8 * 1024 * 1024);
  const h = createHash('sha256');
  for (let left = size; left > 0; ) {
    const n = Math.min(left, buf.length);
    randomFillSync(buf, 0, n);
    fs.writeSync(fd, buf, 0, n);
    h.update(buf.subarray(0, n));
    left -= n;
  }
  fs.closeSync(fd);
  return { path: p, sha: h.digest('hex'), size };
}

function sha256File(p) {
  const h = createHash('sha256');
  const fd = fs.openSync(p, 'r');
  const buf = Buffer.alloc(8 * 1024 * 1024);
  let n;
  while ((n = fs.readSync(fd, buf, 0, buf.length, null)) > 0) h.update(buf.subarray(0, n));
  fs.closeSync(fd);
  return h.digest('hex');
}

// settings.json is encrypted for the current Windows user (DPAPI); decrypt it the same way the app does.
const settingsJson = () => {
  const file = path.join(dataDir, 'settings.json').replace(/'/g, "''");
  const ps =
    "Add-Type -AssemblyName System.Security; $b=[IO.File]::ReadAllBytes('" + file + "'); " +
    "if ([Text.Encoding]::ASCII.GetString($b,0,4) -ne 'ABP1') { [Console]::Out.Write([Text.Encoding]::UTF8.GetString($b)); exit } " +
    "$e=[Text.Encoding]::UTF8.GetBytes('AirBridge local data v1'); " +
    "$p=[Security.Cryptography.ProtectedData]::Unprotect($b[4..($b.Length-1)],$e,'CurrentUser'); [Console]::Out.Write([Text.Encoding]::UTF8.GetString($p))";
  return JSON.parse(execFileSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', ps], { encoding: 'utf8' }));
};
const settingsRawIsProtected = () => fs.readFileSync(path.join(dataDir, 'settings.json')).subarray(0, 4).toString('ascii') === 'ABP1';
const settingsSaved = (pred) => waitFor(() => { try { return pred(settingsJson()); } catch { return false; } }, 8000, 'settings to be saved');
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
const portOpen = (host, port) =>
  new Promise((resolve) => {
    const s = net.connect({ host, port, timeout: 1500 }, () => { s.destroy(); resolve(true); });
    s.on('error', () => resolve(false));
    s.on('timeout', () => { s.destroy(); resolve(false); });
  });

async function step(n, name, fn) {
  try {
    const detail = await fn();
    record(n, name, 'PASS', detail ?? '');
  } catch (e) {
    record(n, name, 'FAIL', e.message.split('\n')[0]);
  }
}

const openSettings = (cat) => {
  if (!exists('SettingsCategories', 500)) uia('invoke', { id: 'SettingsButton' });
  uia('invoke', { id: cat });
};
const goHome = () => { while (exists('BackButton', 500) && uia('visible', { id: 'BackButton' }) === 'true') uia('invoke', { id: 'BackButton' }); };

// ------------------------------------------------------------------ run

const ip = lanIp();
if (!ip) throw new Error('No private IPv4 (Wi-Fi/LAN) address – connect to a network first');
const base = `http://${ip}:${PORT}`;
fs.writeFileSync(
  path.join(dataDir, 'settings.json'),
  JSON.stringify({ DownloadDir: downloads, Port: PORT, InPageLimitMb: 16, Language: 'en', AutoStartServer: true, AutoEnablePairing: true, RememberWindowPlacement: false, TrayHintShown: true, Backdrop: 'Mica' }),
);
console.log(`AirBridge acceptance – ${exe}\nLaptop address ${base}, work folder ${work}\n`);

const env = { ...process.env, AIRBRIDGE_DATA_DIR: dataDir };
const app = spawn(exe, [], { env, stdio: 'ignore', detached: false });
appPid = app.pid;
const browser = await webkit.launch();
const phone = await browser.newContext({ ...devices['iPhone 15'], acceptDownloads: true });
const page = await phone.newPage();
let fatal = null;

try {
  await step(1, 'Windows app launches', async () => {
    await waitFor(async () => (await fetch(`${base}/api/health`).catch(() => null))?.ok, 30000, 'server health');
    await waitFor(() => exists('QrCode', 1000), 20000, 'home screen');
    shot('01-home.png');
    return `native WinUI 3 window, server on ${base}`;
  });

  await step(2, 'QR code is displayed and encodes the URL', async () => {
    const url = uia('text', { id: 'UrlText' });
    if (url !== base) throw new Error(`URL box shows ${url}`);
    const png = PNG.sync.read(fs.readFileSync(path.join(shots, '01-home.png')));
    const qr = jsQR(new Uint8ClampedArray(png.data), png.width, png.height);
    if (!qr) throw new Error('could not decode a QR code from the window');
    if (qr.data !== base) throw new Error(`QR encodes ${qr.data}`);
    return `decoded "${qr.data}" from a screenshot`;
  });

  await step(3, 'iPhone Safari connects through the browser', async () => {
    await page.goto(base);
    await page.waitForSelector('[data-testid=pair-start]');
    const title = await page.textContent('[data-testid=pair-title]');
    await page.screenshot({ path: path.join(shots, '03-phone-pair.png') });
    return title.trim();
  });

  let phoneCode = '';
  await step(4, 'Both devices show the same 6-digit code', async () => {
    await page.fill('#device-name', 'E2E iPhone');
    await page.click('[data-testid=pair-start]');
    await page.waitForSelector('[data-testid=pair-code]');
    phoneCode = (await page.textContent('[data-testid=pair-code]')).replace(/\D/g, '');
    const desk = uia('text', { id: 'PairingCode' }).replace(/\D/g, '');
    shot('04-desktop-code.png');
    await page.screenshot({ path: path.join(shots, '04-phone-code.png') });
    if (!/^\d{6}$/.test(phoneCode) || desk !== phoneCode) throw new Error(`phone ${phoneCode} vs laptop ${desk}`);
    return phoneCode;
  });

  await step(5, 'Pairing completes only after both confirm', async () => {
    await page.click('[data-testid=pair-confirm]');
    await sleep(1500);
    if (await page.$('[data-testid=send-card]')) throw new Error('phone paired before the laptop confirmed');
    if (exists('ChooseFilesButton', 500)) throw new Error('Send UI before pairing');
    uia('invoke', { id: 'ConfirmPairingButton' });
    await page.waitForSelector('[data-testid=send-card]', { timeout: 15000 });
    await waitFor(() => uia('text', { id: 'DeviceState' }) === 'Connected', 15000, 'Connected on laptop');
    await waitFor(() => exists('ChooseFilesButton', 1000), 10000, 'Send Files UI');
    shot('05-desktop-connected.png');
    await page.screenshot({ path: path.join(shots, '05-phone-connected.png') });
    const status = uia('text', { id: 'ConnectionStatus' });
    // Encrypted by default, shown on both devices.
    const lap = uia('text', { id: 'EncryptionStatus' });
    if (lap !== 'Encrypted') throw new Error(`laptop encryption status "${lap}"`);
    const ph = await page.textContent('[data-testid=enc-status]');
    if (!/Encrypted/.test(ph ?? '')) throw new Error(`phone encryption status "${ph}"`);
    // Nothing the phone stores is a bearer token; only the device id and the never-transmitted credential.
    const stored = await page.evaluate(() => Object.keys(localStorage));
    if (stored.includes('airbridge.session.v1')) throw new Error('legacy token stored');
    return `laptop header: "${status}", encryption on both devices`;
  });

  const small = makeFile('E2E Résumé 写真 🎉.bin', 5 * 1024 * 1024 + 123);
  let sentToLaptop = null;
  await step(6, 'Files transfer in both directions', async () => {
    // iPhone -> Windows (manual accept)
    await page.setInputFiles('[data-testid=file-input]', small.path);
    await page.click('[data-testid=send-button]');
    uia('invoke', { id: 'AcceptOfferButton', timeout: 20000 });
    const dest = path.join(downloads, path.basename(small.path));
    await waitFor(() => fs.existsSync(dest) && fs.statSync(dest).size === small.size, 60000, 'file on laptop');
    sentToLaptop = dest;
    // Windows -> iPhone (native file picker on the laptop, in-page download + verify on the phone)
    const back = makeFile('From laptop – ñ.pdf', 3 * 1024 * 1024 + 7);
    uia('invoke', { id: 'ChooseFilesButton' });
    uia('pickFile', { value: back.path, timeout: 20000 });
    await page.click('[data-testid=accept-offer]', { timeout: 30000 });
    await page.waitForSelector('[data-testid=save-download]', { timeout: 60000 });
    const [dl] = await Promise.all([page.waitForEvent('download'), page.click('[data-testid=save-download]')]);
    const got = await dl.path();
    const sha = sha256File(got);
    if (sha !== back.sha) throw new Error('phone copy differs');
    await page.screenshot({ path: path.join(shots, '06-phone-received.png') });
    return `phone→laptop ${small.size} B, laptop→phone ${back.size} B (${dl.suggestedFilename()})`;
  });

  await step(8, 'Files are saved to the configured folder', async () => {
    if (!sentToLaptop?.startsWith(downloads)) throw new Error('not saved');
    await waitFor(() => exists('SavedBanner', 500), 10000, '"File Saved Successfully" banner');
    shot('08-saved-banner.png');
    return sentToLaptop;
  });

  await step(9, 'SHA-256 of sent and received files match', async () => {
    const got = sha256File(sentToLaptop);
    if (got !== small.sha) throw new Error(`${got} != ${small.sha}`);
    return small.sha.slice(0, 16) + '…';
  });

  await step(7, 'Quick Save receives without asking', async () => {
    openSettings('CatFiles');
    uia('toggle', { id: 'QuickSaveToggle', value: 'on' });
    await settingsSaved((s) => s.QuickSave === true);
    goHome();
    await page.waitForSelector('[data-testid=quick-save-status] >> text=Quick Save is on', { timeout: 10000 });
    const q = makeFile('quick-save.jpg', 2 * 1024 * 1024);
    await page.setInputFiles('[data-testid=file-input]', q.path);
    await page.click('[data-testid=send-button]');
    const dest = path.join(downloads, 'quick-save.jpg');
    await waitFor(() => fs.existsSync(dest) && sha256File(dest) === q.sha, 60000, 'quick-saved file');
    return 'saved and verified with no accept prompt';
  });

  await step(10, 'Large files transfer (streamed, verified)', async () => {
    const big = makeFile('large-video.mov', LARGE);
    const t0 = Date.now();
    await page.setInputFiles('[data-testid=file-input]', big.path);
    await page.click('[data-testid=send-button]');
    const dest = path.join(downloads, 'large-video.mov');
    await waitFor(() => fs.existsSync(dest) && fs.statSync(dest).size === big.size, 15 * 60000, 'large upload');
    if (sha256File(dest) !== big.sha) throw new Error('large upload SHA mismatch');
    const up = ((big.size / 1048576) / ((Date.now() - t0) / 1000)).toFixed(0);
    // Encrypted files are decrypted inside Safari, so above the in-page limit the laptop refuses
    // to send them encrypted and says why.
    uia('invoke', { id: 'ChooseFilesButton' });
    uia('pickFile', { value: big.path, timeout: 20000 });
    await sleep(1500);
    if (await page.$('[data-testid=offer] >> text=large-video.mov')) throw new Error('large file offered encrypted above the limit');
    // Turning encryption off needs an explicit warning on the laptop, and the phone's own switch.
    uia('toggle', { id: 'EncryptToggle', value: 'off' });
    uia('invoke', { name: 'Turn off', timeout: 10000 });
    await settingsSaved((s) => s.RequireEncryption === false);
    page.once('dialog', (d) => void d.accept());
    await page.click('[data-testid=encrypt-switch] [role=switch]');
    await page.waitForSelector('[data-testid=enc-status] >> text=Not encrypted', { timeout: 10000 });
    // Plain and above the limit: Safari's download manager fetches it through a one-time link.
    const t1 = Date.now();
    uia('invoke', { id: 'ChooseFilesButton' });
    uia('pickFile', { value: big.path, timeout: 20000 });
    const offer = page.locator('[data-testid=offer]', { hasText: 'large-video.mov' });
    await offer.waitFor({ timeout: 120000 });
    const [dl] = await Promise.all([page.waitForEvent('download', { timeout: 120000 }), offer.locator('button', { hasText: 'Download' }).click()]);
    const got = await dl.path();
    if (sha256File(got) !== big.sha) throw new Error('large download SHA mismatch');
    const down = ((big.size / 1048576) / ((Date.now() - t1) / 1000)).toFixed(0);
    // Back to encrypted.
    await page.click('[data-testid=encrypt-switch] [role=switch]');
    uia('toggle', { id: 'EncryptToggle', value: 'on' });
    await settingsSaved((s) => s.RequireEncryption === true);
    await page.waitForSelector('[data-testid=enc-status] >> text=Encrypted', { timeout: 10000 });
    return `${(big.size / 1048576).toFixed(0)} MB each way, ~${up} MB/s up (encrypted), ~${down} MB/s down (unencrypted, after the warning)`;
  });

  await step(11, 'Theme selection works', async () => {
    openSettings('CatAppearance');
    uia('select', { id: 'ThemeCombo', value: 'Light' });
    await settingsSaved((s) => s.Theme === 'Light');
    shot('11-light.png');
    uia('select', { id: 'ThemeCombo', value: 'Dark' });
    await settingsSaved((s) => s.Theme === 'Dark');
    shot('11-dark.png');
    return 'Light and Dark applied (see artifacts)';
  });

  await step(12, 'Custom accent colour works', async () => {
    uia('invoke', { name: 'Violet' });
    await settingsSaved((s) => s.AccentColor === '#8764B8');
    shot('12-accent-violet.png');
    uia('toggle', { id: 'CustomAccentToggle', value: 'on' });
    return 'AccentColor = #8764B8';
  });

  await step(19, 'Animations can be turned off', async () => {
    uia('toggle', { id: 'AnimationsToggle', value: 'off' });
    await settingsSaved((s) => s.Animations === false);
    uia('toggle', { id: 'AnimationsToggle', value: 'on' });
    await settingsSaved((s) => s.Animations === true);
    return 'toggled off and on, persisted';
  });

  await step(13, 'Language switching works (laptop and phone)', async () => {
    openSettings('CatLanguage');
    try {
      uia('select', { id: 'LanguageCombo', value: 'తెలుగు (Telugu)' });
      await settingsSaved((s) => s.Language === 'te');
      if (uia('exists', { name: 'రూపం', timeout: 5000 }) !== 'true') throw new Error('laptop UI not in Telugu');
      await page.waitForSelector('text=ల్యాప్‌టాప్‌కు పంపండి', { timeout: 10000 });
      shot('13-telugu.png');
      await page.screenshot({ path: path.join(shots, '13-phone-telugu.png') });
      uia('select', { id: 'LanguageCombo', value: 'हिन्दी (Hindi)' });
      await settingsSaved((s) => s.Language === 'hi');
      if (uia('exists', { name: 'रूप-रंग', timeout: 5000 }) !== 'true') throw new Error('laptop UI not in Hindi');
      await page.waitForSelector('text=लैपटॉप पर भेजें', { timeout: 10000 });
      shot('13-hindi.png');
    } finally {
      uia('select', { id: 'LanguageCombo', value: 'English' });
      await settingsSaved((s) => s.Language === 'en');
    }
    if (uia('exists', { name: 'Appearance', timeout: 5000 }) !== 'true') throw new Error('did not switch back to English');
    return 'English → Telugu → Hindi → English, instantly on both devices';
  });

  await step(20, 'Legal pages are accessible', async () => {
    openSettings('CatAbout');
    uia('invoke', { id: 'PrivacyLink' });
    await waitFor(() => exists('LegalDocument', 1000), 10000, 'privacy page');
    shot('20-privacy.png');
    uia('invoke', { id: 'BackButton' });
    for (const d of ['terms', 'cookies', 'licenses']) {
      const r = await fetch(`${base}/legal/${d}.md`);
      if (!r.ok) throw new Error(`/legal/${d}.md → ${r.status}`);
    }
    await page.click('text=Privacy');
    await page.waitForSelector('text=Privacy Policy', { timeout: 10000 });
    await page.screenshot({ path: path.join(shots, '20-phone-privacy.png') });
    await page.click('[aria-label=Close]');
    return 'laptop (About, Privacy, Terms, Cookies, Licenses) and phone';
  });

  await step(18, 'Windows startup registration (no duplicates)', async () => {
    openSettings('CatStartup');
    uia('toggle', { id: 'LaunchAtLoginToggle', value: 'on' });
    uia('toggle', { id: 'LaunchAtLoginToggle', value: 'off' });
    uia('toggle', { id: 'LaunchAtLoginToggle', value: 'on' });
    const out = execFileSync('reg.exe', ['query', 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run'], { encoding: 'utf8' });
    const lines = out.split(/\r?\n/).filter((l) => /AirBridge/i.test(l));
    uia('toggle', { id: 'LaunchAtLoginToggle', value: 'off' });
    const after = execFileSync('reg.exe', ['query', 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run'], { encoding: 'utf8' });
    if (lines.length !== 1 || !lines[0].includes('--minimized') || !lines[0].includes(exe)) throw new Error(`Run entries: ${JSON.stringify(lines)}`);
    if (/AirBridge/i.test(after)) throw new Error('entry not removed');
    return `one entry: ${lines[0].trim().replace(/\s{2,}/g, ' ')}; removed when turned off`;
  });

  await step(14, 'PIN protection works', async () => {
    openSettings('CatSecurity');
    uia('invoke', { id: 'SetPinButton' });
    uia('typeInDialogEdit', { name: '0', value: '4821' });
    uia('typeInDialogEdit', { name: '1', value: '4821' });
    uia('invoke', { name: 'Save' });
    await settingsSaved((s) => typeof s.PinHash === 'string' && s.PinHash.startsWith('pbkdf2-sha256$'));
    if (JSON.stringify(settingsJson()).includes('4821')) throw new Error('PIN stored in clear');
    if (!settingsRawIsProtected()) throw new Error('settings.json is not encrypted at rest');
    goHome();
    // Hiding the window locks the app again.
    uia('close');
    await sleep(800);
    spawn(exe, [], { env, stdio: 'ignore' });
    await waitFor(() => Number(uia('windowCount')) > 0, 15000, 'window to reopen');
    uia('invoke', { id: 'SettingsButton' });
    if (!exists('PinBox', 5000)) throw new Error('no PIN prompt');
    uia('typeInDialogEdit', { name: '0', value: '0000' });
    uia('invoke', { name: 'Unlock' });
    await sleep(500);
    if (exists('SettingsCategories', 800)) throw new Error('wrong PIN accepted');
    shot('14-pin-wrong.png');
    uia('typeInDialogEdit', { name: '0', value: '4821' }); // replaces the wrong PIN
    uia('invoke', { name: 'Unlock' });
    await waitFor(() => exists('SettingsCategories', 500), 8000, 'settings after correct PIN');
    goHome();
    return 'PBKDF2 hash stored; wrong PIN refused; correct PIN opens Settings';
  });

  await step(15, 'Close button minimizes to the tray', async () => {
    uia('close');
    await sleep(1000);
    if (!alive(appPid)) throw new Error('process exited');
    if (Number(uia('windowCount')) !== 0) throw new Error('window still visible');
    return 'window hidden, process running';
  });

  await step(16, 'Server keeps running while in the tray', async () => {
    const r = await fetch(`${base}/api/health`);
    if (!r.ok) throw new Error('health failed');
    const s = await page.textContent('[data-testid=conn-status]');
    if (!/Connected/.test(s)) throw new Error(`phone shows ${s}`);
    const t = makeFile('while-hidden.txt', 64 * 1024);
    await page.setInputFiles('[data-testid=file-input]', t.path);
    await page.click('[data-testid=send-button]');
    const dest = path.join(downloads, 'while-hidden.txt');
    await waitFor(() => fs.existsSync(dest) && sha256File(dest) === t.sha, 30000, 'file while hidden (Quick Save)');
    spawn(exe, [], { env, stdio: 'ignore' });
    await waitFor(() => Number(uia('windowCount')) > 0, 15000, 'window to reopen from a second launch');
    return 'phone stayed connected and a file was received while hidden; second launch reopened the window';
  });

  record(17, 'Tray menu actions work', 'MANUAL', 'the notification-area icon/menu is outside the app window and not reachable by UI Automation without simulating the shell; verify by right-clicking the tray icon');

  await step(21, 'Exit fully stops the application', async () => {
    const child = spawn(exe, ['--exit'], { env, stdio: 'ignore' });
    await new Promise((r) => child.on('exit', r));
    await waitFor(() => !alive(appPid), 20000, 'AirBridge process to exit');
    if (await portOpen(ip, PORT)) throw new Error('port still open');
    const partial = path.join(downloads, '.airbridge-partial');
    const leftovers = fs.existsSync(partial) ? fs.readdirSync(partial) : [];
    if (leftovers.length) throw new Error(`partial files left: ${leftovers}`);
    await page.waitForSelector('[data-testid=conn-status] >> text=/Reconnecting|not reachable|Connecting/', { timeout: 30000 });
    return 'process gone, port closed, phone notices and starts reconnecting';
  });
} catch (e) {
  fatal = e;
} finally {
  await browser.close().catch(() => undefined);
  if (alive(appPid)) try { process.kill(appPid); } catch { /* ignore */ }
}

results.sort((a, b) => a.n - b.n);
console.log('\nSummary');
for (const r of results) console.log(`  ${r.status.padEnd(6)} ${String(r.n).padStart(2)}. ${r.name}`);
if (fatal) console.log('\nAborted:', fatal);
console.log(`\nScreenshots: ${shots}`);
if (!results.some((r) => r.status === "FAIL")) fs.rmSync(work, { recursive: true, force: true }); else console.log(`Kept ${work} (logs in data\\logs)`);
process.exitCode = results.some((r) => r.status === 'FAIL') || fatal ? 1 : 0;
