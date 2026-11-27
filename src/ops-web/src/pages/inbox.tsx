import { useRef, useState } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useQueryClient } from '@tanstack/react-query'
import { ArrowLeft, Check, Inbox } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import { Panel } from '@/components/dash'
import { useArrivals } from '@/components/motion'
import { DemoBand, ErrorLine, PageStatusPill, PersonSelect, wallTime } from '@/components/oncall'
import { Skeleton } from '@/components/ui/skeleton'
import { ack, useInbox, usePeople, type InboxItem } from '@/lib/api'

/** Already taken or closed: nothing left to acknowledge. */
const DONE = new Set(['acknowledged', 'en_route', 'resolved'])

/** lang: the person's language, which the message is written in (screen readers switch voice). */
function Item({ item, personId, lang, entering }: { item: InboxItem; personId: number; lang: string | undefined; entering: boolean }) {
  const qc = useQueryClient()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>(null)
  const [confirmed, setConfirmed] = useState(false)
  const view = useRef<HTMLAnchorElement>(null)
  const done = DONE.has(item.pageStatus)
  const confirm = async () => {
    if (busy || done) return
    setBusy(true)
    setError(null)
    try {
      await ack(item.pageId, personId)
      await qc.invalidateQueries({ queryKey: ['oncall'] })
      setConfirmed(true)
      // The button is now done; focus moves on to the next thing a person does with this page, its record.
      view.current?.focus()
    } catch (e) { setError(e) } finally { setBusy(false) }
  }
  return (
    <li data-testid="inbox-item" data-page={item.pageId} data-enter={entering || undefined}><div className="enter-clip"><div className="space-y-2 px-4 py-3.5">
      <div className="flex flex-wrap items-center gap-3">
        <p lang={lang} className="min-w-0 flex-1 text-[13px] leading-relaxed">{item.text}</p>
        <PageStatusPill status={item.pageStatus} />
        <button type="button" data-testid="inbox-ack" onClick={confirm} disabled={done} aria-disabled={busy || undefined}
          className="inline-flex h-8 items-center gap-1.5 rounded-lg bg-primary px-3 text-sm font-medium text-primary-foreground transition-colors hover:bg-primary/85 aria-disabled:opacity-60 disabled:bg-muted disabled:text-muted-foreground">
          <Check className="size-4" aria-hidden />확인
        </button>
      </div>
      <div className="flex gap-3 text-xs text-muted-foreground">
        <span className="tabular-nums">{wallTime(item.at)}</span>
        <Link ref={view} to={`/oncall/${item.pageId}`} className="rounded-sm hover:text-foreground hover:underline focus-visible:ring-3 focus-visible:ring-ring/30 focus-visible:outline-none">호출 #{item.pageId} 보기</Link>
      </div>
      <span role="status" className="sr-only">{confirmed ? `확인했습니다. 호출 #${item.pageId}은 다음 순위로 넘어가지 않습니다.` : ''}</span>
      <ErrorLine error={error} />
    </div></div></li>
  )
}

/** One person's messenger messages, as their phone would show them, with the 확인 button that stops the escalation. */
export default function InboxPage() {
  const [params, setParams] = useSearchParams()
  const personId = params.get('person') ? Number(params.get('person')) : null
  const people = usePeople()
  const q = useInbox(personId)
  const person = people.data?.find(p => p.personId === personId)
  const arrived = useArrivals(q.data?.map(item => `${item.pageId}-${item.at}`))
  const choose = (id: number | null) => setParams(p => { if (id === null) p.delete('person'); else p.set('person', String(id)); return p })
  return (
    <>
      <PageHeader title="알림함" description="확인을 누르면 다음 순위로 넘어가지 않습니다."
        actions={<Link to="/oncall" className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted"><ArrowLeft className="size-4" />호출 목록</Link>} />
      <DemoBand />
      <div className="mb-4 flex flex-wrap items-center gap-3">
        <PersonSelect people={people.data} value={personId} onChange={choose} label="누구의 알림함" />
        {people.isError && <ErrorLine error={people.error} />}
      </div>
      {personId === null ? (
        <p className="rounded-xl border bg-surface p-8 text-center text-sm text-muted-foreground">담당자를 고르면 그 사람이 받은 알림이 나옵니다.</p>
      ) : q.isPending ? <Skeleton className="h-48 w-full rounded-2xl" /> : (
        <Panel title={person ? `${person.name} · ${person.messengerHandle}` : '알림'} icon={Inbox} bodyClassName="overflow-hidden">
          {q.isError && <div className="p-3"><ErrorLine error={q.error} /></div>}
          {q.data && (q.data.length === 0
            ? <p className="p-8 text-center text-sm text-muted-foreground">받은 알림이 없습니다.</p>
            : <ol className="divide-y">{q.data.map((item, i) => <Item key={`${item.pageId}-${i}`} item={item} personId={personId} lang={person?.language} entering={arrived(`${item.pageId}-${item.at}`)} />)}</ol>)}
        </Panel>
      )}
    </>
  )
}
