import { lazy, Suspense } from 'react'
import { Link, useNavigate } from 'react-router'
import { Inbox, PhoneCall, PhoneIncoming, CirclePlay } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import { Panel } from '@/components/dash'
import { RollText, useArrivals } from '@/components/motion'
import { LlmUsageCard } from '@/components/oncall/llm-usage'
import { DemoBand, ErrorLine, PageStatusPill, wallTime } from '@/components/oncall'
import { Skeleton } from '@/components/ui/skeleton'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { usePages } from '@/lib/api'
import { EquipmentCode, OpLabel } from '@/components/jump'

// The animated tour is its own chunk, loaded only when the empty list shows it.
const OnCallTour = lazy(() => import('@/stageshow/oncall-tour'))

/** Every page, newest first: which machine, how far it has gone and who has it now. */
export default function PagesListPage() {
  const q = usePages()
  const navigate = useNavigate()
  const arrived = useArrivals(q.data?.map(p => p.pageId))
  return (
    <>
      <PageHeader
        title="호출"
        actions={
          <div className="flex gap-2">
            <Link to="/oncall/tour" data-testid="tour-link" className="inline-flex h-9 items-center gap-1.5 rounded-lg px-3 text-sm text-muted-foreground hover:bg-muted hover:text-foreground"><CirclePlay className="size-4" />둘러보기</Link>
            <Link to="/oncall/inbox" className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted"><Inbox className="size-4" />알림함</Link>
            <Link to="/oncall/call" className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted"><PhoneIncoming className="size-4" />통화 시연</Link>
          </div>
        }
      />
      <DemoBand />
      <LlmUsageCard />
      {q.isError && !q.data && <ErrorLine error={q.error} />}
      {q.isPending ? <Skeleton className="h-64 w-full rounded-2xl" /> : q.data && (
        <Panel title="호출 목록" icon={PhoneCall} actions={<span className="text-xs text-muted-foreground tabular-nums"><RollText>{String(q.data.length)}</RollText>건</span>} bodyClassName="overflow-hidden">
          {q.data.length === 0 ? (
            <div className="grid items-center gap-6 p-6 md:grid-cols-[minmax(0,1fr)_358px]">
              <div className="space-y-2 text-sm">
                <p className="font-medium">호출이 없습니다.</p>
                <p className="text-muted-foreground">라인 현황의 확인 필요에서 고장 정지 설비의 시연 호출을 누르면 여기에 쌓입니다. 예시 화면은 한 건이 알림, 전화, 한국어 기록으로 이어지는 흐름입니다.</p>
                <Link to="/oncall/tour" className="inline-block text-primary hover:underline">자세히 둘러보기</Link>
              </div>
              <div data-testid="tour-intro" role="img" aria-label="AI 당번 호출 예시 화면" className="w-full max-w-[358px] justify-self-center">
                <Suspense fallback={<div className="aspect-[358/344] rounded-2xl bg-muted" />}><OnCallTour /></Suspense>
              </div>
            </div>
          ) : (
            <Table data-testid="pages-table">
              <TableHeader>
                <TableRow className="bg-muted/40 hover:bg-muted/40">
                  <TableHead>번호</TableHead><TableHead>설비</TableHead><TableHead>공정</TableHead><TableHead>상태</TableHead><TableHead>지금 담당</TableHead><TableHead>시작</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {q.data.map(p => (
                  // A page that arrives while the list is open opens its own row height, carrying the rows below (index.css).
                  <TableRow key={p.pageId} data-testid="page-row" data-enter={arrived(p.pageId) || undefined} className="cursor-pointer" onClick={() => navigate(`/oncall/${p.pageId}`)}>
                    <Cell><Link to={`/oncall/${p.pageId}`} className="font-mono text-[13px] text-primary hover:underline">#{p.pageId}</Link></Cell>
                    <Cell><EquipmentCode code={p.equipmentCode} /></Cell>
                    <Cell><OpLabel opCode={p.opCode} /></Cell>
                    <Cell><PageStatusPill status={p.status} /></Cell>
                    <Cell className="text-[13px]">{p.currentPerson ? <>{p.currentPerson} <span className="text-xs text-muted-foreground">{p.currentRank}순위</span></> : '–'}</Cell>
                    <Cell className="text-[13px] text-muted-foreground tabular-nums">{wallTime(p.startedWall)}</Cell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          )}
        </Panel>
      )}
    </>
  )
}

/** A table cell whose content can open its height when its row arrives. */
function Cell({ className, children }: { className?: string; children: React.ReactNode }) {
  return <TableCell className={className}><div className="enter-clip"><div>{children}</div></div></TableCell>
}
