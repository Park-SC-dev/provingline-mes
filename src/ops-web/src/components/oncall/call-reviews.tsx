import { useEffect, useRef, useState } from 'react'
import { Link, useLocation } from 'react-router'
import { useQueryClient } from '@tanstack/react-query'
import { BellRing, Check, CheckCheck, PhoneCall } from 'lucide-react'
import { ErrorLine, LANGUAGE, OUTCOME, toolText, wallTime } from '@/components/oncall'
import { StatusPill } from '@/components/tone'
import { Badge } from '@/components/ui/badge'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/components/ui/sheet'
import { markReviewed, useReviews, type CallReview } from '@/lib/api'
import { opName, type Tone } from '@/lib/format'
import { EquipmentJump } from '@/components/jump'
import { cn } from '@/lib/utils'

/** How the call ended, as a tone: someone is on it (ok), or a person still has to act (crit). */
const OUTCOME_TONE: Record<string, Tone> = {
  en_route: 'ok', acknowledged: 'ok', resolved: 'idle', declined: 'crit', need_help: 'crit', no_answer: 'crit', failed: 'crit',
}

// The notice opens by itself only when the screens are opened (the first answer after loading), never mid-work, and not on the call screens,
// where the calls are already in view, nor over the help; and once per browser tab for each newer call. After that only the bell opens it.
const SEEN_KEY = 'oncall-reviews-auto-opened'
function lastAutoOpened() {
  try { return Number(sessionStorage.getItem(SEEN_KEY) ?? 0) } catch { return Number.MAX_SAFE_INTEGER }
}
function rememberAutoOpened(callId: number) {
  try { sessionStorage.setItem(SEEN_KEY, String(callId)) } catch { /* private window: it simply opens again next time */ }
}

function duration(r: CallReview) {
  const s = Math.max(0, Math.round((Date.parse(r.endedWall) - Date.parse(r.startedWall)) / 1000))
  return s < 60 ? `${s}초` : `${Math.floor(s / 60)}분 ${s % 60}초`
}

function ReviewCard({ r, onOpen }: { r: CallReview; onOpen: () => void }) {
  const qc = useQueryClient()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>(null)
  const done = async () => {
    if (busy) return
    setBusy(true)
    setError(null)
    try {
      await markReviewed(r.callId)
      await qc.invalidateQueries({ queryKey: ['oncall'] })
    } catch (e) { setError(e) } finally { setBusy(false) }
  }
  const tone = OUTCOME_TONE[r.outcome] ?? 'idle'
  return (
    <li data-testid="review" data-call={r.callId} className={cn('rounded-xl border bg-surface p-4', tone === 'crit' && 'border-crit/40')}>
      <div className="flex flex-wrap items-center gap-2">
        <span className="font-mono text-[13px] font-semibold">{r.equipmentCode}</span>
        <EquipmentJump code={r.equipmentCode} onGo={onOpen} />
        <span className="text-[13px] text-muted-foreground">{r.opCode} {opName(r.opCode)} · 고장 정지</span>
        <StatusPill tone={tone} className="ml-auto">{OUTCOME[r.outcome] ?? r.outcome}</StatusPill>
      </div>
      <p className="mt-2 text-[15px] leading-snug font-semibold">
        {r.person}
        {r.etaMinutes != null ? <>, <span className="tabular-nums">{r.etaMinutes}분</span> 뒤 도착 예정</> : null}
      </p>
      <p className="mt-0.5 text-xs text-muted-foreground tabular-nums">
        {LANGUAGE[r.language] ?? r.language} 통화 · {wallTime(r.endedWall)} 끝 · {duration(r)}
      </p>
      {r.aiSaidKo.length > 0 && (
        <div className="mt-3">
          <div className="text-[11px] font-medium text-muted-foreground">AI가 전한 말 (한국어 기록)</div>
          <ul className="mt-1 space-y-1">
            {r.aiSaidKo.map((t, i) => <li key={i} className="rounded-lg bg-muted px-2.5 py-1.5 text-[13px] leading-relaxed">{t}</li>)}
          </ul>
        </div>
      )}
      <div className="mt-3 flex flex-wrap items-center gap-x-2 gap-y-1 text-[11px] text-muted-foreground">
        <span className="font-medium">AI가 조회한 MES</span>
        <span>{r.tools.length ? r.tools.map(toolText).map(t => t.replace(/^조회: /, '')).join(' · ') : '없음'}</span>
        {r.guardReplaced > 0 && (
          <Badge variant="outline" className="border-warn/40 bg-warn-soft text-[11px] text-[oklch(0.45_0.1_65)]">근거 없는 답 {r.guardReplaced}건 → 확인 불가로 바꿈</Badge>
        )}
      </div>
      {error ? <div className="mt-2"><ErrorLine error={error} /></div> : null}
      <div className="mt-3 flex items-center gap-2">
        <Link to={`/oncall/${r.pageId}`} onClick={onOpen} className="inline-flex h-8 items-center gap-1.5 rounded-md border px-3 text-[13px] hover:bg-muted">
          <PhoneCall className="size-3.5" aria-hidden />통화 기록
        </Link>
        <button type="button" data-testid="review-done" onClick={done} aria-disabled={busy || undefined} aria-label={`${r.equipmentCode} ${r.person} 통화 확인`}
          className="ml-auto inline-flex h-8 items-center gap-1.5 rounded-md bg-primary px-3 text-[13px] font-medium text-primary-foreground transition-transform hover:bg-primary/90 active:scale-[0.98] aria-disabled:opacity-60">
          <Check className="size-3.5" aria-hidden />확인
        </button>
      </div>
    </li>
  )
}

/**
 * The bell in the top bar: every ended AI call nobody has marked read, as a one-glance summary built from the call log (no LLM). On opening the
 * screens it pops up by itself when there is a call this tab has not shown yet, so the morning shift sees the night's calls first; a call that
 * ends while someone is working only raises the bell's count.
 */
export function CallReviews() {
  const q = useReviews()
  const qc = useQueryClient()
  const [open, setOpen] = useState(false)
  const [busyAll, setBusyAll] = useState(false)
  const [allError, setAllError] = useState<unknown>(null)
  const list = q.data ?? []
  const newest = list.reduce((m, r) => Math.max(m, r.callId), 0)

  // The last one marked read: nothing left to show, so the panel goes away.
  const had = useRef(0)
  useEffect(() => {
    if (had.current > 0 && list.length === 0) setOpen(false)
    had.current = list.length
  }, [list.length])

  const loc = useLocation()
  const checked = useRef(false)
  useEffect(() => {
    if (checked.current || !q.data) return
    checked.current = true
    if (newest > 0 && newest > lastAutoOpened() && !/^\/(oncall|help)/.test(loc.pathname)) {
      rememberAutoOpened(newest)
      setOpen(true)
    }
  }, [q.data, newest, loc.pathname])

  const doneAll = async () => {
    if (busyAll) return
    setBusyAll(true)
    setAllError(null)
    try {
      for (const r of list) await markReviewed(r.callId)
    } catch (e) { setAllError(e) } finally {
      // Whatever got marked before a failure leaves the list now, not at the next poll.
      await qc.invalidateQueries({ queryKey: ['oncall'] })
      setBusyAll(false)
    }
  }

  return (
    <>
      <button type="button" data-testid="reviews-button" onClick={() => setOpen(true)}
        aria-label={list.length ? `확인하지 않은 AI 통화 ${list.length}건` : 'AI 통화 알림'}
        className={cn('relative inline-flex h-8 items-center gap-1.5 rounded-md px-2.5 text-[13px] transition-colors',
          list.length ? 'bg-warn-soft font-medium text-[oklch(0.42_0.1_65)] hover:bg-warn-soft/70' : 'text-muted-foreground hover:bg-muted')}>
        <BellRing className="size-4" aria-hidden />
        {list.length ? <span className="tabular-nums">통화 {list.length}</span> : null}
      </button>
      <Sheet open={open} onOpenChange={setOpen}>
        <SheetContent side="right" data-testid="reviews-sheet" className="w-full gap-0 bg-background data-[side=right]:sm:max-w-md">
          <SheetHeader className="border-b bg-surface">
            <SheetTitle>{list.length ? `확인하지 않은 AI 통화 ${list.length}건` : 'AI 통화 알림'}</SheetTitle>
            <SheetDescription>
              요약은 통화 기록의 사실로만 만듭니다.
            </SheetDescription>
          </SheetHeader>
          <div className="min-h-0 flex-1 overflow-y-auto p-4">
            {list.length === 0
              ? <p className="py-10 text-center text-sm text-muted-foreground">확인할 통화가 없습니다.</p>
              : <ul className="space-y-3">{list.map(r => <ReviewCard key={r.callId} r={r} onOpen={() => setOpen(false)} />)}</ul>}
          </div>
          {list.length > 1 && (
            <div className="space-y-2 border-t bg-surface p-3">
              {allError ? <ErrorLine error={allError} /> : null}
              <button type="button" onClick={doneAll} aria-disabled={busyAll || undefined}
                className="inline-flex h-9 w-full items-center justify-center gap-1.5 rounded-md border text-[13px] font-medium hover:bg-muted aria-disabled:opacity-60">
                <CheckCheck className="size-4" aria-hidden />모두 확인
              </button>
            </div>
          )}
        </SheetContent>
      </Sheet>
    </>
  )
}
