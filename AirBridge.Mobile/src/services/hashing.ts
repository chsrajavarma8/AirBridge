type Pending = { resolve: (h: string) => void; reject: (e: Error) => void; onProgress?: (n: number) => void };

let worker: Worker | null = null;
const pending = new Map<string, Pending>();
let queue: Promise<unknown> = Promise.resolve();

function getWorker(): Worker {
  if (worker) return worker;
  worker = new Worker(new URL('./hash.worker.ts', import.meta.url), { type: 'module' });
  worker.onmessage = (
    e: MessageEvent<{ id: string; progress?: number; sha256?: string; error?: string }>,
  ) => {
    const p = pending.get(e.data.id);
    if (!p) return;
    if (e.data.progress !== undefined) p.onProgress?.(e.data.progress);
    else if (e.data.sha256) {
      pending.delete(e.data.id);
      p.resolve(e.data.sha256);
    } else {
      pending.delete(e.data.id);
      p.reject(new Error(e.data.error ?? 'Hashing failed'));
    }
  };
  return worker;
}

/** Hashes files one at a time (sequential disk reads are fastest on iOS). */
export function hashFile(id: string, file: File, onProgress?: (bytes: number) => void): Promise<string> {
  const run = () =>
    new Promise<string>((resolve, reject) => {
      pending.set(id, { resolve, reject, onProgress });
      getWorker().postMessage({ id, file });
    });
  const p = queue.then(run, run);
  queue = p.catch(() => undefined);
  return p;
}
