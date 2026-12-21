import { useCallback, useEffect, useState } from 'react';
import { Loader2 } from 'lucide-react';
import { MainScreen } from '../components/MainScreen';
import { PairScreen } from '../components/PairScreen';
import { LegalSheet } from '../components/Legal';
import type { Health } from '../types/api';
import { useT } from '../i18n';
import { ensureChannel, getDevice, HttpError, laptopReachable, pairRequest, setDevice } from '../services/mobileApi';
import { connectSocket } from '../services/mobileEngine';
import { useMobile } from '../store/mobile';

export function MobileApp() {
  const tr = useT();
  const phase = useMobile((s) => s.phase);
  const set = useMobile((s) => s.set);
  const [desktopName, setDesktopName] = useState<string | null>(null);
  const [bootError, setBootError] = useState<string | null>(null);

  const enter = useCallback(async () => {
    const ch = await ensureChannel().catch(() => null);
    set({ phase: 'ready', message: null, awaitingApproval: ch ? !ch.approved : false });
    connectSocket();
  }, [set]);

  useEffect(() => {
    void (async () => {
      try {
        const health = await pairRequest<Health>('GET', '/api/health');
        setDesktopName(health.name);
        set({ lang: health.language });
        document.documentElement.lang = health.language;
      } catch {
        if (!(await laptopReachable())) {
          setBootError(tr('boot.unreachable'));
          return;
        }
      }
      if (!getDevice()) return set({ phase: 'pair' });
      try {
        await ensureChannel();
        await enter();
      } catch (err) {
        const e = err as HttpError;
        if (e.status === 401) {
          setDevice(null);
          set({ phase: 'pair', message: e.reason === 'address-changed' ? tr('boot.addressChanged') : tr('boot.expired') });
        } else {
          setBootError(e.message);
        }
      }
    })();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [enter, set]);

  let screen;
  if (bootError) {
    screen = (
      <div className="flex min-h-full flex-col items-center justify-center px-8 text-center">
        <p className="text-[17px] font-semibold">{tr('boot.notConnected')}</p>
        <p className="mt-2 text-[15px] text-muted">{bootError}</p>
        <button className="mt-6 h-12 rounded-2xl bg-accent px-6 text-[16px] font-medium text-accent-ink" onClick={() => location.reload()}>
          {tr('common.tryAgain')}
        </button>
      </div>
    );
  } else if (phase === 'boot') {
    screen = (
      <div className="flex min-h-full items-center justify-center">
        <Loader2 className="size-6 animate-spin text-muted" />
      </div>
    );
  } else if (phase === 'pair') {
    screen = <PairScreen desktopName={desktopName} onPaired={() => void enter()} />;
  } else {
    screen = <MainScreen />;
  }
  return (
    <>
      {screen}
      <LegalSheet />
    </>
  );
}
