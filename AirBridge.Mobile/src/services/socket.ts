// Live status channel to the laptop over a WebSocket (/ws). File bytes never travel here.
// Paired phones: the first message proves the connection keys ("open" + signature); after that
// every message in both directions is an encrypted, numbered envelope, so status updates (file
// names, sizes) are unreadable on the network and replayed or reordered messages are dropped.
// While pairing, the socket only receives "something changed" hints.
// Reconnects with backoff, and treats a silent socket (no ping for 25 s – e.g. after iOS
// suspended Safari) as dead.
import { ServerMessageSchema, type ServerMessage } from '../types/api';
import { b64, fromB64, hmacSha256, open, randomBytes, seal, utf8, wsAd } from './e2e';
import { currentChannel, dropChannel, ensureChannel, type Channel } from './mobileApi';

export type SocketMode = { kind: 'secure' } | { kind: 'pair'; id: string; secret: string };

export interface LiveSocketHandlers {
  onMessage: (m: ServerMessage) => void;
  onOpen?: () => void;
  onDown?: (attempt: number) => void;
  /** The secure connection could not be (re)opened – e.g. the phone is no longer paired. */
  onAuthError?: (err: unknown) => void;
}

export class LiveSocket {
  private ws: WebSocket | null = null;
  private attempt = 0;
  private closed = false;
  private retryTimer: ReturnType<typeof setTimeout> | null = null;
  private watchdog: ReturnType<typeof setTimeout> | null = null;
  private chan: Channel | null = null;

  constructor(
    private readonly mode: SocketMode,
    private readonly handlers: LiveSocketHandlers,
  ) {
    void this.connect();
    window.addEventListener('online', this.kick);
    document.addEventListener('visibilitychange', this.onVisible);
  }

  get connected(): boolean {
    return this.ws?.readyState === WebSocket.OPEN;
  }

  private readonly kick = () => {
    if (this.closed || this.connected) return;
    if (this.retryTimer) clearTimeout(this.retryTimer);
    this.retryTimer = null;
    void this.connect();
  };

  private readonly onVisible = () => {
    if (document.visibilityState === 'visible') {
      // After a suspension the socket may look open but be dead: reset the watchdog / reconnect.
      if (this.connected) this.armWatchdog(5000);
      else this.kick();
    }
  };

  private async firstMessage(): Promise<object | null> {
    if (this.mode.kind === 'pair') return { type: 'pair', id: this.mode.id, secret: this.mode.secret };
    try {
      this.chan = await ensureChannel();
    } catch (e) {
      this.handlers.onAuthError?.(e);
      return null;
    }
    const nonce = b64(randomBytes(16));
    return { type: 'open', sid: this.chan.sid, nonce, sig: b64(hmacSha256(this.chan.auth, utf8(`AB-ws-v2\n${nonce}`))) };
  }

  private async connect(): Promise<void> {
    if (this.closed) return;
    const first = await this.firstMessage();
    if (this.closed) return;
    if (!first) {
      this.scheduleRetry();
      return;
    }
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const ws = new WebSocket(`${proto}//${location.host}/ws`);
    this.ws = ws;
    ws.onopen = () => {
      ws.send(JSON.stringify(first));
      this.attempt = 0;
      this.armWatchdog();
      this.handlers.onOpen?.();
    };
    ws.onmessage = (ev) => {
      this.armWatchdog();
      const msg = this.decode(String(ev.data));
      if (!msg) return;
      if (msg.type === 'ping') {
        this.send({ type: 'pong' });
        return;
      }
      if (msg.type === 'session:closed') {
        // The laptop no longer knows this connection (restart, idle): open a new one.
        if (this.chan && currentChannel() === this.chan) dropChannel();
        ws.close();
        return;
      }
      this.handlers.onMessage(msg);
    };
    ws.onclose = () => {
      if (this.ws !== ws) return;
      this.ws = null;
      this.clearWatchdog();
      if (this.closed) return;
      this.attempt++;
      this.handlers.onDown?.(this.attempt);
      this.scheduleRetry();
    };
    ws.onerror = () => ws.close();
  }

  private scheduleRetry(): void {
    if (this.closed || this.retryTimer) return;
    const delay = Math.min(5000, 600 * 2 ** Math.min(Math.max(this.attempt, 1) - 1, 4)) + Math.random() * 300;
    this.retryTimer = setTimeout(() => {
      this.retryTimer = null;
      void this.connect();
    }, delay);
  }

  /** Parses (and for secure sockets decrypts and orders) one message; null drops it. */
  private decode(text: string): ServerMessage | null {
    let parsed: Record<string, unknown>;
    try {
      parsed = JSON.parse(text) as Record<string, unknown>;
    } catch {
      return null;
    }
    if (this.mode.kind === 'secure') {
      if (typeof parsed.k !== 'number') {
        // Only this keyless notice may arrive unencrypted.
        return parsed.type === 'session:closed' ? ({ type: 'session:closed' } as ServerMessage) : null;
      }
      const ch = this.chan;
      const n = fromB64(parsed.n as string, 12);
      const c = fromB64(parsed.c as string);
      if (!ch || !n || !c || parsed.k <= ch.wsIn) return null;
      const plain = open(ch.l2p, n, c, wsAd(true, ch.sid, parsed.k));
      if (!plain) return null;
      ch.wsIn = parsed.k;
      try {
        parsed = JSON.parse(new TextDecoder().decode(plain)) as Record<string, unknown>;
      } catch {
        return null;
      }
    }
    const r = ServerMessageSchema.safeParse(parsed);
    return r.success ? r.data : null;
  }

  private send(message: object): void {
    const ws = this.ws;
    if (!ws || ws.readyState !== WebSocket.OPEN) return;
    if (this.mode.kind !== 'secure' || !this.chan) {
      ws.send(JSON.stringify(message));
      return;
    }
    const ch = this.chan;
    const k = ++ch.wsOut;
    const n = randomBytes(12);
    const c = seal(ch.p2l, n, utf8(JSON.stringify(message)), wsAd(false, ch.sid, k));
    ws.send(JSON.stringify({ v: 2, k, n: b64(n), c: b64(c) }));
  }

  private armWatchdog(ms = 25_000): void {
    this.clearWatchdog();
    this.watchdog = setTimeout(() => this.ws?.close(), ms);
  }

  private clearWatchdog(): void {
    if (this.watchdog) clearTimeout(this.watchdog);
    this.watchdog = null;
  }

  close(): void {
    this.closed = true;
    this.clearWatchdog();
    if (this.retryTimer) clearTimeout(this.retryTimer);
    window.removeEventListener('online', this.kick);
    document.removeEventListener('visibilitychange', this.onVisible);
    const ws = this.ws;
    this.ws = null;
    ws?.close();
  }
}
