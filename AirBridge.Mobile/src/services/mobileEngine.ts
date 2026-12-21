// Drives phone-side transfers over the secure connection (protocol v2).
//
// Uploads: offer -> (laptop accepts) -> send the original file. Encrypted: the file is read in
// 1 MiB chunks, each sealed with ChaCha20-Poly1305 and bound to its position, and sent in
// batches (Safari can't stream request bodies); the laptop authenticates every chunk before
// writing it. Unencrypted: the original File is streamed with XHR. Either way a worker hashes
// the original and the laptop compares SHA-256 values before keeping the file.
//
// Downloads: encrypted files are decrypted and authenticated chunk by chunk, hashed, verified,
// then offered to save. Resuming after a drop restarts at the next whole chunk.
import { sha256 } from '@noble/hashes/sha2.js';
import { bytesToHex } from '@noble/hashes/utils.js';
import { FINISHED_STATUSES, type DeviceSnapshot, type TransferInfo } from '../types/api';
import { t as tr } from '../i18n';
import { LiveSocket } from './socket';
import { useMobile, type UploadTask } from '../store/mobile';
import {
  currentChannel,
  dropChannel,
  ensureChannel,
  HttpError,
  laptopReachable,
  openReply,
  request,
  setDevice,
  signedHeaders,
} from './mobileApi';
import { hashFile } from './hashing';
import {
  b64,
  CHUNK_SIZE,
  chunkAd,
  chunkCount,
  chunkNonce,
  fileKey,
  fromB64,
  open,
  plainChunkLength,
  randomBytes,
  seal,
  TAG_SIZE,
} from './e2e';

const MAX_PARALLEL_UPLOADS = 2;
const MAX_ATTEMPTS = 30;
/** Encrypted upload batch: 8 chunks (~8 MiB) per request keeps memory low on the phone. */
const BATCH_CHUNKS = 8;
const xhrs = new Map<string, XMLHttpRequest>();
const downloadAborts = new Map<string, AbortController>();
let socket: LiveSocket | null = null;

const st = () => useMobile.getState();

function uid(): string {
  return Array.from(randomBytes(12), (b) => b.toString(16).padStart(2, '0')).join('');
}

/** Encryption actually used: on if the laptop requires it or this phone's switch is on. */
export function encryptionOn(): boolean {
  return (st().snapshot?.requireEncryption ?? true) || st().encryptPref;
}

export async function setEncryptPref(on: boolean): Promise<void> {
  try {
    localStorage.setItem('airbridge.encrypt', on ? '1' : '0');
  } catch {
    /* private mode */
  }
  st().set({ encryptPref: on });
  await request('POST', '/api/session/prefs', { encrypt: on }).catch(() => undefined);
}

const PAIRING_GONE = new Set(['not-paired', 'expired', 'address-changed']);

function isPairingGone(err: unknown): boolean {
  const e = err as HttpError;
  return e instanceof HttpError && e.status === 401 && PAIRING_GONE.has(e.reason ?? '');
}

function pairingGoneMessage(err: unknown): string {
  return (err as HttpError).reason === 'address-changed' ? tr('boot.addressChanged') : tr('boot.expired');
}

/** A 401 during a streamed request: drop the keys so the next attempt opens a new connection. */
function onAuthFailure(e: HttpError): void {
  if (e.status === 401) dropChannel();
}

// ------------------------------------------------------------------ socket

export function connectSocket(): void {
  socket?.close();
  st().set({ conn: 'connecting' });
  socket = new LiveSocket(
    { kind: 'secure' },
    {
      onOpen: () => {
        st().set({ conn: 'online', message: null });
        void request('POST', '/api/session/prefs', { encrypt: st().encryptPref }).catch(() => undefined);
      },
      onMessage: (m) => {
        if (m.type === 'state') {
          st().set({ snapshot: m.data, conn: 'online', lang: m.data.language, awaitingApproval: false });
          onSnapshot(m.data);
        } else if (m.type === 'connection:pending') {
          st().set({ awaitingApproval: true });
        } else if (m.type === 'connection:approved') {
          const ch = currentChannel();
          if (ch) ch.approved = true;
          st().set({ awaitingApproval: false });
        } else if (m.type === 'session:revoked') {
          signOut(tr('boot.expired'));
        }
      },
      onAuthError: (err) => {
        if (isPairingGone(err)) signOut(pairingGoneMessage(err));
      },
      onDown: (attempt) => {
        st().set({ conn: navigator.onLine ? 'reconnecting' : 'offline' });
        if (attempt % 3 === 0) {
          void laptopReachable().then((ok) => {
            if (!socket?.connected) st().set({ conn: navigator.onLine ? (ok ? 'reconnecting' : 'unreachable') : 'offline' });
          });
        }
      },
    },
  );
}

export function disconnectSocket(): void {
  socket?.close();
  socket = null;
}

export function signOut(message: string | null): void {
  disconnectSocket();
  for (const x of xhrs.values()) x.abort();
  for (const c of downloadAborts.values()) c.abort();
  setDevice(null);
  st().set({ phase: 'pair', snapshot: null, uploads: {}, downloads: {}, message, awaitingApproval: false });
}

window.addEventListener('offline', () => st().set({ conn: 'offline' }));

// ------------------------------------------------------------------ uploads

export async function sendFiles(files: File[]): Promise<void> {
  if (!files.length) return;
  const encrypted = encryptionOn();
  const tasks: UploadTask[] = files.map((file) => ({
    clientId: uid(),
    file,
    transferId: null,
    sha256: null,
    hashProgress: 0,
    hashError: null,
    uploading: false,
    attempts: 0,
    lastAttemptAt: 0,
    error: null,
    encrypted,
    sent: 0,
  }));
  st().set({
    uploads: { ...st().uploads, ...Object.fromEntries(tasks.map((t) => [t.clientId, t])) },
    selected: [],
  });
  try {
    const r = await request<{ transfers: (TransferInfo & { clientId: string })[] }>('POST', '/api/transfers/offer', {
      files: tasks.map((t) => ({
        clientId: t.clientId,
        name: t.file.name,
        size: t.file.size,
        type: t.file.type,
        lastModified: t.file.lastModified,
        relativePath: (t.file as File & { webkitRelativePath?: string }).webkitRelativePath || null,
        encrypted,
      })),
    });
    for (const info of r.transfers) st().patchUpload(info.clientId, { transferId: info.id });
  } catch (err) {
    for (const t of tasks) st().patchUpload(t.clientId, { error: (err as Error).message });
    return;
  }
  // Start hashing right away (it runs alongside the laptop's approval and the upload).
  for (const t of tasks) {
    hashFile(t.clientId, t.file, (n) => st().patchUpload(t.clientId, { hashProgress: n }))
      .then((h) => st().patchUpload(t.clientId, { sha256: h, hashProgress: t.file.size }))
      .catch((e: Error) => st().patchUpload(t.clientId, { hashError: e.message }));
  }
}

function uploadsByTransfer(): Map<string, UploadTask> {
  const m = new Map<string, UploadTask>();
  for (const u of Object.values(st().uploads)) if (u.transferId) m.set(u.transferId, u);
  return m;
}

function onSnapshot(snap: DeviceSnapshot): void {
  const local = uploadsByTransfer();
  let running = Object.values(st().uploads).filter((u) => u.uploading).length;
  const now = Date.now();
  for (const t of snap.transfers) {
    if (t.direction !== 'to-desktop') continue;
    const task = local.get(t.id);
    if (!task) {
      // A transfer this page can no longer feed (e.g. Safari reloaded the tab).
      if (['waiting', 'connecting', 'transferring'].includes(t.status) && now - t.createdAt > 3000) {
        void request('POST', `/api/transfers/${t.id}/cancel`).catch(() => undefined);
      }
      continue;
    }
    if (FINISHED_STATUSES.includes(t.status)) {
      xhrs.get(t.id)?.abort();
      continue;
    }
    const wantsBytes = t.status === 'connecting' || (t.status === 'transferring' && !task.uploading);
    const backoff = Math.min(15_000, 1000 * 2 ** Math.max(0, task.attempts - 1));
    if (wantsBytes && !task.uploading && running < MAX_PARALLEL_UPLOADS && now - task.lastAttemptAt > backoff) {
      if (task.attempts >= MAX_ATTEMPTS) continue;
      running++;
      void runUpload(task.clientId, t.id);
    }
  }
}

async function runUpload(clientId: string, transferId: string): Promise<void> {
  const task = st().uploads[clientId];
  if (!task) return;
  st().patchUpload(clientId, { uploading: true, attempts: task.attempts + 1, lastAttemptAt: Date.now(), error: null });
  try {
    let offset = 0;
    if (task.attempts > 0) {
      const info = await request<{ transfer: TransferInfo; receivedBytes: number }>('GET', `/api/transfers/${transferId}`);
      if (!['connecting', 'transferring'].includes(info.transfer.status)) return;
      offset = info.receivedBytes;
    }
    if (task.encrypted) await encryptedUpload(clientId, transferId, task.file, Math.floor(offset / CHUNK_SIZE));
    else await xhrSend(transferId, `/api/transfers/${transferId}/upload?offset=${offset}`, plainForm(task.file, offset), null);
    // Stored: send our own hash of the original. The laptop compares it with the hash of what
    // landed on its disk and deletes the file on mismatch, so a failure shows on both sides.
    const local = await waitForHash(clientId);
    await request('POST', `/api/transfers/${transferId}/verify`, { sha256: local });
  } catch (err) {
    // Network errors (status 0) and offset drift (409) are retried from the laptop's stored
    // byte count on the next snapshot. An integrity failure (400) ends the transfer.
    const e = err as HttpError;
    if (isPairingGone(e)) return signOut(pairingGoneMessage(e));
    st().patchUpload(clientId, { error: e.status && e.status !== 409 && e.status !== 401 ? e.message : null });
  } finally {
    st().patchUpload(clientId, { uploading: false });
    const snap = st().snapshot;
    if (snap) setTimeout(() => onSnapshot(st().snapshot ?? snap), 1100);
  }
}

function plainForm(file: File, offset: number): FormData {
  const form = new FormData();
  // File.slice keeps the original bytes untouched; Safari streams it from disk.
  form.append('file', offset > 0 ? file.slice(offset) : file, file.name);
  return form;
}

/** Encrypts and sends chunks [first, total) in batches. Each batch has its own key (fresh salt). */
async function encryptedUpload(clientId: string, transferId: string, file: File, first: number): Promise<void> {
  const total = chunkCount(file.size);
  let next = first;
  while (next < total) {
    const ch = await ensureChannel();
    const salt = randomBytes(32);
    const key = fileKey(ch.p2l, salt, transferId);
    const end = Math.min(total, next + BATCH_CHUNKS);
    const frames: BlobPart[] = [];
    try {
      for (let i = next; i < end; i++) {
        const start = i * CHUNK_SIZE;
        const plain = new Uint8Array(await file.slice(start, start + plainChunkLength(file.size, i)).arrayBuffer());
        const sealed = seal(key, chunkNonce(i), plain, chunkAd(transferId, i, total));
        plain.fill(0);
        const len = new Uint8Array(4);
        new DataView(len.buffer).setUint32(0, sealed.length, false);
        frames.push(len, sealed as BlobPart);
      }
    } finally {
      key.fill(0);
    }
    const body = new Blob(frames, { type: 'application/octet-stream' });
    const url = `/api/transfers/${transferId}/upload?chunk=${next}`;
    const base = next * CHUNK_SIZE;
    const res = await xhrSend(transferId, url, body, { ...signedHeaders(ch, 'POST', url), 'X-AB-File-Salt': b64(salt) }, (loaded) => {
      // Ciphertext is 20 bytes per chunk larger than the file; close enough for a progress bar.
      st().patchUpload(clientId, { sent: Math.min(file.size, base + loaded) });
    });
    next = res.complete === true ? total : Math.floor(Number(res.receivedBytes ?? end * CHUNK_SIZE) / CHUNK_SIZE);
    st().patchUpload(clientId, { sent: Math.min(file.size, next * CHUNK_SIZE) });
  }
}

function waitForHash(clientId: string): Promise<string | null> {
  return new Promise((resolve) => {
    const check = () => {
      const t = st().uploads[clientId];
      if (!t) return resolve(null);
      if (t.sha256) return resolve(t.sha256);
      if (t.hashError) return resolve(null);
      setTimeout(check, 100);
    };
    check();
  });
}

/** XHR upload (supports progress; Safari can't stream fetch bodies). Signs the request when headers are not given. */
async function xhrSend(
  transferId: string,
  url: string,
  body: Blob | FormData,
  headers: Record<string, string> | null,
  onProgress?: (loaded: number) => void,
): Promise<Record<string, unknown>> {
  const h = headers ?? signedHeaders(await ensureChannel(), 'POST', url);
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhrs.set(transferId, xhr);
    xhr.open('POST', url);
    for (const [k, v] of Object.entries(h)) xhr.setRequestHeader(k, v);
    xhr.responseType = 'json';
    if (onProgress) xhr.upload.onprogress = (e) => onProgress(e.loaded);
    xhr.onload = () => {
      xhrs.delete(transferId);
      const res = (xhr.response ?? {}) as Record<string, unknown>;
      if (xhr.status === 200) return resolve(res);
      const err = new HttpError(xhr.status, String(res.error ?? `Upload failed (${xhr.status})`), res);
      onAuthFailure(err);
      reject(err);
    };
    xhr.onerror = () => {
      xhrs.delete(transferId);
      reject(new HttpError(0, 'Connection lost'));
    };
    xhr.onabort = () => {
      xhrs.delete(transferId);
      reject(new HttpError(0, 'Aborted'));
    };
    xhr.send(body);
  });
}

export async function cancelTransfer(t: TransferInfo): Promise<void> {
  xhrs.get(t.id)?.abort();
  downloadAborts.get(t.id)?.abort();
  await request('POST', `/api/transfers/${t.id}/cancel`).catch(() => undefined);
}

export function dismissUpload(clientId: string): void {
  const rest = { ...st().uploads };
  delete rest[clientId];
  st().set({ uploads: rest });
}

// ---------------------------------------------------------------- downloads

export async function declineOffer(t: TransferInfo): Promise<void> {
  await request('POST', `/api/transfers/${t.id}/reject`).catch(() => undefined);
}

/**
 * Large unencrypted files: Safari's own download manager fetches them (no memory limit) through a
 * random link that works only from this phone and only while the transfer runs. The laptop
 * verifies every byte it sends.
 */
export async function directDownload(t: TransferInfo): Promise<void> {
  try {
    const r = await request<{ url: string }>('POST', `/api/transfers/${t.id}/ticket`);
    if (typeof r.url === 'string' && r.url.startsWith('/dl/')) window.location.assign(r.url);
  } catch (err) {
    st().set({ message: (err as Error).message });
  }
}

/** Splits a stream of [u32 length][sealed chunk] frames (each byte copied once). */
class FrameReader {
  private pieces: Uint8Array[] = [];
  private size = 0;

  push(data: Uint8Array): void {
    this.pieces.push(data);
    this.size += data.length;
  }

  /** Removes and returns the first n buffered bytes. */
  private take(n: number): Uint8Array {
    const out = new Uint8Array(n);
    let o = 0;
    while (o < n) {
      const p = this.pieces[0];
      const k = Math.min(p.length, n - o);
      out.set(p.subarray(0, k), o);
      o += k;
      if (k === p.length) this.pieces.shift();
      else this.pieces[0] = p.subarray(k);
    }
    this.size -= n;
    return out;
  }

  next(): Uint8Array | null {
    if (this.size < 4) return null;
    const head = this.pieces[0].length >= 4 ? this.pieces[0] : this.peek4();
    const len = new DataView(head.buffer, head.byteOffset, 4).getUint32(0, false);
    if (len > CHUNK_SIZE + TAG_SIZE || len < TAG_SIZE) throw new HttpError(400, tr('dl.tampered'));
    if (this.size < 4 + len) return null;
    this.take(4);
    return this.take(len);
  }

  private peek4(): Uint8Array {
    const h = this.take(4);
    this.pieces.unshift(h);
    this.size += 4;
    return h;
  }
}

/** In-page download with SHA-256 verification (files up to the configured limit). */
export async function acceptAndDownload(t: TransferInfo): Promise<void> {
  if (st().downloads[t.id]) return;
  st().set({
    downloads: {
      ...st().downloads,
      [t.id]: {
        transferId: t.id,
        name: t.name,
        size: t.size,
        received: 0,
        speed: 0,
        phase: 'downloading',
        blobUrl: null,
        error: null,
        encrypted: t.encrypted,
      },
    },
  });
  try {
    await request('POST', `/api/transfers/${t.id}/accept`);
  } catch (err) {
    st().patchDownload(t.id, { phase: 'failed', error: (err as Error).message });
    return;
  }

  const ctl = new AbortController();
  downloadAborts.set(t.id, ctl);
  const hasher = sha256.create();
  const parts: Blob[] = [];
  let pending: Uint8Array[] = [];
  let pendingBytes = 0;
  let received = 0;
  let attempts = 0;
  let lastUi = 0;
  let sampleAt = performance.now();
  let sampleBytes = 0;
  let speed = 0;
  const total = chunkCount(t.size);

  const take = (plain: Uint8Array) => {
    hasher.update(plain);
    pending.push(plain);
    pendingBytes += plain.length;
    received += plain.length;
    // Fold chunks into Blobs so WebKit can page them out of the JS heap.
    if (pendingBytes >= 16 * 1024 * 1024) {
      parts.push(new Blob(pending as BlobPart[]));
      pending = [];
      pendingBytes = 0;
    }
    const now = performance.now();
    if (now - sampleAt > 500) {
      const inst = ((received - sampleBytes) * 1000) / (now - sampleAt);
      speed = speed ? speed * 0.6 + inst * 0.4 : inst;
      sampleAt = now;
      sampleBytes = received;
    }
    if (now - lastUi > 120) {
      lastUi = now;
      st().patchDownload(t.id, { received, speed, phase: 'downloading', error: null });
    }
  };

  for (;;) {
    try {
      const ch = await ensureChannel();
      // Encrypted: resume at the next whole chunk. Plain: resume with a byte Range.
      const nextChunk = received / CHUNK_SIZE;
      const url = t.encrypted ? `/api/transfers/${t.id}/download?mode=enc&chunk=${nextChunk}` : `/api/transfers/${t.id}/download?mode=page`;
      const res = await fetch(url, {
        cache: 'no-store',
        credentials: 'omit',
        signal: ctl.signal,
        headers: { ...signedHeaders(ch, 'GET', url), ...(!t.encrypted && received ? { Range: `bytes=${received}-` } : {}) },
      });
      if (res.status !== 200 && res.status !== 206) {
        const body = await res.json().catch(() => ({}));
        const err = new HttpError(res.status, String((body as { error?: string }).error ?? `Download failed (${res.status})`), body);
        onAuthFailure(err);
        throw err;
      }
      if (!t.encrypted && received && res.status !== 206) throw new HttpError(500, 'Server did not resume the download');
      const reader = res.body!.getReader();
      if (t.encrypted) {
        const salt = fromB64(res.headers.get('X-AB-File-Salt'), 32);
        if (!salt) throw new HttpError(502, 'Missing encryption data');
        const key = fileKey(ch.l2p, salt, t.id);
        const frames = new FrameReader();
        try {
          for (;;) {
            const { done, value } = await reader.read();
            if (done) break;
            frames.push(value);
            for (let f = frames.next(); f; f = frames.next()) {
              const index = received / CHUNK_SIZE;
              const plain = open(key, chunkNonce(index), f, chunkAd(t.id, index, total));
              if (!plain || plain.length !== plainChunkLength(t.size, index)) {
                await reader.cancel().catch(() => undefined);
                throw new HttpError(400, tr('dl.tampered'));
              }
              take(plain);
            }
          }
        } finally {
          key.fill(0);
        }
      } else {
        for (;;) {
          const { done, value } = await reader.read();
          if (done) break;
          take(value);
        }
      }
      if (received !== t.size) throw new HttpError(0, 'Connection lost');
      break;
    } catch (err) {
      if (ctl.signal.aborted) {
        st().patchDownload(t.id, { phase: 'failed', error: tr('dl.cancelled') });
        return;
      }
      const e = err as HttpError;
      if (isPairingGone(e)) return signOut(pairingGoneMessage(e));
      if (e.status && e.status !== 409 && e.status !== 401) {
        st().patchDownload(t.id, { phase: 'failed', error: e.message });
        if (e.status === 400) await request('POST', `/api/transfers/${t.id}/cancel`).catch(() => undefined);
        return;
      }
      if (++attempts > MAX_ATTEMPTS) {
        st().patchDownload(t.id, { phase: 'failed', error: tr('dl.gaveUp') });
        return;
      }
      st().patchDownload(t.id, { phase: 'retrying', received, speed: 0, error: tr('dl.resuming') });
      sampleBytes = received;
      await waitForOnline(Math.min(10_000, 800 * attempts));
    }
  }
  downloadAborts.delete(t.id);

  st().patchDownload(t.id, { received, speed: 0, phase: 'verifying' });
  const digest = bytesToHex(hasher.digest());
  try {
    const r = await request<{ transfer: TransferInfo }>('POST', `/api/transfers/${t.id}/verify`, { sha256: digest });
    if (r.transfer.status !== 'completed') {
      st().patchDownload(t.id, { phase: 'failed', error: r.transfer.message ?? tr('dl.mismatch') });
      return;
    }
  } catch (err) {
    st().patchDownload(t.id, { phase: 'failed', error: (err as Error).message });
    return;
  }
  if (pending.length) parts.push(new Blob(pending as BlobPart[]));
  const blob = new Blob(parts, { type: 'application/octet-stream' });
  st().patchDownload(t.id, { phase: 'ready', blobUrl: URL.createObjectURL(blob) });
}

function waitForOnline(delayMs: number): Promise<void> {
  return new Promise((resolve) => {
    const go = () => setTimeout(resolve, delayMs);
    if (navigator.onLine) go();
    else window.addEventListener('online', go, { once: true });
  });
}

export function saveDownload(id: string): void {
  const d = st().downloads[id];
  if (!d?.blobUrl) return;
  const a = document.createElement('a');
  a.href = d.blobUrl;
  a.download = d.name;
  a.rel = 'noopener';
  document.body.appendChild(a);
  a.click();
  a.remove();
}

export function dismissDownload(id: string): void {
  const d = st().downloads[id];
  if (d?.blobUrl) setTimeout(() => URL.revokeObjectURL(d.blobUrl!), 60_000);
  const rest = { ...st().downloads };
  delete rest[id];
  st().set({ downloads: rest });
}

export { openReply };
