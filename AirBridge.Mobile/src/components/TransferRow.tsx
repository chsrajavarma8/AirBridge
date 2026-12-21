import type { ReactNode } from 'react';
import {
  Archive,
  CheckCircle2,
  File,
  FileText,
  Film,
  Image,
  Lock,
  Music,
  Package,
  ShieldCheck,
  XCircle,
} from 'lucide-react';
import type { TransferInfo, TransferStatus } from '../types/api';
import { useT } from '../i18n';
import { formatBytes, formatEta, formatSpeed, percent } from '../services/format';
import { cx, ProgressBar } from './ui';

export function FileIcon({
  mime,
  name,
  className = 'size-5',
}: {
  mime: string;
  name: string;
  className?: string;
}) {
  const ext = name.split('.').pop()?.toLowerCase() ?? '';
  if (mime.startsWith('image/')) return <Image className={className} />;
  if (mime.startsWith('video/')) return <Film className={className} />;
  if (mime.startsWith('audio/')) return <Music className={className} />;
  if (['zip', 'rar', '7z', 'tar', 'gz'].includes(ext)) return <Archive className={className} />;
  if (['apk', 'exe', 'msi', 'dmg', 'ipa'].includes(ext)) return <Package className={className} />;
  if (mime === 'application/pdf' || ['txt', 'doc', 'docx', 'md', 'rtf', 'xlsx', 'pptx'].includes(ext))
    return <FileText className={className} />;
  return <File className={className} />;
}

export function statusTone(s: TransferStatus): 'ok' | 'bad' | 'muted' | 'default' {
  if (s === 'completed') return 'ok';
  if (s === 'failed') return 'bad';
  if (s === 'cancelled') return 'muted';
  return 'default';
}

export function StatusLabel({ t }: { t: TransferInfo }) {
  const tr = useT();
  const tone = statusTone(t.status);
  return (
    <span
      className={cx(
        'inline-flex items-center gap-1 text-[12px] font-medium',
        tone === 'ok' && 'text-ok',
        tone === 'bad' && 'text-bad',
        tone === 'muted' && 'text-faint',
        tone === 'default' && 'text-ink',
      )}
    >
      {t.status === 'completed' && <CheckCircle2 className="size-3.5" />}
      {t.status === 'failed' && <XCircle className="size-3.5" />}
      {tr(`status.${t.status}` as const)}
    </span>
  );
}

/** Progress for the statuses where bytes are meaningful. */
function progressFor(t: TransferInfo): number | null {
  if (
    t.status === 'transferring' ||
    t.status === 'preparing' ||
    t.status === 'verifying' ||
    t.status === 'connecting'
  )
    return t.status === 'verifying' ? 100 : percent(t.bytes, t.size);
  if (t.status === 'completed') return 100;
  return null;
}

export function TransferRow({
  t,
  actions,
  subtitle,
  compact,
}: {
  t: TransferInfo;
  actions?: ReactNode;
  subtitle?: ReactNode;
  compact?: boolean;
}) {
  const tr = useT();
  const p = progressFor(t);
  const live = t.status === 'transferring' || t.status === 'preparing';
  const details: string[] = [];
  if (live) {
    details.push(tr('row.of', formatBytes(t.bytes), formatBytes(t.size)));
    if (t.speed) details.push(formatSpeed(t.speed));
    if (t.status === 'transferring' && t.etaSeconds != null) details.push(formatEta(t.etaSeconds));
  } else {
    details.push(formatBytes(t.size));
  }
  return (
    <div className={cx('flex items-center gap-3', compact ? 'py-2.5' : 'py-3')}>
      <div className="flex size-10 shrink-0 items-center justify-center rounded-xl bg-surface-2 text-muted">
        <FileIcon mime={t.mime} name={t.name} />
      </div>
      <div className="min-w-0 flex-1">
        <div className="flex items-baseline justify-between gap-3">
          <p className="flex min-w-0 items-center gap-1 text-[14px] font-medium" title={t.name}>
            {t.encrypted && (
              <Lock className="size-3.5 shrink-0 text-ok" aria-label={tr('enc.encrypted')} data-testid="row-lock" />
            )}
            <span className="truncate">{t.name}</span>
          </p>
          <div className="shrink-0">
            <StatusLabel t={t} />
          </div>
        </div>
        {p !== null && t.status !== 'completed' && (
          <div className="mt-1.5">
            <ProgressBar value={p} tone={statusTone(t.status)} />
          </div>
        )}
        <div className="mt-1 flex items-center justify-between gap-3 text-[12px] text-muted">
          <span className="tabular truncate">
            {subtitle ? <>{subtitle} · </> : null}
            {t.encrypted ? <>{tr('enc.encrypted')} · </> : null}
            {details.join(' · ')}
            {t.status === 'transferring' && <> · {Math.floor(percent(t.bytes, t.size))}%</>}
          </span>
          {t.status === 'completed' && t.verifiedBy && (
            <span className="inline-flex shrink-0 items-center gap-1 text-ok" title={t.sha256 ?? undefined}>
              <ShieldCheck className="size-3.5" /> {tr('row.verified')}
            </span>
          )}
        </div>
        {t.message && t.status !== 'completed' && (
          <p className={cx('mt-1 text-[12px]', t.status === 'failed' ? 'text-bad' : 'text-muted')}>
            {t.message}
          </p>
        )}
      </div>
      {actions && <div className="flex shrink-0 items-center gap-1.5">{actions}</div>}
    </div>
  );
}
