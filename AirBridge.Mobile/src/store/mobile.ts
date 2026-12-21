import { create } from 'zustand';
import type { DeviceSnapshot } from '../types/api';

export type Phase = 'boot' | 'pair' | 'ready';
export type Conn = 'connecting' | 'online' | 'reconnecting' | 'unreachable' | 'offline';

export interface UploadTask {
  clientId: string;
  file: File;
  transferId: string | null;
  sha256: string | null;
  hashProgress: number;
  hashError: string | null;
  uploading: boolean;
  attempts: number;
  lastAttemptAt: number;
  error: string | null;
  /** End-to-end encrypted (decided when the files were offered). */
  encrypted: boolean;
  /** Bytes the laptop has stored (for progress while encrypted batches are in flight). */
  sent: number;
}

export interface DownloadTask {
  transferId: string;
  name: string;
  size: number;
  received: number;
  speed: number;
  phase: 'downloading' | 'verifying' | 'ready' | 'failed' | 'retrying';
  blobUrl: string | null;
  error: string | null;
  encrypted: boolean;
}

interface MobileState {
  phase: Phase;
  /** UI language – follows the laptop (en, te, hi). */
  lang: string;
  /** Open legal document (privacy, terms, cookies) or null. */
  legal: string | null;
  conn: Conn;
  snapshot: DeviceSnapshot | null;
  selected: File[];
  uploads: Record<string, UploadTask>;
  downloads: Record<string, DownloadTask>;
  message: string | null;
  /** The phone's Encrypt switch (the laptop can require encryption regardless). */
  encryptPref: boolean;
  /** "Confirm every connection" is on and the laptop hasn't approved this connection yet. */
  awaitingApproval: boolean;
  set: (p: Partial<MobileState>) => void;
  patchUpload: (clientId: string, p: Partial<UploadTask>) => void;
  patchDownload: (id: string, p: Partial<DownloadTask>) => void;
}

export const useMobile = create<MobileState>((set) => ({
  phase: 'boot',
  lang: 'en',
  legal: null,
  conn: 'connecting',
  snapshot: null,
  selected: [],
  uploads: {},
  downloads: {},
  message: null,
  encryptPref: localStorage.getItem('airbridge.encrypt') !== '0',
  awaitingApproval: false,
  set: (p) => set(p),
  patchUpload: (clientId, p) =>
    set((s) =>
      s.uploads[clientId] ? { uploads: { ...s.uploads, [clientId]: { ...s.uploads[clientId], ...p } } } : {},
    ),
  patchDownload: (id, p) =>
    set((s) =>
      s.downloads[id] ? { downloads: { ...s.downloads, [id]: { ...s.downloads[id], ...p } } } : {},
    ),
}));
