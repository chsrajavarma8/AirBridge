// Shapes of the AirBridge desktop server's JSON (camelCase), validated at runtime with Zod
// where they arrive unsolicited (WebSocket pushes).
import { z } from 'zod';

export const TransferStatusSchema = z.enum([
  'waiting',
  'connecting',
  'preparing',
  'transferring',
  'verifying',
  'completed',
  'failed',
  'cancelled',
]);
export type TransferStatus = z.infer<typeof TransferStatusSchema>;

export const FINISHED_STATUSES: readonly TransferStatus[] = ['completed', 'failed', 'cancelled'];

export const TransferInfoSchema = z.object({
  id: z.string(),
  batchId: z.string(),
  direction: z.enum(['to-desktop', 'to-device']),
  deviceId: z.string(),
  deviceName: z.string(),
  name: z.string(),
  relativePath: z.string().nullish(),
  size: z.number(),
  mime: z.string(),
  status: TransferStatusSchema,
  bytes: z.number(),
  speed: z.number(),
  etaSeconds: z.number().nullish(),
  sha256: z.string().nullish(),
  verifiedBy: z.enum(['device', 'desktop']).nullish(),
  message: z.string().nullish(),
  createdAt: z.number(),
  updatedAt: z.number(),
  startedAt: z.number().nullish(),
  finishedAt: z.number().nullish(),
  encrypted: z.boolean().default(false),
});
export type TransferInfo = z.infer<typeof TransferInfoSchema>;

export const DeviceSnapshotSchema = z.object({
  desktopName: z.string(),
  device: z.object({ id: z.string(), name: z.string(), expiresAt: z.number() }),
  transfers: z.array(TransferInfoSchema),
  inPageDownloadLimit: z.number(),
  quickSave: z.boolean(),
  language: z.string(),
  requireEncryption: z.boolean().default(true),
});
export type DeviceSnapshot = z.infer<typeof DeviceSnapshotSchema>;

export const ServerMessageSchema = z.discriminatedUnion('type', [
  z.object({ type: z.literal('state'), data: DeviceSnapshotSchema }),
  z.object({ type: z.literal('pairing:changed') }),
  z.object({ type: z.literal('session:revoked') }),
  z.object({ type: z.literal('session:closed') }),
  z.object({ type: z.literal('connection:pending') }),
  z.object({ type: z.literal('connection:approved') }),
  z.object({ type: z.literal('ping') }),
]);
export type ServerMessage = z.infer<typeof ServerMessageSchema>;

export type PairingStatus = 'pending' | 'paired' | 'rejected' | 'expired' | 'cancelled';

/** /api/pair/{id}/status (the code is never sent – each side computes it from the key exchange). */
export interface PairingStatusInfo {
  id: string;
  deviceName: string;
  expiresAt: number;
  desktopConfirmed: boolean;
  deviceConfirmed: boolean;
  status: PairingStatus;
  restart: boolean;
  deviceId?: string;
}

export interface Health {
  ok: boolean;
  app: string;
  version: string;
  name: string;
  server: string;
  language: string;
}
