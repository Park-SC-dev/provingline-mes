import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { Link, useLocation, useParams } from 'react-router'
import { ArrowLeft, ArrowRight, BookOpenText, Check, ChevronRight, ExternalLink, Lightbulb, Search } from 'lucide-react'
import { ARTICLES, GLOSSARY, GROUPS, type HelpArticle, type HelpMark } from '@/help/articles'
import SHOTS from '@/help/shots.json'
import { cn } from '@/lib/utils'

type Shot = { w: number; h: number; marks: Record<string, number[]> }
const shots = SHOTS as Record<string, Shot>

// Opening any help page marks the help as seen, so the top bar stops pointing at it (app-shell HelpLink).
export const HELP_SEEN_KEY = 'help-seen'
function markSeen() {
  try { localStorage.setItem(HELP_SEEN_KEY, '1') } catch { /* private window: the hint simply stays */ }
}

const norm = (s: string) => s.toLowerCase().replace(/\s+/g, '')

/** Articles and glossary entries whose words contain every word of the query. */
function search(q: string) {
  const words = q.trim().toLowerCase().split(/\s+/).filter(Boolean).map(norm)
  if (!words.length) return null
  const hit = (text: string) => words.every(w => norm(text).includes(w))
  return {
    articles: ARTICLES.filter(a => hit([a.title, a.summary, a.why ?? '', ...(a.marks ?? []).flatMap(m => [m.title, m.body]), ...(a.steps ?? []).flatMap(s => [s.title, s.body])].join(' '))),
    terms: GLOSSARY.filter(g => hit(g.term + ' ' + g.body)),
  }
}

function SearchBox({ value, onChange, autoFocus }: { value: string; onChange: (v: string) => void; autoFocus?: boolean }) {
  return (
    <label className="flex h-10 items-center gap-2 rounded-xl border bg-surface px-3 focus-within:ring-3 focus-within:ring-ring/30">
      <Search className="size-4 shrink-0 text-muted-foreground" aria-hidden />
      <input value={value} onChange={e => onChange(e.target.value)} autoFocus={autoFocus} placeholder="예: Hold, 불량, 통화, 공장 시각"
        aria-label="도움말 찾기" className="h-full min-w-0 flex-1 bg-transparent text-sm outline-none placeholder:text-muted-foreground/70" />
    </label>
  )
}

function Nav({ current }: { current?: string }) {
  return (
    <nav aria-label="도움말 목차" className="space-y-5">
      {GROUPS.map(g => (
        <div key={g}>
          <div className="px-2 text-[11px] font-medium text-muted-foreground">{g}</div>
          <ul className="mt-1 space-y-0.5">
            {ARTICLES.filter(a => a.group === g).map(a => (
              <li key={a.slug}>
                <Link to={`/help/${a.slug}`} aria-current={current === a.slug ? 'page' : undefined}
                  className={cn('block rounded-lg px-2 py-1.5 text-[13px] transition-colors hover:bg-muted',
                    current === a.slug ? 'bg-surface font-semibold text-foreground shadow-[0_0_0_1px_var(--border)]' : 'text-muted-foreground')}>
                  {a.title}
                </Link>
              </li>
            ))}
          </ul>
        </div>
      ))}
      <div>
        <div className="px-2 text-[11px] font-medium text-muted-foreground">참고</div>
        <Link to="/help/glossary" aria-current={current === 'glossary' ? 'page' : undefined}
          className={cn('mt-1 block rounded-lg px-2 py-1.5 text-[13px] hover:bg-muted', current === 'glossary' ? 'bg-surface font-semibold shadow-[0_0_0_1px_var(--border)]' : 'text-muted-foreground')}>
          용어집
        </Link>
      </div>
    </nav>
  )
}

function Results({ r }: { r: NonNullable<ReturnType<typeof search>> }) {
  if (!r.articles.length && !r.terms.length) return <p className="py-8 text-center text-sm text-muted-foreground">찾는 낱말이 들어간 도움말이 없습니다. 다른 낱말로 찾아보세요.</p>
  return (
    <div data-testid="help-results" className="space-y-6">
      {r.articles.length > 0 && (
        <ul className="space-y-2">
          {r.articles.map(a => (
            <li key={a.slug}><Link to={`/help/${a.slug}`} className="block rounded-xl border bg-surface p-4 hover:border-primary/40">
              <div className="text-[11px] text-muted-foreground">{a.group}</div>
              <div className="font-semibold">{a.title}</div>
              <p className="mt-0.5 text-[13px] text-muted-foreground">{a.summary}</p>
            </Link></li>
          ))}
        </ul>
      )}
      {r.terms.length > 0 && (
        <div>
          <div className="mb-2 text-xs font-medium text-muted-foreground">용어</div>
          <ul className="space-y-2">
            {r.terms.map(g => (
              <li key={g.id}><Link to={`/help/glossary#${g.id}`} className="block rounded-xl border bg-surface p-3 hover:border-primary/40">
                <span className="font-semibold">{g.term}</span>
                <p className="mt-0.5 text-[13px] text-muted-foreground">{g.body}</p>
              </Link></li>
            ))}
          </ul>
        </div>
      )}
    </div>
  )
}

/**
 * Where each marker sits, in picture pixels: on the top-left corner of its part (so it covers as little of the part as it can), kept a full marker
 * inside the picture, and moved along until it is clear of every marker placed before it (right first, then down a row). r is the marker's
 * radius in picture pixels at the size the picture is shown.
 */
export function placeMarkers(boxes: number[][], w: number, h: number, r: number) {
  const placed: [number, number][] = []
  const clampX = (x: number) => Math.min(w - r - 2, Math.max(r + 2, x))
  const clampY = (y: number) => Math.min(h - r - 2, Math.max(r + 2, y))
  // Clear on one axis at least, so not even the corners of two markers touch.
  const free = (x: number, y: number) => placed.every(([px, py]) => Math.abs(px - x) >= 2 * r || Math.abs(py - y) >= 2 * r)
  for (const [bx, by] of boxes) {
    let x = clampX(bx + r * 0.4)
    let y = clampY(by + r * 0.4)
    for (let tries = 0; !free(x, y) && tries < 60; tries++) {
      x += 2 * r
      if (x > w - r - 2) { x = clampX(bx + r * 0.4); y = clampY(y + 2 * r) }
    }
    placed.push([x, y])
  }
  return placed
}

/** The screen's picture with a numbered marker on each part; the marker and its line below light up together. */
function AnnotatedShot({ name, marks, active, onActive }: { name: string; marks: HelpMark[]; active: number | null; onActive: (n: number | null) => void }) {
  const shot = shots[name]
  const frame = useRef<HTMLDivElement>(null)
  const [shown, setShown] = useState(860) // the picture's width on screen; markers are 28 px there whatever the picture's own size
  useLayoutEffect(() => {
    const el = frame.current
    if (!el) return
    setShown(el.clientWidth || 860) // at once: a background tab may not run the observer until it is shown
    const ro = new ResizeObserver(() => setShown(el.clientWidth || 860))
    ro.observe(el)
    return () => ro.disconnect()
  }, [])
  if (!shot) return null
  const pct = (v: number, of: number) => `${(v / of) * 100}%`
  const at = placeMarkers(marks.map(m => shot.marks[m.key] ?? [0, 0, 0, 0]), shot.w, shot.h, 16 * (shot.w / shown)) // 14 px marker radius plus a 2 px margin on screen
  return (
    <figure data-testid="help-shot" className="overflow-hidden rounded-2xl border bg-muted/40 p-1.5">
      <div ref={frame} className="relative overflow-hidden rounded-xl border bg-surface" style={{ aspectRatio: `${shot.w} / ${shot.h}` }}>
        <img src={`/help/${name}.jpg`} alt={`${name} 화면`} loading="lazy" className="absolute inset-0 size-full object-cover" />
        {marks.map((m, i) => {
          const b = shot.marks[m.key]
          if (!b) return null
          const [x, y, w, h] = b
          const on = active === i
          return (
            <div key={m.key}>
              <div aria-hidden className={cn('pointer-events-none absolute rounded-lg border-2 transition-all duration-200',
                on ? 'border-primary bg-primary/10 opacity-100' : 'border-primary/0 opacity-0')}
                style={{ left: pct(x, shot.w), top: pct(y, shot.h), width: pct(w, shot.w), height: pct(h, shot.h) }} />
              <button type="button" data-testid="help-marker" onMouseEnter={() => onActive(i)} onMouseLeave={() => onActive(null)} onFocus={() => onActive(i)} onBlur={() => onActive(null)}
                onClick={() => document.getElementById(`mark-${m.key}`)?.scrollIntoView({ behavior: 'smooth', block: 'nearest' })}
                aria-label={`${i + 1}. ${m.title}`}
                className={cn('absolute z-10 grid size-7 -translate-x-1/2 -translate-y-1/2 place-items-center rounded-full border-2 border-surface text-[13px] font-bold shadow-md transition-transform',
                  on ? 'scale-125 bg-primary text-primary-foreground' : 'bg-[oklch(0.45_0.12_25)] text-white')}
                style={{ left: pct(at[i][0], shot.w), top: pct(at[i][1], shot.h) }}>
                {i + 1}
              </button>
            </div>
          )
        })}
      </div>
      <figcaption className="px-2 pt-2 pb-1 text-[11px] text-muted-foreground">번호에 마우스를 올리면 그 부분이 표시됩니다. 실제 화면을 찍은 그림이라 숫자는 지금과 다를 수 있습니다.</figcaption>
    </figure>
  )
}

function useStepsDone(slug: string, count: number) {
  const key = `help-steps-${slug}`
  const [done, setDone] = useState<boolean[]>(() => {
    try { const v = JSON.parse(localStorage.getItem(key) ?? '[]'); return Array.from({ length: count }, (_, i) => !!v[i]) } catch { return Array(count).fill(false) }
  })
  const toggle = (i: number) => setDone(d => {
    const next = d.map((v, k) => (k === i ? !v : v))
    try { localStorage.setItem(key, JSON.stringify(next)) } catch { /* keeps working, just not remembered */ }
    return next
  })
  return [done, toggle] as const
}

function Steps({ a }: { a: HelpArticle }) {
  const steps = a.steps ?? []
  const [done, toggle] = useStepsDone(a.slug, steps.length)
  const n = done.filter(Boolean).length
  if (!steps.length) return null
  return (
    <section aria-labelledby="steps-h" className="rounded-2xl border bg-surface p-5">
      <div className="flex items-center gap-3">
        <h2 id="steps-h" className="text-base font-semibold">따라 해 보기</h2>
        <span className="ml-auto text-xs text-muted-foreground tabular-nums">{n} / {steps.length} 완료</span>
      </div>
      <div className="mt-2 h-1 overflow-hidden rounded-full bg-muted" aria-hidden>
        <div className="h-full rounded-full bg-primary transition-[width] duration-300" style={{ width: `${(n / steps.length) * 100}%` }} />
      </div>
      <ol className="mt-4 space-y-3">
        {steps.map((s, i) => (
          <li key={i} className="flex gap-3">
            <button type="button" onClick={() => toggle(i)} aria-pressed={done[i]} aria-label={`${i + 1}단계 ${done[i] ? '완료 취소' : '완료로 표시'}`}
              className={cn('mt-0.5 grid size-6 shrink-0 place-items-center rounded-full border text-xs font-semibold transition-colors',
                done[i] ? 'border-primary bg-primary text-primary-foreground' : 'bg-surface text-muted-foreground hover:border-primary/50')}>
              {done[i] ? <Check className="size-3.5" aria-hidden /> : i + 1}
            </button>
            <div className={cn('min-w-0', done[i] && 'opacity-60')}>
              <div className="text-sm font-semibold">{s.title}</div>
              <p className="mt-0.5 text-[13px] leading-relaxed text-muted-foreground">{s.body}</p>
            </div>
          </li>
        ))}
      </ol>
    </section>
  )
}

function Article({ a }: { a: HelpArticle }) {
  const [active, setActive] = useState<number | null>(null)
  const i = ARTICLES.findIndex(x => x.slug === a.slug)
  const prev = ARTICLES[i - 1]
  const next = ARTICLES[i + 1]
  const terms = (a.terms ?? []).map(id => GLOSSARY.find(g => g.id === id)).filter(Boolean) as typeof GLOSSARY
  useEffect(() => { document.title = `${a.title} · 도움말 · ProvingLine` }, [a.title])
  return (
    <article data-testid="help-article" className="min-w-0 space-y-7">
      <header>
        <div className="flex items-center gap-1 text-xs text-muted-foreground">
          <Link to="/help" className="hover:text-foreground">도움말</Link><ChevronRight className="size-3" aria-hidden /><span>{a.group}</span>
        </div>
        <h1 className="mt-2 text-[26px] font-semibold tracking-tight">{a.title}</h1>
        <p className="mt-2 max-w-[65ch] text-[15px] leading-relaxed text-muted-foreground">{a.summary}</p>
        {a.open && (
          <Link to={a.open.to} data-testid="help-open" className="mt-4 inline-flex h-9 items-center gap-1.5 rounded-lg bg-primary px-3.5 text-[13px] font-medium text-primary-foreground hover:bg-primary/90 active:scale-[0.98]">
            {a.open.label}<ExternalLink className="size-3.5" aria-hidden />
          </Link>
        )}
      </header>

      {a.why && (
        <section className="flex gap-3 rounded-2xl border border-info/25 bg-info-soft p-4">
          <Lightbulb className="mt-0.5 size-4 shrink-0 text-info" aria-hidden />
          <div>
            <h2 className="text-sm font-semibold text-info">왜 필요한가요</h2>
            <p className="mt-1 max-w-[70ch] text-[13.5px] leading-relaxed">{a.why}</p>
          </div>
        </section>
      )}

      {a.shot && a.marks && (
        <section aria-labelledby="parts-h" className="space-y-4">
          <h2 id="parts-h" className="text-base font-semibold">화면 살펴보기</h2>
          <AnnotatedShot name={a.shot} marks={a.marks} active={active} onActive={setActive} />
          <ol className="grid gap-2 md:grid-cols-2">
            {a.marks.map((m, k) => (
              <li key={m.key} id={`mark-${m.key}`} onMouseEnter={() => setActive(k)} onMouseLeave={() => setActive(null)}
                className={cn('flex gap-3 rounded-xl border bg-surface p-3.5 transition-colors', active === k && 'border-primary/50 bg-primary/5')}>
                <span className={cn('grid size-6 shrink-0 place-items-center rounded-full text-xs font-bold text-white', active === k ? 'bg-primary' : 'bg-[oklch(0.45_0.12_25)]')}>{k + 1}</span>
                <div className="min-w-0">
                  <div className="text-sm font-semibold">{m.title}</div>
                  <p className="mt-0.5 text-[13px] leading-relaxed text-muted-foreground">{m.body}</p>
                </div>
              </li>
            ))}
          </ol>
        </section>
      )}

      <Steps a={a} />

      {a.faq && a.faq.length > 0 && (
        <section aria-labelledby="faq-h">
          <h2 id="faq-h" className="mb-3 text-base font-semibold">자주 묻는 질문</h2>
          <div className="divide-y rounded-2xl border bg-surface">
            {a.faq.map((f, k) => (
              <details key={k} className="group px-4 py-3">
                <summary className="flex cursor-pointer list-none items-center gap-2 text-sm font-medium">
                  <ChevronRight className="size-4 shrink-0 text-muted-foreground transition-transform group-open:rotate-90" aria-hidden />{f.q}
                </summary>
                <p className="mt-2 pl-6 text-[13px] leading-relaxed text-muted-foreground">{f.a}</p>
              </details>
            ))}
          </div>
        </section>
      )}

      {terms.length > 0 && (
        <section aria-labelledby="terms-h">
          <h2 id="terms-h" className="mb-3 text-base font-semibold">이 화면의 용어</h2>
          <dl className="grid gap-2 md:grid-cols-2">
            {terms.map(g => (
              <div key={g.id} className="rounded-xl border bg-surface p-3.5">
                <dt className="text-sm font-semibold"><Link to={`/help/glossary#${g.id}`} className="hover:underline">{g.term}</Link></dt>
                <dd className="mt-0.5 text-[13px] leading-relaxed text-muted-foreground">{g.body}</dd>
              </div>
            ))}
          </dl>
        </section>
      )}

      <nav aria-label="이전·다음 도움말" className="grid gap-3 border-t pt-5 sm:grid-cols-2">
        {prev ? <Link to={`/help/${prev.slug}`} className="rounded-xl border bg-surface p-3.5 hover:border-primary/40">
          <span className="flex items-center gap-1 text-xs text-muted-foreground"><ArrowLeft className="size-3" aria-hidden />이전</span>
          <span className="text-sm font-semibold">{prev.title}</span>
        </Link> : <span />}
        {next && <Link to={`/help/${next.slug}`} className="rounded-xl border bg-surface p-3.5 text-right hover:border-primary/40">
          <span className="flex items-center justify-end gap-1 text-xs text-muted-foreground">다음<ArrowRight className="size-3" aria-hidden /></span>
          <span className="text-sm font-semibold">{next.title}</span>
        </Link>}
      </nav>
    </article>
  )
}

function Home() {
  const start = ARTICLES[0]
  useEffect(() => { document.title = '도움말 · ProvingLine' }, [])
  return (
    <div className="min-w-0 space-y-8">
      <header>
        <h1 className="text-[26px] font-semibold tracking-tight">무엇을 도와드릴까요?</h1>
        <p className="mt-2 max-w-[65ch] text-[15px] leading-relaxed text-muted-foreground">화면마다 무엇을 보여 주는지, 어떻게 쓰는지를 실제 화면 그림과 함께 설명합니다. 공장이나 MES를 처음 접해도 읽을 수 있게 썼습니다.</p>
      </header>
      <Link to={`/help/${start.slug}`} data-testid="help-start" className="group flex items-center gap-4 rounded-2xl border border-primary/30 bg-primary/5 p-5 hover:border-primary/60">
        <span className="grid size-11 shrink-0 place-items-center rounded-xl bg-primary text-primary-foreground"><BookOpenText className="size-5" aria-hidden /></span>
        <span className="min-w-0">
          <span className="block font-semibold">처음이라면 여기부터: {start.title}</span>
          <span className="mt-0.5 block text-[13px] text-muted-foreground">{start.summary}</span>
        </span>
        <ArrowRight className="ml-auto size-5 shrink-0 text-primary transition-transform group-hover:translate-x-0.5" aria-hidden />
      </Link>
      {GROUPS.filter(g => g !== '시작하기').map(g => (
        <section key={g} aria-labelledby={`g-${g}`}>
          <h2 id={`g-${g}`} className="mb-3 text-sm font-semibold text-muted-foreground">{g}</h2>
          <ul className="grid gap-3 md:grid-cols-2">
            {ARTICLES.filter(a => a.group === g).map(a => (
              <li key={a.slug}><Link to={`/help/${a.slug}`} className="flex h-full flex-col rounded-xl border bg-surface p-4 transition-colors hover:border-primary/40">
                <span className="font-semibold">{a.title}</span>
                <span className="mt-1 text-[13px] leading-relaxed text-muted-foreground">{a.summary}</span>
              </Link></li>
            ))}
          </ul>
        </section>
      ))}
      <Link to="/help/glossary" className="flex items-center gap-2 rounded-xl border bg-surface p-4 hover:border-primary/40">
        <span className="font-semibold">용어집</span><span className="text-[13px] text-muted-foreground">lot, Hold, NG, 공장 시각처럼 화면에 나오는 말을 풀어 씁니다.</span>
        <ArrowRight className="ml-auto size-4 text-muted-foreground" aria-hidden />
      </Link>
    </div>
  )
}

function Glossary() {
  const { hash } = useLocation()
  useEffect(() => {
    document.title = '용어집 · 도움말 · ProvingLine'
    if (hash) document.getElementById(hash.slice(1))?.scrollIntoView({ block: 'center' })
  }, [hash])
  const sorted = useMemo(() => [...GLOSSARY].sort((a, b) => a.term.localeCompare(b.term, 'ko')), [])
  return (
    <article className="min-w-0 space-y-6">
      <header>
        <div className="flex items-center gap-1 text-xs text-muted-foreground"><Link to="/help" className="hover:text-foreground">도움말</Link><ChevronRight className="size-3" aria-hidden /><span>참고</span></div>
        <h1 className="mt-2 text-[26px] font-semibold tracking-tight">용어집</h1>
        <p className="mt-2 text-[15px] text-muted-foreground">화면에 나오는 말을 처음 듣는 사람 눈높이로 풀었습니다.</p>
      </header>
      <dl className="divide-y rounded-2xl border bg-surface">
        {sorted.map(g => {
          const see = g.see ? ARTICLES.find(a => a.slug === g.see) : null
          return (
            <div key={g.id} id={g.id} className={cn('scroll-mt-24 px-5 py-4', hash === `#${g.id}` && 'bg-primary/5')}>
              <dt className="font-semibold">{g.term}</dt>
              <dd className="mt-1 max-w-[70ch] text-[13.5px] leading-relaxed text-muted-foreground">
                {g.body}
                {see && <> <Link to={`/help/${see.slug}`} className="whitespace-nowrap text-primary hover:underline">{see.title} 도움말 →</Link></>}
              </dd>
            </div>
          )
        })}
      </dl>
    </article>
  )
}

/** /help, /help/:slug and /help/glossary: a help center with a contents list and search beside every page. */
export default function HelpPage() {
  const { slug } = useParams()
  const [q, setQ] = useState('')
  useEffect(markSeen, [])
  useEffect(() => { setQ('') }, [slug])
  const results = search(q)
  const article = slug ? ARTICLES.find(a => a.slug === slug) : undefined
  const body = results ? <Results r={results} />
    : slug === 'glossary' ? <Glossary />
    : article ? <Article key={article.slug} a={article} />
    : slug ? <p className="text-sm text-muted-foreground">그런 도움말이 없습니다. <Link to="/help" className="text-primary hover:underline">도움말 처음으로</Link></p>
    : <Home />
  return (
    <div className="grid gap-8 lg:grid-cols-[220px_minmax(0,1fr)]">
      <aside className="space-y-4 lg:sticky lg:top-20 lg:max-h-[calc(100dvh-6rem)] lg:self-start lg:overflow-y-auto">
        <SearchBox value={q} onChange={setQ} />
        <div className="max-lg:hidden"><Nav current={slug} /></div>
      </aside>
      <div className="max-w-[880px] min-w-0">{body}</div>
    </div>
  )
}
