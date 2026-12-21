// End-to-end encryption, protocol v2 – the phone side of AirBridge.Server/Security/E2E.cs.
// Every constant, label and byte layout here must match that file exactly (shared test vectors
// in e2e.test.ts check this).
//
// Why a JavaScript library instead of the browser's crypto.subtle: Safari only offers
// crypto.subtle on HTTPS pages, and the phone page is normally served over plain http on the
// local network. The @noble libraries are small, dependency-free, audited and widely used;
// crypto.getRandomValues (available on http too) supplies all randomness.
import { chacha20poly1305 } from '@noble/ciphers/chacha.js';
import { x25519 } from '@noble/curves/ed25519.js';
import { hkdf } from '@noble/hashes/hkdf.js';
import { hmac } from '@noble/hashes/hmac.js';
import { sha256 } from '@noble/hashes/sha2.js';

export const NONCE_SIZE = 12;
export const TAG_SIZE = 16;
export const CHUNK_SIZE = 1 << 20;

const enc = new TextEncoder();
export const utf8 = (s: string): Uint8Array => enc.encode(s);

export function concat(...parts: Uint8Array[]): Uint8Array {
  const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
  let o = 0;
  for (const p of parts) {
    out.set(p, o);
    o += p.length;
  }
  return out;
}

export function randomBytes(n: number): Uint8Array {
  const b = new Uint8Array(n);
  crypto.getRandomValues(b);
  return b;
}

// ------------------------------------------------------------------ base64url (no padding)

export function b64(data: Uint8Array): string {
  let s = '';
  for (let i = 0; i < data.length; i += 0x8000) s += String.fromCharCode(...data.subarray(i, i + 0x8000));
  return btoa(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

export function fromB64(s: string | null | undefined, expectedLength?: number): Uint8Array | null {
  if (typeof s !== 'string') return null;
  try {
    const t = s.replace(/-/g, '+').replace(/_/g, '/');
    const bin = atob(t + '='.repeat((4 - (t.length % 4)) % 4));
    const out = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
    return expectedLength !== undefined && out.length !== expectedLength ? null : out;
  } catch {
    return null;
  }
}

export function hex(data: Uint8Array): string {
  return Array.from(data, (b) => b.toString(16).padStart(2, '0')).join('');
}

// ------------------------------------------------------------------ primitives

export function newKeyPair(): { priv: Uint8Array; pub: Uint8Array } {
  const priv = x25519.utils.randomSecretKey();
  return { priv, pub: x25519.getPublicKey(priv) };
}

/** X25519 shared secret; throws for low-order / invalid public keys (all-zero result). */
export function agree(priv: Uint8Array, peerPublic: Uint8Array): Uint8Array {
  const s = x25519.getSharedSecret(priv, peerPublic);
  if (s.every((b) => b === 0)) throw new Error('Invalid public key');
  return s;
}

export const hkdfSha256 = (ikm: Uint8Array, salt: Uint8Array, info: Uint8Array, length: number): Uint8Array =>
  hkdf(sha256, ikm, salt, info, length);
export const hmacSha256 = (key: Uint8Array, data: Uint8Array): Uint8Array => hmac(sha256, key, data);
export { sha256 };

/** Constant-time comparison of two byte arrays. */
export function fixedEquals(a: Uint8Array | null, b: Uint8Array | null): boolean {
  if (!a || !b || a.length !== b.length) return false;
  let d = 0;
  for (let i = 0; i < a.length; i++) d |= a[i] ^ b[i];
  return d === 0;
}

export function seal(key: Uint8Array, nonce: Uint8Array, plaintext: Uint8Array, ad: Uint8Array): Uint8Array {
  return chacha20poly1305(key, nonce, ad).encrypt(plaintext);
}

/** Decrypts and authenticates; null if anything was altered or the key is wrong. */
export function open(key: Uint8Array, nonce: Uint8Array, sealed: Uint8Array, ad: Uint8Array): Uint8Array | null {
  try {
    return chacha20poly1305(key, nonce, ad).decrypt(sealed);
  } catch {
    return null;
  }
}

// ------------------------------------------------------------------ pairing

export const pairCommit = (pkLaptop: Uint8Array, pkPhone: Uint8Array, nLaptop: Uint8Array) =>
  sha256(concat(utf8('AB-commit-v2'), pkLaptop, pkPhone, nLaptop));

/** Six-digit comparison code, identical on both screens only without a man-in-the-middle. */
export function pairCode(shared: Uint8Array, pkPhone: Uint8Array, pkLaptop: Uint8Array, nPhone: Uint8Array, nLaptop: Uint8Array): string {
  const mac = hmacSha256(shared, concat(utf8('AB-code-v2'), pkPhone, pkLaptop, nPhone, nLaptop));
  const v = new DataView(mac.buffer, mac.byteOffset, 8).getBigUint64(0, false);
  return (v % 1_000_000n).toString().padStart(6, '0');
}

export const deviceCredential = (shared: Uint8Array, pkPhone: Uint8Array, pkLaptop: Uint8Array, nPhone: Uint8Array, nLaptop: Uint8Array) =>
  hkdfSha256(shared, sha256(concat(utf8('AB-pair-v2'), pkPhone, pkLaptop, nPhone, nLaptop)), utf8('AB-device-credential-v2'), 32);

// ------------------------------------------------------------------ connection handshake

export const openMac = (credential: Uint8Array, deviceId: string, ePkPhone: Uint8Array, nPhone: Uint8Array) =>
  hmacSha256(credential, concat(utf8(`AB-open-v2|${deviceId}|`), ePkPhone, nPhone));

export const transcript = (deviceId: string, ePkPhone: Uint8Array, nPhone: Uint8Array, ePkLaptop: Uint8Array, nLaptop: Uint8Array) =>
  sha256(concat(utf8(`AB-open-v2|${deviceId}|`), ePkPhone, nPhone, ePkLaptop, nLaptop));

export const openOkMac = (credential: Uint8Array, th: Uint8Array, sid: string) =>
  hmacSha256(credential, concat(utf8('AB-open-ok-v2'), th, utf8(sid)));

export function sessionKeys(shared: Uint8Array, credential: Uint8Array, th: Uint8Array) {
  const okm = hkdfSha256(shared, credential, concat(utf8('AB-keys-v2'), th), 96);
  return { auth: okm.slice(0, 32), p2l: okm.slice(32, 64), l2p: okm.slice(64, 96) };
}

export const requestSignature = (authKey: Uint8Array, method: string, pathAndQuery: string, nonce: string, bodyHash: string) =>
  b64(hmacSha256(authKey, utf8(`AB-req-v2\n${method.toUpperCase()}\n${pathAndQuery}\n${nonce}\n${bodyHash}`)));

export const rpcAd = (request: boolean, sid: string, requestNonce: string) =>
  utf8(`AB-rpc-v2|${request ? 'req' : 'res'}|${sid}|${requestNonce}`);

export const wsAd = (toPhone: boolean, sid: string, counter: number) =>
  utf8(`AB-ws-v2|${toPhone ? 'l2p' : 'p2l'}|${sid}|${counter}`);

// ------------------------------------------------------------------ file chunks

export const fileKey = (directionKey: Uint8Array, fileSalt: Uint8Array, transferId: string) =>
  hkdfSha256(directionKey, fileSalt, utf8(`AB-file-v2|${transferId}`), 32);

export const chunkCount = (size: number): number => Math.max(1, Math.ceil(size / CHUNK_SIZE));

export function chunkNonce(index: number): Uint8Array {
  const n = new Uint8Array(NONCE_SIZE);
  new DataView(n.buffer).setBigUint64(4, BigInt(index), false);
  return n;
}

export const chunkAd = (transferId: string, index: number, total: number) =>
  utf8(`AB-chunk-v2|${transferId}|${index}|${total}|${index === total - 1 ? 1 : 0}`);

/** Plaintext length of chunk <index> of a file of <size> bytes. */
export const plainChunkLength = (size: number, index: number): number => Math.min(CHUNK_SIZE, size - index * CHUNK_SIZE);
