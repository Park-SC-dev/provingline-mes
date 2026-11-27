import { useState } from 'react'
import { Ban } from 'lucide-react'
import { Panel } from '@/components/dash'
import { OperationsBrief } from '@/components/operations-brief'
import { EquipmentCode } from '@/components/jump'
import { SqlNote } from '@/components/sql-note'
import { StatusPill } from '@/components/tone'
import { Skeleton } from '@/components/ui/skeleton'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { useRejects, type RejectRow } from '@/lib/api'
import { equipmentStatus, factoryDay, num, opName, type Tone } from '@/lib/format'
import { cn } from '@/lib/utils'

const ATTENTION: Record<RejectRow['attention'], { label: string; tone: Tone }> = {
  blocked: { label: '지금 막힘', tone: 'crit' },
  soon: { label: '곧 다시', tone: 'warn' },
  cleared: { label: '해소됨', tone: 'idle' },
}

const SHOWN = 10

function Pm({ r }: { r: RejectRow }) {
  if (r.hoursToPm === null) return <span className="text-muted-foreground">예정 없음</span>
  return (
    <div className="leading-tight">
      <div className={cn('font-medium tabular-nums', r.hoursToPm <= 0 ? 'text-crit' : r.attention === 'soon' && r.hoursToPm <= 24 ? 'text-warn' : '')}>
        {r.hoursToPm <= 0 ? `${num(-r.hoursToPm)}시간 지남` : `${num(r.hoursToPm)}시간 뒤`}
      </div>
      <div className="text-xs text-muted-foreground">{factoryDay(r.nextPmDueAt!)}</div>
    </div>
  )
}

function Tool({ r }: { r: RejectRow }) {
  if (!r.tool) return <span className="text-muted-foreground/60">–</span>
  return (
    <div className="leading-tight">
      <div className="font-mono text-[13px]">{r.tool}</div>
      <div className="text-xs text-muted-foreground tabular-nums">{r.toolRemaining !== null ? `남은 타수 ${num(r.toolRemaining)} · 한도의 ${r.toolUsedPercent}%` : '한도 연결 없음'}</div>
    </div>
  )
}

/** "작업 거부": MES's count of Track-in refusals per machine and reason with each machine's PM and die now (always shown, no AI), then the optional Gemini explanation. */
export function RejectSummaryPanel() {
  const q = useRejects()
  const [all, setAll] = useState(false)
  const d = q.data
  const rows = d ? (all ? d.rows : d.rows.slice(0, SHOWN)) : []
  return (
    <Panel title="작업 거부" icon={Ban} bodyClassName="overflow-hidden"
      actions={d && <span className="text-xs text-muted-foreground tabular-nums">전체 {num(d.total)}건 · 최근 24시간 {num(d.recent)}건</span>}>
      <section data-testid="reject-section">
        {q.isPending && <div className="space-y-2 p-5">{Array.from({ length: 4 }, (_, i) => <Skeleton key={i} className="h-8 w-full" />)}</div>}
        {q.isError && !d && <p role="alert" className="px-5 py-6 text-sm text-muted-foreground">거부 기록을 불러오지 못했습니다. 서버 연결을 확인하세요.</p>}
        {d && <>
          <div className="space-y-2 px-5 py-4">
            <p data-testid="reject-summary" className={cn('rounded-lg px-3 py-2 text-sm', d.rows.some(r => r.attention === 'blocked') ? 'bg-crit-soft' : 'bg-muted')}>{d.summary}</p>
            <details>
              <summary className="cursor-pointer text-xs text-muted-foreground">판단 기준</summary>
              <p className="mt-1 text-xs text-muted-foreground">
              MES가 Track-in 거부 기록을 설비·사유별로 센 표입니다. 마지막 거부 뒤 그 사유를 없애는 기록(정비 완료, 금형 교체, 같은 설비의 허가)이 없으면 지금 막힘,
              {' '}기록은 있지만 다음 정비가 {d.soonHours}시간 안이거나 금형이 한도의 {d.toolPercent}% 이상이면 곧 다시로 적습니다.
              </p>
            </details>
            <p className="text-xs text-muted-foreground">{factoryDay(d.asOf)} 기준입니다.</p>
          </div>
          {d.rows.length > 0 && <Table data-testid="reject-table">
            <TableHeader><TableRow className="bg-muted/40 hover:bg-muted/40"><TableHead className="w-12 text-right">순위</TableHead><TableHead>설비</TableHead><TableHead>사유</TableHead>
              <TableHead className="text-right">거부</TableHead><TableHead>마지막 거부</TableHead><TableHead>판단</TableHead><TableHead>다음 정비</TableHead><TableHead>지금 달린 금형</TableHead></TableRow></TableHeader>
            <TableBody>
              {rows.map(r => {
                const a = ATTENTION[r.attention]
                const st = equipmentStatus(r.status)
                return (
                  <TableRow key={`${r.equipment}-${r.reason}`} data-testid="reject-row" data-attention={r.attention} className={cn(r.attention === 'blocked' && 'bg-crit-soft/40')}>
                    <TableCell className="text-right font-mono tabular-nums">{r.rank}</TableCell>
                    <TableCell><EquipmentCode code={r.equipment} /><div className="text-xs text-muted-foreground">{r.opCode} {opName(r.opCode)} · {st.label}</div></TableCell>
                    <TableCell>{r.reasonKo}<div className="font-mono text-[11px] text-muted-foreground">{r.reason}</div></TableCell>
                    <TableCell className="text-right tabular-nums"><div className="font-medium">{num(r.count)}건</div><div className="text-xs text-muted-foreground">24시간 {num(r.recent)}</div></TableCell>
                    <TableCell className="text-[13px] tabular-nums">{factoryDay(r.lastAt)}</TableCell>
                    <TableCell><StatusPill tone={a.tone}>{a.label}</StatusPill></TableCell>
                    <TableCell><Pm r={r} /></TableCell>
                    <TableCell><Tool r={r} /></TableCell>
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>}
          {d.rows.length > SHOWN && <button type="button" onClick={() => setAll(v => !v)} className="w-full border-t px-4 py-2 text-xs text-muted-foreground hover:text-foreground">{all ? '앞의 10줄만 보기' : `전체 ${d.rows.length}줄 보기`}</button>}
          <div className="border-t"><OperationsBrief topic="rejects" bare /></div>
          <SqlNote sql={d.sql} testId="sql-rejects" />
        </>}
      </section>
    </Panel>
  )
}
