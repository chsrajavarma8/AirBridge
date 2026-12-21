/// <reference lib="webworker" />
// SHA-256 of a File, computed incrementally in a worker so the page stays
// responsive and the file is never held in memory as a whole. (crypto.subtle
// is unavailable on plain-http LAN pages, so a JS implementation is used.)
import { sha256 } from '@noble/hashes/sha2.js';
import { bytesToHex } from '@noble/hashes/utils.js';

const CHUNK = 4 * 1024 * 1024;

self.onmessage = async (e: MessageEvent<{ id: string; file: Blob }>) => {
  // A dedicated worker only receives messages from the page that created it (origin is then
  // empty or our own). Anything else, or a malformed message, is ignored.
  if (e.origin && e.origin !== self.location.origin) return;
  if (!e.data || typeof e.data.id !== 'string' || !(e.data.file instanceof Blob)) return;
  const { id, file } = e.data;
  try {
    const h = sha256.create();
    let offset = 0;
    let lastPost = 0;
    while (offset < file.size) {
      const buf = new Uint8Array(await file.slice(offset, offset + CHUNK).arrayBuffer());
      h.update(buf);
      offset += buf.length;
      const now = performance.now();
      if (now - lastPost > 150) {
        lastPost = now;
        self.postMessage({ id, progress: offset });
      }
    }
    self.postMessage({ id, sha256: bytesToHex(h.digest()) });
  } catch (err) {
    self.postMessage({ id, error: (err as Error).message || 'Could not read the file' });
  }
};
