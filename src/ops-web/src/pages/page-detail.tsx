import { useEffect, useRef, useState } from 'react'
import { Link, useParams } from 'react-router'
import { useQueryClient } from '@tanstack/react-query'
import { ArrowLeft, Box, History, Phone, PhoneIncoming, RefreshCw, Workflow } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import { Panel } from '@/components/dash'
import { RollText, useArrivals } from '@/components/motion'
import { DemoBand, ErrorLine, LANGUAGE, PageStatusPill, outcomeText, toolText, wallTime } from '@/components/oncall'
import { Badge } from '@/components/ui/badge'
import { Skeleton } from '@/components/ui/skeleton'
import { markReviewed, retranslate, usePage, usePeople, type CallSummary, type CallTurnView, type PageEvent } from '@/lib/api'
import { opName } from '@/lib/format'
import { cn } from '@/lib/utils'

/**
 * What one event says, in Korean only. A messenger message is in the person's own language, so its text stays in the inbox and the timeline says
 * only who got it; call_ended carries the outcome code.
 */
function eventText(e: PageEvent) {
  const who = e.person ?? ''
  switch (e.kind) {
    case 'messenger_sent': return { title: '메신저 알림', body: `${who}에게 보냈습니다.` }
    case 'ack': return { title: '확인', body: `${who} · ${e.detail ?? ''}` }
    case 'call_started': return { title: '전화', body: e.detail ?? `${who}에게 전화를 겁니다.` }
    case 'call_ended': return { title: '통화 끝', body: `${who} · ${outcomeText(e.detail)}` }
    case 'escalated': return { title: '다음 순위', body: e.detail ?? '' }
    case 'resolved': return { title: '닫힘', body: e.detail ?? '' }
    default: return { title: e.kind, body: e.detail ?? '' }
  }
}

function Timeline({ events }: { events: PageEvent[] }) {
  const arrived = useArrivals(events.map((_, i) => i))
  return (
    <ol data-testid="timeline" className="relative p-4 before:absolute before:top-5 before:bottom-5 before:left-[23px] before:w-px before:bg-border">
      {events.map((e, i) => {
        const t = eventText(e)
        // A new event opens its height at the foot of the timeline (index.css); the gap is inside the item so it opens with it.
        return (
          <li key={i} data-kind={e.kind} data-enter={arrived(i) || undefined} className="relative"><div className="enter-clip"><div className={cn('flex gap-3', i > 0 && 'pt-4')}>
            <span className={cn('relative z-10 mt-1 size-3 transition-colors duration-200 shrink-0 rounded-full border-2 border-surface', e.kind === 'ack' ? 'bg-ok' : e.kind === 'escalated' ? 'bg-warn' : 'bg-muted-foreground/50')} />
            <div className="min-w-0">
              <div className="flex items-baseline gap-2 text-[13px]"><span className="font-semibold">{t.title}</span><span className="text-xs text-muted-foreground tabular-nums">{wallTime(e.at)}</span></div>
              <p className="text-[13px] text-muted-foreground">{t.body}</p>
            </div>
          </div></div></li>
        )
      })}
    </ol>
  )
}

function Turn({ call, turn, entering }: { call: CallSummary; turn: CallTurnView; entering: boolean }) {
  const qc = useQueryClient()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>(null)
  // Set once a retry has put the Korean in: the retry button is gone, so focus goes to the new text and the result is said aloud.
  const [retried, setRetried] = useState(false)
  const bubble = useRef<HTMLDivElement>(null)
  const ai = turn.speaker === 'ai'
  const retry = async () => {
    if (busy) return
    setBusy(true)
    setError(null)
    try {
      await retranslate(call.callId, turn.turnNo)
      await qc.invalidateQueries({ queryKey: ['oncall', 'page'] })
      setRetried(true)
    } catch (e) { setError(e) } finally { setBusy(false) }
  }
  useEffect(() => { if (retried && turn.textKo) bubble.current?.focus() }, [retried, turn.textKo])
  return (
    <li data-testid="turn" data-turn={turn.turnNo} data-speaker={turn.speaker} data-enter={entering || undefined}><div className="enter-clip"><div className={cn('flex flex-col gap-1', ai ? 'items-start' : 'items-end')}>
      <span className="px-1 text-[11px] text-muted-foreground">{ai ? 'AI' : call.person}</span>
      <div ref={bubble} tabIndex={retried ? -1 : undefined} className={cn('max-w-[78%] rounded-2xl px-3.5 py-2 text-[13px] leading-relaxed outline-none focus-visible:ring-3 focus-visible:ring-ring/30', ai ? 'rounded-tl-md bg-muted' : 'rounded-tr-md bg-primary/10')}>
        {turn.textKo ?? (turn.translating ? (
          <span data-testid="translating" className="flex items-center gap-1.5 text-muted-foreground">
            <RefreshCw className="size-3 motion-safe:animate-spin" aria-hidden />번역 중
          </span>
        ) : (
          <span data-testid="translate-failed" className="flex flex-wrap items-center gap-2 text-muted-foreground">
            번역 실패
            <button type="button" data-testid="retranslate" onClick={retry} aria-disabled={busy || undefined}
              className="inline-flex h-6 items-center gap-1 rounded-md border bg-surface px-2 text-xs text-foreground hover:bg-muted aria-disabled:opacity-50">
              <RefreshCw className={cn('size-3', busy && 'motion-safe:animate-spin')} aria-hidden />{busy ? '번역 중' : '다시 번역'}
            </button>
          </span>
        ))}
      </div>
      <span role="status" className="sr-only">{retried && turn.textKo ? '다시 번역했습니다.' : ''}</span>
      {error ? <div className="max-w-[78%]"><ErrorLine error={error} /></div> : null}
      {ai && (turn.tools.length > 0 || turn.guardReplaced) && (
        <div className="flex max-w-[78%] flex-wrap items-center gap-x-2 gap-y-1 px-1">
          {turn.tools.length > 0 && <span data-testid="turn-tools" className="text-[11px] text-muted-foreground">{turn.tools.map(toolText).join(' · ')}</span>}
          {turn.guardReplaced && <Badge data-testid="guard-badge" variant="outline" className="border-warn/40 bg-warn-soft text-[11px] text-[oklch(0.45_0.1_65)]">근거 없음 → 확인 불가로 바꿈</Badge>}
        </div>
      )}
    </div></div></li>
  )
}

/** Whether someone has read this call (the bell's notice): the time once read, a 확인 button while an ended call is still unread. */
function Reviewed({ call }: { call: CallSummary }) {
  const qc = useQueryClient()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>(null)
  if (!call.endedWall) return null
  if (call.reviewedWall) return <span data-testid="reviewed" className="text-xs text-muted-foreground tabular-nums">확인 {wallTime(call.reviewedWall)}</span>
  const done = async () => {
    if (busy) return
    setBusy(true)
    setError(null)
    try { await markReviewed(call.callId); await qc.invalidateQueries({ queryKey: ['oncall'] }) } catch (e) { setError(e) } finally { setBusy(false) }
  }
  return (
    <>
      <button type="button" data-testid="review-call" onClick={done} aria-disabled={busy || undefined} aria-label={`${call.person} 통화 확인`}
        className="inline-flex h-6 items-center rounded-md border bg-surface px-2 text-xs hover:bg-muted aria-disabled:opacity-50">확인</button>
      {error ? <div className="basis-full"><ErrorLine error={error} /></div> : null}
    </>
  )
}

function CallCard({ call }: { call: CallSummary }) {
  const arrived = useArrivals(call.turns.map(t => t.turnNo))
  return (
    <section data-testid="call-card" className="rounded-xl border bg-surface">
      <header className="flex flex-wrap items-center gap-x-3 gap-y-1 border-b px-4 py-2.5 text-[13px]">
        <span className="font-semibold">{call.person}</span>
        <span className="text-muted-foreground">{LANGUAGE[call.language] ?? call.language} 통화, 기록은 한국어</span>
        <span className="text-muted-foreground tabular-nums">{wallTime(call.startedWall)}{call.endedWall && <> – {wallTime(call.endedWall)}</>}</span>
        <span className="ml-auto text-xs font-medium"><RollText>{outcomeText(call.outcome)}</RollText></span>
        <Reviewed call={call} />
      </header>
      {call.turns.length === 0
        ? <p className="px-4 py-6 text-center text-sm text-muted-foreground">아직 받지 않은 전화입니다.</p>
        : <ol className="space-y-3 p-4">{call.turns.map(t => <Turn key={t.turnNo} call={call} turn={t} entering={arrived(t.turnNo)} />)}</ol>}
    </section>
  )
}

/** One page: the timeline of what happened and every call as a chat, in Korean only (spec 7). */
export default function PageDetailPage() {
  const { id } = useParams()
  const pageId = Number(id)
  const q = usePage(Number.isInteger(pageId) && pageId > 0 ? pageId : null)
  const people = usePeople()
  const back = <Link to="/oncall" className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted"><ArrowLeft className="size-4" />호출 목록</Link>

  if (q.isPending && q.fetchStatus !== 'idle') return <><DemoBand /><div className="space-y-4"><Skeleton className="h-10 w-80" /><Skeleton className="h-72 w-full rounded-2xl" /></div></>
  if (!q.data) {
    const missing = (q.error as { status?: number } | null)?.status === 404
    return (
      <>
        <PageHeader title={`호출 #${id}`} actions={back} />
        <DemoBand />
        {missing || !q.error ? <p className="text-sm text-muted-foreground">이 번호의 호출이 없습니다. 호출 목록에서 다시 고르세요.</p> : <ErrorLine error={q.error} />}
      </>
    )
  }
  const { page, events, calls } = q.data
  // The call demo opens on the person being called, so the ringing call is one click away.
  const callDemoFor = (name: string | null) => {
    const id = people.data?.find(p => p.name === name)?.personId
    return id ? `/oncall/call?person=${id}` : '/oncall/call'
  }
  return (
    <>
      <PageHeader
        title={`호출 #${page.pageId} · ${page.equipmentCode}`}
        description={<>{page.opCode} {opName(page.opCode)} · 시작 {wallTime(page.startedWall)}{page.currentPerson && <> · 지금 {page.currentRank}순위 {page.currentPerson}</>}</>}
        actions={
          <div className="flex items-center gap-2">
            <PageStatusPill status={page.status} />
            <Link to={`/factory-3d?eq=${encodeURIComponent(page.equipmentCode)}`} data-testid="detail-3d" className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted"><Box className="size-4" />3D에서 보기</Link>
            <Link to={`/?op=${Number(page.opCode.slice(1))}`} data-testid="detail-op" className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted"><Workflow className="size-4" />공정 현황</Link>
            {page.status === 'calling' && <Link to={callDemoFor(page.currentPerson)} data-testid="detail-call-demo" className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted"><PhoneIncoming className="size-4" />통화 시연</Link>}
            {back}
          </div>
        }
      />
      <DemoBand />
      {q.isError && <div className="mb-4"><ErrorLine error={q.error} /></div>}
      <div className="grid grid-cols-12 gap-4">
        <Panel title="진행" icon={History} className="col-span-4 self-start max-xl:col-span-12"><Timeline events={events} /></Panel>
        <Panel title="통화" icon={Phone} className="col-span-8 self-start max-xl:col-span-12" bodyClassName="space-y-3 border-0 bg-transparent shadow-none">
          {calls.length === 0
            ? <p className="rounded-xl border bg-surface p-8 text-center text-sm text-muted-foreground">아직 전화가 없습니다. 메신저 확인이 없으면 전화를 겁니다.</p>
            : calls.map(c => <CallCard key={c.callId} call={c} />)}
        </Panel>
      </div>
    </>
  )
}
