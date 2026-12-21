import { useEffect, useRef, useState } from 'react';
import { Check, Laptop, Loader2, RefreshCw, ShieldCheck } from 'lucide-react';
import type { PairingStatusInfo } from '../types/api';
import { useNow } from '../hooks/useNow';
import { useT } from '../i18n';
import { guessDeviceName, HttpError, pairRequest, setDevice } from '../services/mobileApi';
import { agree, b64, deviceCredential, fixedEquals, fromB64, newKeyPair, pairCode, pairCommit, randomBytes } from '../services/e2e';
import { LiveSocket } from '../services/socket';
import { useMobile } from '../store/mobile';
import { Button, Logo } from './ui';
import { LegalLinks } from './Legal';

interface Pending {
  id: string;
  secret: string;
  /** Computed on this phone from the key exchange – never received from the network. */
  code: string;
  expiresAt: number;
}

type Status = PairingStatusInfo;

interface Ticket {
  id: string;
  secret: string;
  expiresAt: number;
  pk: string;
  commit: string;
}

export function PairScreen({ desktopName, onPaired }: { desktopName: string | null; onPaired: () => void }) {
  const tr = useT();
  const message = useMobile((s) => s.message);
  const [name, setName] = useState(() => localStorage.getItem('airbridge.name') || guessDeviceName());
  const [pending, setPending] = useState<Pending | null>(null);
  const [status, setStatus] = useState<Status | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(message);
  const now = useNow(500);
  /** Device credential, derived locally and kept in memory until the laptop confirms too. */
  const credential = useRef<Uint8Array | null>(null);

  // Follow the request: WebSocket push ("pairing:changed") plus polling as a fallback.
  useEffect(() => {
    if (!pending) return;
    let stopped = false;
    const poll = async () => {
      try {
        const s = await pairRequest<Status>('GET', `/api/pair/${pending.id}/status`, undefined, {
          'X-Pairing-Secret': pending.secret,
        });
        if (stopped) return;
        setStatus(s);
        if (s.restart) {
          // The laptop asked for a new code: start a fresh exchange automatically.
          stopped = true;
          void start();
          return;
        }
        if (s.status === 'paired' && s.deviceId && credential.current) {
          setDevice({ deviceId: s.deviceId, credential: b64(credential.current) });
          credential.current.fill(0);
          credential.current = null;
          stopped = true;
          onPaired();
        }
      } catch (err) {
        if ((err as HttpError).status === 404 && !stopped) {
          setError(tr('pair.unknown'));
          setPending(null);
        }
      }
    };
    const sock = new LiveSocket(
      { kind: 'pair', id: pending.id, secret: pending.secret },
      { onMessage: (m) => m.type === 'pairing:changed' && void poll() },
    );
    const timer = setInterval(() => void poll(), 2000);
    void poll();
    return () => {
      stopped = true;
      clearInterval(timer);
      sock.close();
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [pending, onPaired]);

  const start = async () => {
    setBusy(true);
    setError(null);
    setStatus(null);
    try {
      localStorage.setItem('airbridge.name', name.trim());
      // 1. Exchange public keys; the laptop commits to its random value before seeing ours.
      const { priv, pub } = newKeyPair();
      const t = await pairRequest<Ticket>('POST', '/api/pair/request', {
        deviceName: name.trim() || guessDeviceName(),
        pk: b64(pub),
      });
      const pkL = fromB64(t.pk, 32);
      const commit = fromB64(t.commit, 32);
      if (!pkL || !commit) throw new Error(tr('pair.badLaptop'));
      // 2. Reveal both random values and check the laptop kept its commitment.
      const nP = randomBytes(32);
      const r = await pairRequest<{ nonce: string }>('POST', `/api/pair/${t.id}/reveal`, { nonce: b64(nP) }, {
        'X-Pairing-Secret': t.secret,
      });
      const nL = fromB64(r.nonce, 32);
      if (!nL || !fixedEquals(commit, pairCommit(pkL, pub, nL))) throw new Error(tr('pair.badLaptop'));
      // 3. Both sides now compute the same 6 digits – unless someone is in the middle.
      const shared = agree(priv, pkL);
      priv.fill(0);
      credential.current = deviceCredential(shared, pub, pkL, nP, nL);
      const code = pairCode(shared, pub, pkL, nP, nL);
      shared.fill(0);
      setPending({ id: t.id, secret: t.secret, code, expiresAt: t.expiresAt });
    } catch (err) {
      const e = err as HttpError;
      setError(e.body?.reason === 'pairing-disabled' ? tr('pair.disabled') : e.message);
    } finally {
      setBusy(false);
    }
  };

  const confirm = async () => {
    if (!pending) return;
    setBusy(true);
    setError(null);
    try {
      const s = await pairRequest<Status>('POST', `/api/pair/${pending.id}/confirm`, { code: pending.code }, {
        'X-Pairing-Secret': pending.secret,
      });
      setStatus((prev) => ({ ...(prev ?? s), ...s }));
    } catch (err) {
      setError((err as Error).message);
      if ((err as HttpError).status === 410 || (err as HttpError).status === 423) setPending(null);
    } finally {
      setBusy(false);
    }
  };

  const cancel = async () => {
    if (pending)
      await pairRequest('POST', `/api/pair/${pending.id}/cancel`, {}, { 'X-Pairing-Secret': pending.secret }).catch(() => undefined);
    credential.current?.fill(0);
    credential.current = null;
    setPending(null);
    setStatus(null);
  };

  const code = pending?.code ?? '';
  const expiresAt = status?.expiresAt ?? pending?.expiresAt ?? 0;
  const left = Math.max(0, Math.ceil((expiresAt - now) / 1000));
  const finished = status && status.status !== 'pending' && status.status !== 'paired';

  return (
    <div className="mx-auto flex min-h-full max-w-md flex-col px-5 pt-[max(env(safe-area-inset-top),24px)] pb-[max(env(safe-area-inset-bottom),24px)]">
      <div className="flex items-center gap-2.5">
        <Logo size={30} />
        <span className="text-[19px] font-semibold tracking-tight">AirBridge</span>
      </div>

      {!pending || finished ? (
        <div className="mt-10 flex flex-1 flex-col ab-enter">
          <h1 className="text-[28px] leading-tight font-semibold tracking-tight" data-testid="pair-title">
            {tr('pair.connectTo', desktopName ?? tr('pair.yourLaptop'))}
          </h1>
          <p className="mt-2 text-[15px] text-muted">{tr('pair.intro')}</p>
          <label className="mt-8 block text-[13px] font-medium text-muted" htmlFor="device-name">
            {tr('pair.deviceName')}
          </label>
          <input
            id="device-name"
            className="mt-1.5 h-12 w-full rounded-xl border border-line-strong bg-surface px-4 text-[17px]"
            value={name}
            maxLength={60}
            autoComplete="off"
            onChange={(e) => setName(e.target.value)}
          />
          {(error || finished) && (
            <p className="mt-4 rounded-xl bg-bad-bg px-4 py-3 text-[14px] text-bad" role="alert">
              {error ??
                (status?.status === 'rejected'
                  ? tr('pair.rejected')
                  : status?.status === 'expired'
                    ? tr('pair.expired')
                    : tr('pair.cancelled'))}
            </p>
          )}
          <div className="mt-auto pt-8">
            <Button variant="primary" size="lg" className="w-full" loading={busy} onClick={() => void start()} data-testid="pair-start">
              {tr('pair.start')}
            </Button>
            <LegalLinks />
          </div>
        </div>
      ) : (
        <div className="mt-10 flex flex-1 flex-col ab-enter">
          <h1 className="text-[26px] leading-tight font-semibold tracking-tight">{tr('pair.checkTitle')}</h1>
          <p className="mt-2 text-[15px] text-muted">{tr('pair.checkText')}</p>
          <div
            className="mt-8 rounded-3xl border border-line bg-surface py-8 text-center font-mono text-[46px] leading-none font-semibold tracking-[0.2em] tabular"
            data-testid="pair-code"
          >
            {code.slice(0, 3)}&thinsp;{code.slice(3)}
          </div>
          <div className="mt-4 grid grid-cols-2 gap-2 text-[14px]">
            <StatusPill icon={<Laptop className="size-4" />} label={tr('pair.laptop')} done={!!status?.desktopConfirmed} />
            <StatusPill icon={<ShieldCheck className="size-4" />} label={tr('pair.thisPhone')} done={!!status?.deviceConfirmed} />
          </div>
          <p className="mt-3 text-center text-[13px] text-muted tabular">
            {left > 0 ? tr('pair.expiresIn', left) : tr('pair.codeExpired')}
          </p>
          {error && (
            <p className="mt-3 rounded-xl bg-bad-bg px-4 py-3 text-[14px] text-bad" role="alert">
              {error}
            </p>
          )}
          <div className="mt-auto space-y-2 pt-8">
            {status?.deviceConfirmed ? (
              <div className="flex h-14 items-center justify-center gap-2 text-[15px] text-muted">
                <Loader2 className="size-4 animate-spin" /> {tr('pair.waitLaptop')}
              </div>
            ) : left > 0 ? (
              <Button
                variant="primary"
                size="lg"
                className="w-full"
                icon={<Check className="size-5" />}
                loading={busy}
                onClick={() => void confirm()}
                data-testid="pair-confirm"
              >
                {tr('pair.match')}
              </Button>
            ) : (
              <Button variant="primary" size="lg" className="w-full" icon={<RefreshCw className="size-5" />} onClick={() => void start()}>
                {tr('pair.newCode')}
              </Button>
            )}
            <Button variant="ghost" size="lg" className="w-full" onClick={() => void cancel()}>
              {tr('common.cancel')}
            </Button>
          </div>
        </div>
      )}
    </div>
  );
}

function StatusPill({ icon, label, done }: { icon: React.ReactNode; label: string; done: boolean }) {
  return (
    <div className="flex items-center justify-center gap-2 rounded-xl border border-line bg-surface px-3 py-2.5">
      <span className="text-muted">{icon}</span>
      <span className="font-medium">{label}</span>
      {done ? <Check className="size-4 text-ok" /> : <Loader2 className="size-4 animate-spin text-faint" />}
    </div>
  );
}
