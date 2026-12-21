// Cross-implementation vectors: AirBridge.Tests/CryptoVectorTests.cs asserts the same values
// for the laptop's C# implementation, so phone and laptop are proven to agree byte for byte.
import { describe, expect, it } from 'vitest';
import { x25519 } from '@noble/curves/ed25519.js';
import {
  agree,
  b64,
  chunkAd,
  chunkCount,
  chunkNonce,
  deviceCredential,
  fileKey,
  fromB64,
  hex,
  open,
  openMac,
  openOkMac,
  pairCode,
  pairCommit,
  requestSignature,
  rpcAd,
  seal,
  sessionKeys,
  transcript,
  wsAd,
} from './e2e';

const fill = (n: number, v: number) => new Uint8Array(n).fill(v);
const privP = fill(32, 1);
const privL = fill(32, 2);
const pubP = x25519.getPublicKey(privP);
const pubL = x25519.getPublicKey(privL);
const nP = fill(32, 3);
const nL = fill(32, 4);

export function vectors() {
  const shared = agree(privP, pubL);
  const cred = deviceCredential(shared, pubP, pubL, nP, nL);
  const e16p = fill(16, 5);
  const e16l = fill(16, 6);
  const th = transcript('dev1', pubP, e16p, pubL, e16l);
  const k = sessionKeys(shared, cred, th);
  const fk = fileKey(k.p2l, fill(32, 7), 'tx1');
  const sealed = seal(fk, chunkNonce(3), new TextEncoder().encode('hello'), chunkAd('tx1', 3, 4));
  return {
    pubP: hex(pubP),
    pubL: hex(pubL),
    shared: hex(shared),
    commit: hex(pairCommit(pubL, pubP, nL)),
    code: pairCode(shared, pubP, pubL, nP, nL),
    cred: hex(cred),
    openMac: hex(openMac(cred, 'dev1', pubP, e16p)),
    th: hex(th),
    okMac: hex(openOkMac(cred, th, 'sid1')),
    auth: hex(k.auth),
    p2l: hex(k.p2l),
    l2p: hex(k.l2p),
    sig: requestSignature(k.auth, 'post', '/api/x?y=1', 'nonce', '-'),
    rpcAd: new TextDecoder().decode(rpcAd(false, 'sid1', 'n1')),
    wsAd: new TextDecoder().decode(wsAd(true, 'sid1', 7)),
    fileKey: hex(fk),
    chunk: hex(sealed),
  };
}

const EXPECTED = {
  auth: '6971cde82dd7464a8cfd979a52fa335f893032ad19771f275f15a449e76903f1',
  chunk: 'c1baac8b48cf4daaab04a427d44f4afd521c898c49',
  code: '668010',
  commit: '7f798cc50b305b96cec760ec5f3011939351efd41edce12fac65bc003190ca70',
  cred: 'bf58260599fdd09079a9ff34af506851452f5e3117e5d23ef4f00da7557b0b07',
  fileKey: '3a919be2f3e4185047118dc244a8fa8b8a85a58e48522316f60b6f6ac83048a4',
  l2p: 'b3b7788c71baa68ffa0c63e238d261ad9e8daab86df77e4debbc79d444fb8190',
  okMac: '06203d70c307637a4b1d25a9c46ae1a84b2b54354d12ed2e5c0210a62c61f023',
  openMac: 'f2d521370e4420de3da921337b227a6558612000ae178425cb2256b02522d4ba',
  p2l: '08219a0883441e7a85e180f93f615ab6648cf54bd75e4817a5888db2b8d18155',
  pubL: 'ce8d3ad1ccb633ec7b70c17814a5c76ecd029685050d344745ba05870e587d59',
  pubP: 'a4e09292b651c278b9772c569f5fa9bb13d906b46ab68c9df9dc2b4409f8a209',
  rpcAd: 'AB-rpc-v2|res|sid1|n1',
  shared: '2ed76ab549b1e73c031eb49c9448f0798aea81b698279a0c3dc3e49fbfc4b953',
  sig: 'GuyWk8QGoUk1fSKOIa6HS-n2ksusfdV1WHUHZgh8G3I',
  th: '80c1d9f03cf64991db3ae58da6321e6393024f2816cdcc06a24b4ee4d7ed28ae',
  wsAd: 'AB-ws-v2|l2p|sid1|7',
};

describe('protocol v2 primitives', () => {
  it('matches the laptop implementation (shared vectors)', () => {
    const v = vectors();
    expect(v).toEqual(EXPECTED);
  });

  it('base64url round-trips and checks lengths', () => {
    const d = new Uint8Array(Array.from({ length: 300 }, (_, i) => i % 256));
    expect(fromB64(b64(d))).toEqual(d);
    expect(b64(d)).not.toMatch(/[+/=]/);
    expect(fromB64(b64(d), 299)).toBeNull();
    expect(fromB64('***')).toBeNull();
  });

  it('chunks: tampered, reordered, truncated and wrong-key data never decrypt', () => {
    const key = fill(32, 9);
    const total = 3;
    const c1 = seal(key, chunkNonce(1), fill(100, 1), chunkAd('t', 1, total));
    expect(open(key, chunkNonce(1), c1, chunkAd('t', 1, total))).toEqual(fill(100, 1));
    const flipped = c1.slice();
    flipped[10] ^= 1;
    expect(open(key, chunkNonce(1), flipped, chunkAd('t', 1, total))).toBeNull();
    expect(open(key, chunkNonce(2), c1, chunkAd('t', 2, total))).toBeNull(); // reordered
    expect(open(key, chunkNonce(1), c1, chunkAd('t', 1, 2))).toBeNull(); // "last chunk" forged by truncating
    expect(open(key, chunkNonce(1), c1, chunkAd('other', 1, total))).toBeNull(); // another transfer
    expect(open(fill(32, 8), chunkNonce(1), c1, chunkAd('t', 1, total))).toBeNull(); // wrong key
    expect(open(key, chunkNonce(1), c1.slice(0, -1), chunkAd('t', 1, total))).toBeNull(); // cut short
  });

  it('chunk counting', () => {
    expect(chunkCount(0)).toBe(1);
    expect(chunkCount(1)).toBe(1);
    expect(chunkCount(1 << 20)).toBe(1);
    expect(chunkCount((1 << 20) + 1)).toBe(2);
  });

  it('rejects low-order public keys', () => {
    expect(() => agree(privP, new Uint8Array(32))).toThrow();
  });

  it('a man-in-the-middle sees different codes on the two screens', () => {
    const attacker = fill(32, 9);
    const pubA = x25519.getPublicKey(attacker);
    const phone = pairCode(agree(privP, pubA), pubP, pubA, nP, nL);
    const laptop = pairCode(agree(privL, pubA), pubA, pubL, nP, nL);
    expect(phone).not.toBe(laptop);
  });
});
