// End-to-end test of the terminal app (AirBridge.Host): starts it, drives it through its own
// commands on stdin, pairs a WebKit "iPhone" and moves encrypted files both ways.
//   node host-smoke.mjs [path-to-airbridge-executable]
import { spawn } from 'node:child_process';
import { createHash, randomFillSync } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { devices, webkit } from 'playwright';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..', '..');
const exe = process.argv[2] ?? path.join(root, 'AirBridge.Host', 'bin', 'Debug', 'net10.0', process.platform === 'win32' ? 'airbridge.exe' : 'airbridge');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'airbridge-host-'));
const received = path.join(work, 'received');
fs.mkdirSync(received);
const PORT = 8795;
const sha = (p) => createHash('sha256').update(fs.readFileSync(p)).digest('hex');
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
let out = '';
const host = spawn(exe, ['--port', String(PORT), '--data-dir', path.join(work, 'data'), '--no-qr'], { stdio: ['pipe', 'pipe', 'pipe'] });
host.stdout.on('data', (d) => { out += d; process.stdout.write(d.toString().replace(/^/gm, '  host| ')); });
host.stderr.on('data', (d) => { out += d; });
const send = (cmd) => { console.log(`  >>> ${cmd}`); host.stdin.write(cmd + '\n'); };
const waitOut = async (re, ms = 20000) => {
  const t = Date.now();
  while (Date.now() - t < ms) { const m = out.match(re); if (m) return m; await sleep(100); }
  throw new Error(`timed out waiting for ${re}`);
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
  await check('Starts and prints the LAN address', async () => {
    url = (await waitOut(/Open on your phone:\s+(\S+)/))[1];
    if (!/^http:\/\/(10|192\.168|172\.(1[6-9]|2\d|3[01]))\./.test(url)) throw new Error(`not a private address: ${url}`);
    return url;
  });
  send(`folder ${received}`);
  await waitOut(/Received files go to/);

  await check('Pairing: both sides show the same code, laptop confirm required', async () => {
    await page.goto(url);
    await page.click('[data-testid=pair-start]', { timeout: 20000 });
    await page.waitForSelector('[data-testid=pair-code]', { timeout: 20000 });
    const phoneCode = (await page.textContent('[data-testid=pair-code]')).replace(/\D/g, '');
    const hostCode = (await waitOut(/Code: (\d{3}) (\d{3})/)).slice(1).join('');
    if (phoneCode !== hostCode) throw new Error(`${phoneCode} != ${hostCode}`);
    await page.click('[data-testid=pair-confirm]');
    await sleep(1200);
    if (await page.$('[data-testid=send-card]')) throw new Error('paired before the laptop confirmed');
    send('confirm 1');
    await page.waitForSelector('[data-testid=send-card]', { timeout: 15000 });
    await waitOut(/Paired with/);
    const enc = await page.textContent('[data-testid=enc-status]');
    if (!/Encrypted/.test(enc)) throw new Error(`phone shows "${enc}"`);
    return `code ${hostCode}, phone shows "${enc.trim()}"`;
  });

  await check('Phone → computer (encrypted, accepted in the terminal, SHA-256)', async () => {
    const f = path.join(work, 'from phone ✓.bin');
    fs.writeFileSync(f, randomFillSync(Buffer.alloc(3 * 1024 * 1024 + 17)));
    await page.setInputFiles('[data-testid=file-input]', f);
    await page.click('[data-testid=send-button]');
    await waitOut(/wants to send 1 file\(s\), [^,]+, encrypted/);
    send('accept 1');
    await waitOut(/Saved from phone ✓\.bin .*encrypted, SHA-256 verified/, 60000);
    if (sha(path.join(received, 'from phone ✓.bin')) !== sha(f)) throw new Error('SHA mismatch');
    return 'saved and verified';
  });

  await check('Computer → phone (encrypted, SHA-256)', async () => {
    const f = path.join(work, 'to-phone.pdf');
    fs.writeFileSync(f, randomFillSync(Buffer.alloc(2 * 1024 * 1024 + 5)));
    send(`send 1 "${f}"`);
    await waitOut(/Offered 1 file\(s\) \(encrypted\)/);
    await page.click('[data-testid=accept-offer]', { timeout: 30000 });
    await page.waitForSelector('[data-testid=save-download]', { timeout: 60000 });
    const [dl] = await Promise.all([page.waitForEvent('download'), page.click('[data-testid=save-download]')]);
    if (sha(await dl.path()) !== sha(f)) throw new Error('SHA mismatch');
    return dl.suggestedFilename();
  });

  await check('Settings are encrypted at rest', async () => {
    send('quicksave on');
    await waitOut(/Quick Save: on/);
    const raw = fs.readFileSync(path.join(work, 'data', 'settings.json'));
    if (raw.subarray(0, 4).toString() !== 'ABP1') throw new Error('settings.json is plain');
    if (raw.includes('QuickSave') || raw.includes(Buffer.from(received))) throw new Error('settings readable');
    return 'settings.json protected';
  });

  await check('Stop sharing ends the connection and the server', async () => {
    send('stop');
    await waitOut(/Sharing stopped/);
    const r = await fetch(`${url}/api/health`).catch(() => null);
    if (r?.ok) throw new Error('server still answering');
    return 'server stopped';
  });

  await check('Forget all devices', async () => {
    send('forget all');
    await waitOut(/All devices forgotten/);
    send('devices');
    await waitOut(/No paired devices/);
    return 'no devices left';
  });
} catch {
  await page.screenshot({ path: path.join(here, 'artifacts', 'host-smoke-failure.png') }).catch(() => {});
  console.log('phone page text:', (await page.textContent('body').catch(() => '')).slice(0, 400));
} finally {
  send('quit');
  await Promise.race([new Promise((r) => host.on('exit', r)), sleep(10000)]);
  if (host.exitCode === null) host.kill();
  try {
    const sessions = fs.readFileSync(path.join(work, 'data', 'sessions.json'));
    results.push(sessions.subarray(0, 4).toString() === 'ABP1' && !sessions.includes('iPhone')
      ? ['PASS', 'Trusted-device list is encrypted at rest', 'sessions.json protected']
      : ['FAIL', 'Trusted-device list is encrypted at rest', 'sessions.json readable']);
  } catch (e) { results.push(['FAIL', 'Trusted-device list is encrypted at rest', e.message]); }
  await browser.close();
  console.log('\nSummary');
  for (const [s, n, d] of results) console.log(`  ${s}  ${n}${d ? ' – ' + d : ''}`);
  console.log(`  host exit code: ${host.exitCode}`);
  fs.rmSync(work, { recursive: true, force: true });
  process.exitCode = results.every((r) => r[0] === 'PASS') && results.length === 8 ? 0 : 1;
}
