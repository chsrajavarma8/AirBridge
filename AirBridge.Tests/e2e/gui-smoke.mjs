// End-to-end test of the AirBridge desktop app for macOS/Linux (AirBridge.Gui), run on Windows:
// starts the real window, drives it only through its visible controls (Windows UI Automation),
// pairs a WebKit "iPhone" and moves encrypted files both ways.
//   node gui-smoke.mjs [path-to-AirBridge-executable]
import { execFileSync, spawn } from 'node:child_process';
import { createHash, randomFillSync } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { devices, webkit } from 'playwright';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..', '..');
const exe = process.argv[2] ?? path.join(root, 'AirBridge.Gui', 'bin', 'Release', 'net10.0', 'AirBridge.exe');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'airbridge-gui-'));
const data = path.join(work, 'data');
const received = path.join(work, 'received');
fs.mkdirSync(received);
fs.mkdirSync(path.join(here, 'artifacts'), { recursive: true });
const sha = (p) => createHash('sha256').update(fs.readFileSync(p)).digest('hex');
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const app = spawn(exe, ['--data-dir', data], { stdio: 'ignore' });
const uia = (Action, { Name = '', Value = '', TimeoutMs = 15000 } = {}) =>
  execFileSync('powershell', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(here, 'uia.ps1'),
    '-ProcessId', String(app.pid), '-Action', Action, '-Name', Name, '-Value', Value, '-TimeoutMs', String(TimeoutMs)],
  { encoding: 'utf8' }).trim();
const click = (name) => { console.log(`  click "${name}"`); return uia('invoke', { Name: name }); };
const names = () => uia('names');
const waitName = async (re, ms = 30000) => {
  const t = Date.now();
  while (Date.now() - t < ms) {
    const m = names().split(/\r?\n/).map((l) => l.match(re)).find(Boolean);
    if (m) return m;
    await sleep(300);
  }
  throw new Error(`window never showed ${re}`);
};
const waitFile = async (f, ms = 60000) => {
  const t = Date.now();
  while (Date.now() - t < ms) { if (fs.existsSync(f)) return; await sleep(300); }
  throw new Error(`${path.basename(f)} never arrived`);
};
const results = [];
const check = async (name, fn) => {
  try { const d = await fn(); results.push(['PASS', name, d ?? '']); }
  catch (e) { results.push(['FAIL', name, e.message.split('\n')[0]]); throw e; }
};

const browser = await webkit.launch();
const phone = await browser.newContext({ ...devices['iPhone 15'], acceptDownloads: true });
const page = await phone.newPage();
try {
  let url;
  await check('Window opens, starts sharing and shows a private LAN address', async () => {
    url = (await waitName(/^Text\t(http:\/\/\S+)$/, 60000))[1];
    if (!/^http:\/\/(10|192\.168|172\.(1[6-9]|2\d|3[01]))\./.test(url)) throw new Error(`not a private address: ${url}`);
    await waitName(/^Button\tStop Sharing$/);
    return url;
  });

  await check('Settings: choose the received-files folder with the folder picker', async () => {
    click('Settings');
    click('Change…');
    uia('pickFile', { Value: received, TimeoutMs: 20000 });
    await waitName(new RegExp('^Text\\t' + received.replace(/[\\.]/g, (c) => '\\' + c) + '$'));
    click('Connect');
    return received;
  });

  await check('Pairing: same code on both screens, the computer must confirm', async () => {
    await page.goto(url);
    await page.click('[data-testid=pair-start]', { timeout: 20000 });
    await page.waitForSelector('[data-testid=pair-code]', { timeout: 20000 });
    const phoneCode = (await page.textContent('[data-testid=pair-code]')).replace(/\D/g, '');
    const m = await waitName(/^Text\t(\d{3}) (\d{3})$/);
    const appCode = m[1] + m[2];
    if (phoneCode !== appCode) throw new Error(`${phoneCode} != ${appCode}`);
    await page.click('[data-testid=pair-confirm]');
    await sleep(1500);
    if (await page.$('[data-testid=send-card]')) throw new Error('paired before the computer confirmed');
    click('Codes match – confirm');
    await page.waitForSelector('[data-testid=send-card]', { timeout: 15000 });
    const enc = await page.textContent('[data-testid=enc-status]');
    if (!/Encrypted/.test(enc)) throw new Error(`phone shows "${enc}"`);
    return `code ${appCode}, phone shows "${enc.trim()}"`;
  });

  await check('Phone → computer: encrypted, accepted in the window, SHA-256 matches', async () => {
    const f = path.join(work, 'from phone ✓.bin');
    fs.writeFileSync(f, randomFillSync(Buffer.alloc(3 * 1024 * 1024 + 17)));
    await page.setInputFiles('[data-testid=file-input]', f);
    await page.click('[data-testid=send-button]');
    await waitName(/wants to send 1 file \(/);
    if (fs.existsSync(path.join(received, 'from phone ✓.bin'))) throw new Error('saved before anyone accepted');
    await waitName(/^Text\t• {2}from phone ✓\.bin$/);
    click('Accept');
    const saved = path.join(received, 'from phone ✓.bin');
    await waitFile(saved);
    await sleep(500);
    if (sha(saved) !== sha(f)) throw new Error('SHA mismatch');
    return 'saved and verified';
  });

  await check('Computer → phone: chosen with the file picker, encrypted, SHA-256 matches', async () => {
    const f = path.join(work, 'to-phone.pdf');
    fs.writeFileSync(f, randomFillSync(Buffer.alloc(2 * 1024 * 1024 + 5)));
    click('Send');
    click('Choose files…');
    uia('pickFile', { Value: f, TimeoutMs: 20000 });
    await waitName(/^Text\tTo .+:  to-phone\.pdf$/);
    await page.click('[data-testid=accept-offer]', { timeout: 30000 });
    await page.waitForSelector('[data-testid=save-download]', { timeout: 60000 });
    const [dl] = await Promise.all([page.waitForEvent('download'), page.click('[data-testid=save-download]')]);
    if (sha(await dl.path()) !== sha(f)) throw new Error('SHA mismatch');
    await waitName(/^Text\tDone – SHA-256 verified/);
    return dl.suggestedFilename();
  });

  await check('Turning encryption off needs the warning; keeping it on changes nothing', async () => {
    uia('toggle', { Name: 'Encrypt', Value: 'off' });
    await waitName(/^Text\tTurn off encryption\?$/);
    click('Keep encryption on');
    await sleep(800);
    const n = names();
    if (!/Encrypted/.test(n) || /Encryption off/.test(n)) throw new Error('encryption changed without confirming');
    uia('toggle', { Name: 'Encrypt', Value: 'off' });
    await waitName(/^Text\tTurn off encryption\?$/);
    click('Turn off');
    await waitName(/^Text\tEncryption off$/);
    uia('toggle', { Name: 'Encrypt', Value: 'on' });
    await waitName(/Encrypted$/);
    return 'warning shown; off and back on';
  });

  await check('App PIN is set and stored only as a hash in encrypted settings', async () => {
    click('Settings');
    click('Set a PIN…');
    uia('typeInDialogEdit', { Name: '0', Value: '4821' });
    click('OK');
    await waitName(/^Text\tType the same PIN again\.$/);
    uia('typeInDialogEdit', { Name: '0', Value: '4821' });
    click('OK');
    await waitName(/^Button\tRemove PIN$/);
    const raw = fs.readFileSync(path.join(data, 'settings.json'));
    if (raw.subarray(0, 4).toString() !== 'ABP1') throw new Error('settings.json is plain');
    if (raw.includes('pbkdf2') || raw.includes('4821') || raw.includes('PinHash')) throw new Error('PIN data readable');
    click('Remove PIN');
    await waitName(/^Button\tSet a PIN…$/);
    return 'settings.json protected';
  });

  await check('Devices: the paired phone is listed and can be forgotten', async () => {
    click('Devices');
    await waitName(/^Text\tConnected$/);
    click('Forget device');
    await waitName(/^Text\tForget .+\?$/);
    click('Forget');
    await waitName(/^Text\tNo paired devices\.$/);
    return 'forgotten';
  });

  await check('Stop Sharing stops the server', async () => {
    click('Stop Sharing');
    await waitName(/^Button\tStart Sharing$/);
    const r = await fetch(`${url}/api/health`).catch(() => null);
    if (r?.ok) throw new Error('server still answering');
    return 'server stopped';
  });
} catch {
  await page.screenshot({ path: path.join(here, 'artifacts', 'gui-smoke-phone.png') }).catch(() => {});
  try { fs.writeFileSync(path.join(here, 'artifacts', 'gui-smoke-names.txt'), names()); } catch { }
} finally {
  try { uia('close'); } catch { }
  await Promise.race([new Promise((r) => app.on('exit', r)), sleep(15000)]);
  results.push(app.exitCode !== null
    ? ['PASS', 'Closing the window stops sharing and quits', `exit code ${app.exitCode}`]
    : ['FAIL', 'Closing the window stops sharing and quits', 'still running 15 s after closing']);
  if (app.exitCode === null) app.kill();
  try {
    const sessions = fs.readFileSync(path.join(data, 'sessions.json'));
    results.push(sessions.subarray(0, 4).toString() === 'ABP1' && !sessions.includes('iPhone')
      ? ['PASS', 'Trusted-device list is encrypted at rest', 'sessions.json protected']
      : ['FAIL', 'Trusted-device list is encrypted at rest', 'sessions.json readable']);
  } catch (e) { results.push(['FAIL', 'Trusted-device list is encrypted at rest', e.message]); }
  await browser.close();
  console.log('\nSummary');
  for (const [s, n, d] of results) console.log(`  ${s}  ${n}${d ? ' – ' + d : ''}`);
  console.log(`  app exit code: ${app.exitCode}`);
  fs.rmSync(work, { recursive: true, force: true });
  process.exitCode = results.every((r) => r[0] === 'PASS') && results.length === 11 ? 0 : 1;
}
