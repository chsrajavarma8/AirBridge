import { useEffect, useState, type ReactNode } from 'react';
import { X } from 'lucide-react';
import { useT } from '../i18n';
import { useMobile } from '../store/mobile';

const DOCS = ['privacy', 'terms', 'cookies'] as const;

export function LegalLinks() {
  const tr = useT();
  const set = useMobile((s) => s.set);
  return (
    <p className="mt-6 flex justify-center gap-4 text-[13px] text-muted">
      {DOCS.map((d) => (
        <button key={d} className="underline-offset-2 active:underline" onClick={() => set({ legal: d })}>
          {tr(`legal.${d}`)}
        </button>
      ))}
    </p>
  );
}

/** Full-screen reader for the laptop's bundled policy documents (/legal/*.md). */
export function LegalSheet() {
  const tr = useT();
  const doc = useMobile((s) => s.legal);
  const set = useMobile((s) => s.set);
  const [text, setText] = useState<string | null>(null);
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    if (!doc) return;
    setText(null);
    setFailed(false);
    fetch(`/legal/${doc}.md`, { cache: 'no-store' })
      .then((r) => (r.ok ? r.text() : Promise.reject(new Error(String(r.status)))))
      .then(setText)
      .catch(() => setFailed(true));
  }, [doc]);

  if (!doc) return null;
  return (
    <div className="fixed inset-0 z-50 flex flex-col bg-bg ab-enter" role="dialog" aria-modal="true">
      <div className="flex items-center justify-end px-3 pt-[max(env(safe-area-inset-top),12px)]">
        <button
          className="flex size-11 items-center justify-center rounded-full text-muted active:bg-surface-2"
          aria-label={tr('common.close')}
          onClick={() => set({ legal: null })}
        >
          <X className="size-5" />
        </button>
      </div>
      <div className="flex-1 overflow-y-auto px-5 pb-[max(env(safe-area-inset-bottom),24px)]">
        <article className="mx-auto max-w-md text-[15px] leading-relaxed">
          {failed ? <p className="text-muted">{tr('legal.error')}</p> : text === null ? <p className="text-muted">{tr('legal.loading')}</p> : renderMarkdown(text)}
        </article>
      </div>
    </div>
  );
}

/** Minimal Markdown (headings, paragraphs, bullet lists, **bold**, `code`) rendered as React nodes – never as HTML. */
function renderMarkdown(md: string): ReactNode[] {
  const out: ReactNode[] = [];
  let para: string[] = [];
  let list: string[] = [];
  const flush = () => {
    if (para.length) out.push(<p key={out.length} className="mb-3">{inline(para.join(' '))}</p>);
    if (list.length)
      out.push(
        <ul key={out.length} className="mb-3 list-disc space-y-1 pl-5">
          {list.map((li, i) => <li key={i}>{inline(li)}</li>)}
        </ul>,
      );
    para = [];
    list = [];
  };
  for (const raw of md.replace(/\r/g, '').split('\n')) {
    const line = raw.trimEnd();
    const h = /^(#{1,4})\s+(.*)$/.exec(line);
    if (!line.trim()) { flush(); continue; }
    if (h) {
      flush();
      const level = h[1].length;
      const cls = level === 1 ? 'mb-4 text-[26px] font-semibold tracking-tight' : level === 2 ? 'mt-6 mb-2 text-[19px] font-semibold' : 'mt-4 mb-2 text-[16px] font-semibold';
      out.push(<p key={out.length} className={cls} role="heading" aria-level={level}>{inline(h[2])}</p>);
      continue;
    }
    const li = /^\s*[-*]\s+(.*)$/.exec(line);
    if (li) {
      if (para.length) flush();
      list.push(li[1]);
      continue;
    }
    if (list.length) flush();
    para.push(line.trim());
  }
  flush();
  return out;
}

function inline(text: string): ReactNode[] {
  const parts: ReactNode[] = [];
  const re = /\*\*(.+?)\*\*|`([^`]+)`|\[([^\]]+)\]\(([^)\s]+)\)/g;
  let last = 0;
  let m: RegExpExecArray | null;
  while ((m = re.exec(text))) {
    if (m.index > last) parts.push(text.slice(last, m.index));
    if (m[1]) parts.push(<b key={parts.length}>{m[1]}</b>);
    else if (m[2]) parts.push(<code key={parts.length} className="rounded bg-surface-2 px-1 text-[13px]">{m[2]}</code>);
    else parts.push(<span key={parts.length}>{m[3]}</span>); // links are shown as text only
    last = m.index + m[0].length;
  }
  if (last < text.length) parts.push(text.slice(last));
  return parts;
}
