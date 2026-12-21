// Secure connection to the laptop (protocol v2, see e2e.ts and the laptop's SessionController).
//
// After pairing, the phone keeps only {deviceId, credential} in this browser's storage. The
// credential never crosses the network: each visit opens a fresh connection with new X25519 keys,
// both sides prove they hold the credential, and the resulting keys live only in memory. Every
// request is signed (no cookies or bearer tokens), JSON bodies and replies are encrypted, and a
// replayed or altered request is refused.
import {
  agree,
  b64,
  concat,
  fixedEquals,
  fromB64,
  hex,
  newKeyPair,
  open,
  openMac,
  openOkMac,
  randomBytes,
  requestSignature,
  rpcAd,
  seal,
  sessionKeys,
  sha256,
  transcript,
  utf8,
} from './e2e';

const KEY = 'airbridge.device.v2';

export interface StoredDevice {
  deviceId: string;
  credential: string;
}

export function loadDevice(): StoredDevice | null {
  try {
    localStorage.removeItem('airbridge.session.v1'); // protocol v1 bearer tokens are no longer accepted
    const raw = localStorage.getItem(KEY);
    const v = raw ? (JSON.parse(raw) as StoredDevice) : null;
    return v?.deviceId && fromB64(v.credential, 32) ? v : null;
  } catch {
    return null;
  }
}

export function saveDevice(d: StoredDevice | null): void {
  try {
    if (d) localStorage.setItem(KEY, JSON.stringify(d));
    else localStorage.removeItem(KEY);
  } catch {
    /* private mode: pairing lasts for this tab only */
  }
}

export class HttpError extends Error {
  constructor(
    readonly status: number,
    message: string,
    readonly body: Record<string, unknown> = {},
  ) {
    super(message);
  }
  get reason(): string | undefined {
    return typeof this.body.reason === 'string' ? this.body.reason : undefined;
  }
}

/** Keys of the current connection (memory only). */
export interface Channel {
  sid: string;
  auth: Uint8Array;
  p2l: Uint8Array;
  l2p: Uint8Array;
  approved: boolean;
  /** WebSocket message counters (strictly increasing per connection). */
  wsIn: number;
  wsOut: number;
}

let device: StoredDevice | null = loadDevice();
let channel: Channel | null = null;
let opening: Promise<Channel> | null = null;

export const getDevice = (): StoredDevice | null => device;
export const currentChannel = (): Channel | null => channel;

export function setDevice(d: StoredDevice | null): void {
  device = d;
  saveDevice(d);
  dropChannel();
}

/** Forgets the connection keys (they are overwritten, then released). */
export function dropChannel(): void {
  if (channel) {
    channel.auth.fill(0);
    channel.p2l.fill(0);
    channel.l2p.fill(0);
  }
  channel = null;
}

async function parse(res: Response): Promise<Record<string, unknown>> {
  try {
    return (await res.json()) as Record<string, unknown>;
  } catch {
    return {};
  }
}

/** Opens (or reuses) the secure connection. Rejects with HttpError 401 + reason when pairing is no longer valid. */
export function ensureChannel(): Promise<Channel> {
  if (channel) return Promise.resolve(channel);
  if (opening) return opening;
  opening = (async () => {
    const d = device;
    const cred = fromB64(d?.credential, 32);
    if (!d || !cred) throw new HttpError(401, 'Not paired', { reason: 'not-paired' });
    const { priv, pub } = newKeyPair();
    const n = randomBytes(16);
    const res = await fetch('/api/session/open', {
      method: 'POST',
      cache: 'no-store',
      credentials: 'omit',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ deviceId: d.deviceId, pk: b64(pub), nonce: b64(n), mac: b64(openMac(cred, d.deviceId, pub, n)) }),
    });
    const body = await parse(res);
    if (!res.ok) throw new HttpError(res.status, String(body.error ?? `Connection failed (${res.status})`), body);
    const sid = String(body.sid ?? '');
    const pkL = fromB64(body.pk as string, 32);
    const nL = fromB64(body.nonce as string, 16);
    if (!sid || !pkL || !nL) throw new HttpError(502, 'Invalid answer from the laptop');
    const th = transcript(d.deviceId, pub, n, pkL, nL);
    // The laptop proves it holds the same credential – an impostor on the network can't.
    if (!fixedEquals(fromB64(body.mac as string, 32), openOkMac(cred, th, sid)))
      throw new HttpError(502, 'The laptop could not prove its identity');
    const k = sessionKeys(agree(priv, pkL), cred, th);
    priv.fill(0);
    channel = { sid, auth: k.auth, p2l: k.p2l, l2p: k.l2p, approved: body.approved === true, wsIn: 0, wsOut: 0 };
    return channel;
  })().finally(() => {
    opening = null;
  });
  return opening;
}

/** Headers that authenticate a request whose body is streamed (file data) or absent. */
export function signedHeaders(ch: Channel, method: string, url: string): Record<string, string> {
  const nonce = b64(randomBytes(16));
  return {
    'X-AB-Sid': ch.sid,
    'X-AB-Nonce': nonce,
    'X-AB-Sig': requestSignature(ch.auth, method, url, nonce, '-'),
  };
}

const RETRYABLE = new Set(['no-session', 'bad-signature', 'replay']);

/**
 * Signed, encrypted JSON request. If the connection expired (idle, laptop restarted), a new one
 * is opened and the request is sent once more with fresh keys.
 */
export async function request<T = Record<string, unknown>>(method: string, url: string, body?: unknown): Promise<T> {
  for (let attempt = 0; ; attempt++) {
    const ch = await ensureChannel();
    try {
      return await send<T>(ch, method, url, body);
    } catch (e) {
      const err = e as HttpError;
      if (attempt === 0 && err.status === 401 && RETRYABLE.has(err.reason ?? '')) {
        if (channel === ch) dropChannel();
        continue;
      }
      throw err;
    }
  }
}

async function send<T>(ch: Channel, method: string, url: string, body?: unknown): Promise<T> {
  const nonce = b64(randomBytes(16));
  let raw: Uint8Array = new Uint8Array(0);
  if (body !== undefined) {
    const n = randomBytes(12);
    const c = seal(ch.p2l, n, utf8(JSON.stringify(body)), rpcAd(true, ch.sid, nonce));
    raw = utf8(JSON.stringify({ v: 2, n: b64(n), c: b64(c) }));
  }
  const res = await fetch(url, {
    method,
    cache: 'no-store',
    credentials: 'omit',
    headers: {
      ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
      'X-AB-Sid': ch.sid,
      'X-AB-Nonce': nonce,
      'X-AB-Sig': requestSignature(ch.auth, method, url, nonce, hex(sha256(raw))),
    },
    body: body !== undefined ? (raw as BodyInit) : undefined,
  });
  const data = openReply(ch, await parse(res), nonce);
  if (!res.ok) throw new HttpError(res.status, String(data.error ?? `Request failed (${res.status})`), data);
  if (data === UNSEALED) throw new HttpError(502, 'The laptop sent an unprotected reply');
  return data as T;
}

const UNSEALED: Record<string, unknown> = Object.freeze({});

/** Decrypts a sealed reply bound to this request. Error replies produced before decryption may be plain. */
export function openReply(ch: Channel, data: Record<string, unknown>, requestNonce: string): Record<string, unknown> {
  if (data.v === 2 && typeof data.c === 'string') {
    const n = fromB64(data.n as string, 12);
    const c = fromB64(data.c);
    const plain = n && c ? open(ch.l2p, n, c, rpcAd(false, ch.sid, requestNonce)) : null;
    if (!plain) throw new HttpError(502, 'A reply from the laptop failed authentication');
    return JSON.parse(new TextDecoder().decode(plain)) as Record<string, unknown>;
  }
  return Object.keys(data).length && typeof data.error === 'string' ? data : UNSEALED;
}

/** Plain JSON request for the pairing steps (before any keys exist). */
export async function pairRequest<T = Record<string, unknown>>(
  method: string,
  url: string,
  body?: unknown,
  headers: Record<string, string> = {},
): Promise<T> {
  const res = await fetch(url, {
    method,
    cache: 'no-store',
    credentials: 'omit',
    headers: { ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}), ...headers },
    body: body !== undefined ? JSON.stringify(body) : undefined,
  });
  const data = await parse(res);
  if (!res.ok) throw new HttpError(res.status, String(data.error ?? `Request failed (${res.status})`), data);
  return data as T;
}

/** True if the laptop answers at all (used to tell "offline" from "different network"). */
export async function laptopReachable(timeoutMs = 4000): Promise<boolean> {
  const ctl = new AbortController();
  const t = setTimeout(() => ctl.abort(), timeoutMs);
  try {
    const r = await fetch('/api/health', { cache: 'no-store', signal: ctl.signal });
    return r.ok;
  } catch {
    return false;
  } finally {
    clearTimeout(t);
  }
}

export function guessDeviceName(): string {
  const ua = navigator.userAgent;
  if (/iPhone/.test(ua)) return 'iPhone';
  if (/iPad/.test(ua) || (/Macintosh/.test(ua) && navigator.maxTouchPoints > 1)) return 'iPad';
  if (/Android/.test(ua)) return 'Android phone';
  return 'Browser';
}

export { concat };
