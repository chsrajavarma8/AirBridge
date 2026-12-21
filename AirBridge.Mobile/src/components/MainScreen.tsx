import { useRef } from 'react';
import {
  ArrowDownToLine,
  Check,
  Download,
  FileUp,
  Images,
  Inbox,
  Lock,
  LockOpen,
  LogOut,
  RotateCw,
  Send,
  ShieldCheck,
  X,
  Zap,
} from 'lucide-react';
import { FINISHED_STATUSES, type TransferInfo } from '../types/api';
import { formatBytes, formatEta, formatSpeed, percent } from '../services/format';
import {
  acceptAndDownload,
  cancelTransfer,
  declineOffer,
  directDownload,
  dismissDownload,
  encryptionOn,
  saveDownload,
  sendFiles,
  setEncryptPref,
  signOut,
} from '../services/mobileEngine';
import { request } from '../services/mobileApi';
import { useT } from '../i18n';
import { useMobile, type Conn, type DownloadTask } from '../store/mobile';
import { FileIcon, TransferRow } from './TransferRow';
import { Button, cx, Dot, Logo, ProgressBar, Toggle } from './ui';
import { LegalLinks } from './Legal';

/**
 * After pairing: laptop name + connection, Quick Save status, Send, Receive.
 * Only live transfers are shown; finished ones disappear (AirBridge keeps no history).
 */
export function MainScreen() {
  const tr = useT();
  const snapshot = useMobile((s) => s.snapshot);
  const conn = useMobile((s) => s.conn);
  const downloads = useMobile((s) => s.downloads);
  const awaitingApproval = useMobile((s) => s.awaitingApproval);
  const encrypted = useMobile((s) => (s.snapshot?.requireEncryption ?? true) || s.encryptPref);
  const message = useMobile((s) => s.message);
  const transfers = snapshot?.transfers ?? [];
  const offers = transfers.filter((t) => t.direction === 'to-device' && t.status === 'waiting' && !downloads[t.id]);
  const preparing = transfers.filter((t) => t.direction === 'to-device' && t.status === 'preparing');
  const sending = transfers.filter((t) => t.direction === 'to-desktop' && !FINISHED_STATUSES.includes(t.status));
  const receiving = transfers.filter(
    (t) => t.direction === 'to-device' && !FINISHED_STATUSES.includes(t.status) && !downloads[t.id] && t.status !== 'waiting',
  );
  const hasIncoming = offers.length > 0 || Object.keys(downloads).length > 0 || receiving.length > 0;

  return (
    <div className="mx-auto min-h-full max-w-md px-4 pt-[max(env(safe-area-inset-top),16px)] pb-[max(env(safe-area-inset-bottom),24px)]">
      <header className="flex items-center gap-2.5 px-1 py-2">
        <Logo size={28} />
        <div className="min-w-0 flex-1">
          <p className="truncate text-[17px] font-semibold tracking-tight" data-testid="laptop-name">
            {snapshot?.desktopName ?? 'AirBridge'}
          </p>
          <ConnLine conn={conn} />
        </div>
        <span
          className={cx(
            'inline-flex items-center gap-1 rounded-full px-2.5 py-1 text-[12px] font-medium',
            encrypted ? 'bg-ok-bg text-ok' : 'bg-warn-bg text-ink',
          )}
          data-testid="enc-status"
        >
          {encrypted ? <Lock className="size-3.5" /> : <LockOpen className="size-3.5" />}
          {encrypted ? tr('enc.encrypted') : tr('enc.off')}
        </span>
        <button
          className="flex size-10 items-center justify-center rounded-full text-muted active:bg-surface-2"
          aria-label={tr('main.disconnect')}
          onClick={() => {
            if (window.confirm(tr('main.confirmLeave')))
              void request('POST', '/api/session/logout')
                .catch(() => undefined)
                .finally(() => signOut(null));
          }}
        >
          <LogOut className="size-5" />
        </button>
      </header>

      {awaitingApproval && <Banner>{tr('main.awaitingApproval')}</Banner>}
      {message && <Banner>{message}</Banner>}
      {conn === 'unreachable' && <Banner>{tr('main.bannerUnreachable')}</Banner>}
      {conn === 'offline' && <Banner>{tr('main.bannerOffline')}</Banner>}

      {snapshot && (
        <div
          className={cx(
            'mt-2 flex items-start gap-2.5 rounded-2xl px-4 py-3 text-[13px]',
            snapshot.quickSave ? 'bg-ok-bg text-ink' : 'bg-surface-2 text-muted',
          )}
          data-testid="quick-save-status"
        >
          <Zap className={cx('mt-0.5 size-4 shrink-0', snapshot.quickSave ? 'text-ok' : 'text-faint')} />
          <span>{snapshot.quickSave ? tr('qs.on') : tr('qs.off')}</span>
        </div>
      )}

      <SendCard />

      {sending.length > 0 && (
        <section className="mt-3 rounded-3xl border border-line bg-surface px-4 py-1 ab-enter">
          {sending.map((t) => (
            <TransferRow key={t.id} t={t} subtitle={tr('row.toLaptop')} actions={<CancelButton t={t} />} />
          ))}
        </section>
      )}

      <section className="mt-4 rounded-3xl border border-line bg-surface p-4" data-testid="receive-card">
        <h2 className="text-[17px] font-semibold tracking-tight">{tr('recv.title')}</h2>
        {!hasIncoming && preparing.length === 0 && (
          <p className="mt-3 flex items-center gap-2 text-[14px] text-muted">
            <Inbox className="size-4" /> {tr('recv.empty')}
          </p>
        )}
        {offers.length > 0 && (
          <div className="mt-3 space-y-3">
            {offers.map((t) => (
              <OfferCard key={t.id} t={t} limit={snapshot?.inPageDownloadLimit ?? 0} />
            ))}
          </div>
        )}
        <Downloads />
        {(receiving.length > 0 || preparing.length > 0) && (
          <div className="mt-2">
            {[...preparing, ...receiving].map((t) => (
              <TransferRow key={t.id} t={t} subtitle={tr('row.fromLaptop')} actions={<CancelButton t={t} />} />
            ))}
          </div>
        )}
      </section>

      <p className="mt-8 px-2 text-center text-[12px] text-faint">{tr('footer.local')}</p>
      <LegalLinks />
    </div>
  );
}

function CancelButton({ t }: { t: TransferInfo }) {
  const tr = useT();
  return (
    <button
      className="flex size-9 items-center justify-center rounded-full text-muted active:bg-surface-2"
      aria-label={tr('row.cancel', t.name)}
      onClick={() => void cancelTransfer(t)}
    >
      <X className="size-4" />
    </button>
  );
}

function ConnLine({ conn }: { conn: Conn }) {
  const tr = useT();
  const map: Record<Conn, ['conn.online' | 'conn.connecting' | 'conn.reconnecting' | 'conn.unreachable' | 'conn.offline', 'ok' | 'warn' | 'bad' | 'idle']> = {
    online: ['conn.online', 'ok'],
    connecting: ['conn.connecting', 'warn'],
    reconnecting: ['conn.reconnecting', 'warn'],
    unreachable: ['conn.unreachable', 'bad'],
    offline: ['conn.offline', 'bad'],
  };
  const [key, tone] = map[conn];
  return (
    <p className="flex items-center gap-1.5 text-[13px] text-muted" data-testid="conn-status">
      <Dot tone={tone} /> {tr(key)}
    </p>
  );
}

function Banner({ children }: { children: React.ReactNode }) {
  return <div className="mt-2 rounded-2xl bg-warn-bg px-4 py-3 text-[14px] text-ink">{children}</div>;
}

function SendCard() {
  const tr = useT();
  const selected = useMobile((s) => s.selected);
  const set = useMobile((s) => s.set);
  const uploads = useMobile((s) => s.uploads);
  const conn = useMobile((s) => s.conn);
  const photos = useRef<HTMLInputElement>(null);
  const files = useRef<HTMLInputElement>(null);
  const total = selected.reduce((n, f) => n + f.size, 0);
  const hashing = Object.values(uploads).filter((u) => !u.sha256 && !u.hashError && u.hashProgress < u.file.size);

  const add = (list: FileList | null) => {
    if (!list?.length) return;
    set({ selected: [...useMobile.getState().selected, ...Array.from(list)] });
  };

  return (
    <section className="mt-4 rounded-3xl border border-line bg-surface p-4" data-testid="send-card">
      <h2 className="text-[17px] font-semibold tracking-tight">{tr('send.title')}</h2>
      <EncryptSwitch />
      <div className="mt-3 grid grid-cols-2 gap-2">
        <Button size="lg" className="w-full" icon={<Images className="size-5" />} onClick={() => photos.current?.click()}>
          {tr('send.photos')}
        </Button>
        <Button size="lg" className="w-full" icon={<FileUp className="size-5" />} onClick={() => files.current?.click()}>
          {tr('send.files')}
        </Button>
      </div>
      {/* HEIC/HEIF in the accept list lets iOS hand over originals instead of converting them. */}
      <input
        ref={photos}
        type="file"
        multiple
        accept="image/*,video/*,image/heic,image/heif"
        className="hidden"
        data-testid="photo-input"
        onChange={(e) => {
          add(e.target.files);
          e.target.value = '';
        }}
      />
      <input
        ref={files}
        type="file"
        multiple
        className="hidden"
        data-testid="file-input"
        onChange={(e) => {
          add(e.target.files);
          e.target.value = '';
        }}
      />

      {selected.length > 0 && (
        <>
          <ul className="mt-3 divide-y divide-line">
            {selected.map((f, i) => (
              <li key={`${f.name}-${i}`} className="flex items-center gap-3 py-2.5">
                <span className="text-muted">
                  <FileIcon mime={f.type} name={f.name} />
                </span>
                <div className="min-w-0 flex-1">
                  <p className="truncate text-[15px]">{f.name}</p>
                  <p className="text-[13px] text-muted">{formatBytes(f.size)}</p>
                </div>
                <button
                  className="flex size-9 items-center justify-center rounded-full text-muted active:bg-surface-2"
                  aria-label={tr('send.remove', f.name)}
                  onClick={() => set({ selected: selected.filter((_, j) => j !== i) })}
                >
                  <X className="size-4" />
                </button>
              </li>
            ))}
          </ul>
          <Button
            variant="primary"
            size="lg"
            className="mt-3 w-full"
            disabled={conn !== 'online'}
            icon={<Send className="size-5" />}
            onClick={() => void sendFiles(selected)}
            data-testid="send-button"
          >
            {selected.length === 1 ? tr('send.one', formatBytes(total)) : tr('send.many', selected.length, formatBytes(total))}
          </Button>
        </>
      )}
      {selected.length === 0 && <p className="mt-3 text-[13px] text-muted">{tr('send.hint')}</p>}
      {hashing.length > 0 && <p className="mt-3 text-[12px] text-muted">{tr('send.hashing', hashing.length)}</p>}
    </section>
  );
}

function OfferCard({ t, limit }: { t: TransferInfo; limit: number }) {
  const tr = useT();
  // Encrypted files are always decrypted in the page (the laptop only offers them up to the limit).
  const direct = !t.encrypted && t.size > limit;
  return (
    <div className="rounded-2xl border border-line-strong bg-surface-2 p-4 ab-enter" data-testid="offer">
      <div className="flex items-center gap-3">
        <div className="flex size-12 shrink-0 items-center justify-center rounded-2xl bg-surface text-muted">
          <FileIcon mime={t.mime} name={t.name} className="size-6" />
        </div>
        <div className="min-w-0 flex-1">
          <p className="text-[13px] text-muted">{tr('offer.wants')}</p>
          <p className="flex items-center gap-1 truncate text-[16px] font-semibold">
            {t.encrypted && <Lock className="size-4 shrink-0 text-ok" aria-label={tr('enc.encrypted')} />}
            <span className="truncate">{t.name}</span>
          </p>
          <p className="text-[13px] text-muted">{formatBytes(t.size)}</p>
        </div>
      </div>
      <div className="mt-4 grid grid-cols-2 gap-2">
        <Button size="lg" className="w-full" onClick={() => void declineOffer(t)}>
          {tr('offer.decline')}
        </Button>
        {direct ? (
          // Large files go to Safari's download manager (no memory limit); the laptop verifies every byte it sends.
          <Button variant="primary" size="lg" className="w-full" icon={<ArrowDownToLine className="size-5" />} onClick={() => void directDownload(t)}>
            {tr('offer.download')}
          </Button>
        ) : (
          <Button
            variant="primary"
            size="lg"
            className="w-full"
            icon={<Check className="size-5" />}
            onClick={() => void acceptAndDownload(t)}
            data-testid="accept-offer"
          >
            {tr('offer.accept')}
          </Button>
        )}
      </div>
      {direct && <p className="mt-2 text-[12px] text-muted">{tr('offer.large')}</p>}
    </div>
  );
}

function Downloads() {
  const downloads = useMobile((s) => s.downloads);
  const list = Object.values(downloads);
  if (!list.length) return null;
  return (
    <div className="mt-3 space-y-3">
      {list.map((d) => (
        <DownloadCard key={d.transferId} d={d} />
      ))}
    </div>
  );
}

function DownloadCard({ d }: { d: DownloadTask }) {
  const tr = useT();
  const transfer = useMobile((s) => s.snapshot?.transfers.find((t) => t.id === d.transferId));
  const p = percent(d.received, d.size);
  return (
    <div className="rounded-2xl border border-line bg-surface-2 p-4 ab-enter" data-testid="download">
      <div className="flex items-center gap-3">
        <div className="flex size-11 shrink-0 items-center justify-center rounded-2xl bg-surface text-muted">
          {d.phase === 'ready' ? <ShieldCheck className="size-6 text-ok" /> : <Download className="size-5" />}
        </div>
        <div className="min-w-0 flex-1">
          <p className="truncate text-[15px] font-semibold">{d.name}</p>
          <p className={cx('text-[13px] tabular', d.phase === 'failed' ? 'text-bad' : 'text-muted')}>
            {d.phase === 'downloading' &&
              [tr('dl.progress', formatBytes(d.received), formatBytes(d.size), Math.floor(p)), d.speed ? formatSpeed(d.speed) : '', transfer?.etaSeconds ? formatEta(transfer.etaSeconds) : '']
                .filter(Boolean)
                .join(' · ')}
            {d.phase === 'retrying' && (d.error ?? tr('dl.resuming'))}
            {d.phase === 'verifying' && tr('dl.verifying')}
            {d.phase === 'ready' && tr('dl.verified', formatBytes(d.size))}
            {d.phase === 'failed' && (d.error ?? tr('dl.failed'))}
          </p>
        </div>
      </div>
      {(d.phase === 'downloading' || d.phase === 'retrying' || d.phase === 'verifying') && (
        <div className="mt-3">
          <ProgressBar value={d.phase === 'verifying' ? 100 : p} />
        </div>
      )}
      {d.phase === 'ready' && (
        <div className="mt-3 grid grid-cols-[1fr_auto] gap-2">
          <Button
            variant="primary"
            size="lg"
            className="w-full"
            icon={<Download className="size-5" />}
            onClick={() => saveDownload(d.transferId)}
            data-testid="save-download"
          >
            {tr('dl.save')}
          </Button>
          <Button size="lg" onClick={() => dismissDownload(d.transferId)}>
            {tr('dl.done')}
          </Button>
        </div>
      )}
      {d.phase === 'failed' && (
        <div className="mt-3 flex justify-end">
          <Button size="sm" icon={<RotateCw className="size-3.5" />} onClick={() => dismissDownload(d.transferId)}>
            {tr('dl.dismiss')}
          </Button>
        </div>
      )}
    </div>
  );
}

/** The phone's Encrypt switch. Locked on when the laptop requires encryption; off only after a warning. */
function EncryptSwitch() {
  const tr = useT();
  const required = useMobile((s) => s.snapshot?.requireEncryption ?? true);
  const pref = useMobile((s) => s.encryptPref);
  const on = required || pref;
  return (
    <div className="mt-3 flex items-center gap-3 rounded-2xl bg-surface-2 px-4 py-3" data-testid="encrypt-switch">
      {on ? <Lock className="size-4 shrink-0 text-ok" /> : <LockOpen className="size-4 shrink-0 text-warn" />}
      <div className="min-w-0 flex-1">
        <p className="text-[15px] font-medium">{tr('enc.label')}</p>
        <p className="text-[12px] text-muted">{required ? tr('enc.required') : on ? tr('enc.onHint') : tr('enc.offHint')}</p>
      </div>
      <Toggle
        checked={on}
        disabled={required}
        label={tr('enc.label')}
        onChange={(v) => {
          if (!v && !window.confirm(tr('enc.offWarning'))) return;
          void setEncryptPref(v);
        }}
      />
    </div>
  );
}

export { encryptionOn };
