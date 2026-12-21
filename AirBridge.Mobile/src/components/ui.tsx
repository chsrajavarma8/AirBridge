import type { ButtonHTMLAttributes, ReactNode } from 'react';
import { Loader2 } from 'lucide-react';

export function cx(...parts: (string | false | null | undefined)[]): string {
  return parts.filter(Boolean).join(' ');
}

type Variant = 'primary' | 'secondary' | 'ghost' | 'danger';
type Size = 'sm' | 'md' | 'lg';

const variants: Record<Variant, string> = {
  primary: 'bg-accent text-accent-ink hover:opacity-90 disabled:opacity-40',
  secondary: 'bg-surface text-ink border border-line-strong hover:bg-surface-2 disabled:opacity-50',
  ghost: 'text-ink hover:bg-surface-2 disabled:opacity-40',
  danger: 'bg-surface text-bad border border-line-strong hover:bg-bad-bg disabled:opacity-50',
};
const sizes: Record<Size, string> = {
  sm: 'h-8 px-3 text-[13px] gap-1.5 rounded-lg',
  md: 'h-10 px-4 text-sm gap-2 rounded-xl',
  lg: 'h-14 px-5 text-[17px] gap-2.5 rounded-2xl',
};

export function Button({
  variant = 'secondary',
  size = 'md',
  loading,
  icon,
  className,
  children,
  ...rest
}: ButtonHTMLAttributes<HTMLButtonElement> & {
  variant?: Variant;
  size?: Size;
  loading?: boolean;
  icon?: ReactNode;
}) {
  return (
    <button
      {...rest}
      disabled={rest.disabled || loading}
      className={cx(
        'inline-flex select-none items-center justify-center font-medium whitespace-nowrap transition-[background,opacity] duration-150',
        variants[variant],
        sizes[size],
        className,
      )}
    >
      {loading ? <Loader2 className="size-4 animate-spin" /> : icon}
      {children}
    </button>
  );
}

export function Card({ className, children }: { className?: string; children: ReactNode }) {
  return <section className={cx('rounded-2xl border border-line bg-surface', className)}>{children}</section>;
}

export function CardHeader({
  title,
  subtitle,
  action,
}: {
  title: ReactNode;
  subtitle?: ReactNode;
  action?: ReactNode;
}) {
  return (
    <div className="flex items-start justify-between gap-3 px-5 pt-4 pb-3">
      <div className="min-w-0">
        <h2 className="text-[15px] font-semibold tracking-tight">{title}</h2>
        {subtitle && <p className="mt-0.5 text-[13px] text-muted">{subtitle}</p>}
      </div>
      {action}
    </div>
  );
}

export function ProgressBar({
  value,
  tone = 'default',
}: {
  value: number;
  tone?: 'default' | 'ok' | 'bad' | 'muted';
}) {
  const color = { default: 'bg-accent', ok: 'bg-ok', bad: 'bg-bad', muted: 'bg-faint' }[tone];
  return (
    <div
      className="h-1.5 w-full overflow-hidden rounded-full bg-track"
      role="progressbar"
      aria-valuenow={Math.round(value)}
    >
      <div
        className={cx('h-full rounded-full transition-[width] duration-200', color)}
        style={{ width: `${value}%` }}
      />
    </div>
  );
}

export function Dot({ tone }: { tone: 'ok' | 'warn' | 'bad' | 'idle' }) {
  const c = { ok: 'bg-ok', warn: 'bg-warn', bad: 'bg-bad', idle: 'bg-faint' }[tone];
  return (
    <span className={cx('inline-block size-2 shrink-0 rounded-full', c, tone === 'warn' && 'ab-pulse')} />
  );
}

export function Toggle({
  checked,
  onChange,
  label,
  disabled,
}: {
  checked: boolean;
  onChange: (v: boolean) => void;
  label: string;
  disabled?: boolean;
}) {
  return (
    <button
      type="button"
      role="switch"
      aria-checked={checked}
      aria-label={label}
      disabled={disabled}
      onClick={() => onChange(!checked)}
      className={cx(
        'relative inline-flex h-6 w-10 shrink-0 items-center rounded-full transition-colors duration-150 disabled:opacity-50',
        checked ? 'bg-accent' : 'bg-line-strong',
      )}
    >
      <span
        className={cx(
          'inline-block size-5 rounded-full bg-surface shadow-sm transition-transform duration-150',
          checked ? 'translate-x-[18px]' : 'translate-x-0.5',
        )}
      />
    </button>
  );
}

export function Empty({ icon, title, children }: { icon: ReactNode; title: string; children?: ReactNode }) {
  return (
    <div className="flex flex-col items-center justify-center px-6 py-10 text-center">
      <div className="mb-3 text-faint">{icon}</div>
      <p className="text-sm font-medium">{title}</p>
      {children && <div className="mt-1 max-w-sm text-[13px] text-muted">{children}</div>}
    </div>
  );
}

export function Notice({
  tone,
  title,
  children,
  icon,
}: {
  tone: 'warn' | 'bad' | 'info';
  title: string;
  children?: ReactNode;
  icon?: ReactNode;
}) {
  const styles = {
    warn: 'bg-warn-bg border-warn/30',
    bad: 'bg-bad-bg border-bad/30',
    info: 'bg-surface-2 border-line',
  }[tone];
  return (
    <div className={cx('flex gap-3 rounded-xl border px-4 py-3 text-[13px]', styles)}>
      {icon && (
        <div
          className={cx(
            'mt-0.5 shrink-0',
            tone === 'bad' ? 'text-bad' : tone === 'warn' ? 'text-warn' : 'text-muted',
          )}
        >
          {icon}
        </div>
      )}
      <div className="min-w-0">
        <p className="font-semibold">{title}</p>
        {children && <div className="mt-1 text-muted">{children}</div>}
      </div>
    </div>
  );
}

export function Logo({ size = 28 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 64 64" aria-hidden="true">
      <rect width="64" height="64" rx="15" fill="var(--accent)" />
      <g fill="none" stroke="var(--accent-text)" strokeWidth="4.5" strokeLinecap="round">
        <path d="M14 40a18 18 0 0 1 36 0" />
        <path d="M22 40a10 10 0 0 1 20 0" opacity="0.75" />
      </g>
      <circle cx="32" cy="40" r="3.6" fill="var(--accent-text)" />
      <path d="M10 46h44" stroke="var(--accent-text)" strokeWidth="4.5" strokeLinecap="round" />
    </svg>
  );
}
