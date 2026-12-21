import { t } from '../i18n';

export function formatBytes(n: number | null | undefined): string {
  if (n === null || n === undefined || !Number.isFinite(n)) return '–';
  if (n < 1024) return `${n} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let v = n / 1024;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  return `${v >= 100 ? v.toFixed(0) : v.toFixed(1)} ${units[i]}`;
}

export function formatSpeed(bps: number): string {
  if (!bps || bps < 1) return '';
  return `${formatBytes(bps)}/s`;
}

export function formatEta(seconds: number | null | undefined): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds)) return '';
  if (seconds < 1) return t('eta.almost');
  if (seconds < 60) return t('eta.s', Math.ceil(seconds));
  const m = Math.floor(seconds / 60);
  if (m < 60) return t('eta.m', m, Math.round(seconds % 60));
  return t('eta.h', Math.floor(m / 60), m % 60);
}

export function percent(bytes: number, total: number): number {
  if (total <= 0) return 100;
  return Math.min(100, Math.max(0, (bytes / total) * 100));
}
