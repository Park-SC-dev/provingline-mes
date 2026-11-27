import { Link } from 'react-router'
import { OperationsBrief } from '@/components/operations-brief'
import { EquipmentCode } from '@/components/jump'
import { SqlNote } from '@/components/sql-note'
import { StatusPill } from '@/components/tone'
import { Skeleton } from '@/components/ui/skeleton'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { useCauseCompare, type CauseCompare, type CauseCount, type CauseFactor, type CausePair } from '@/lib/api'
import { factoryDay, num, opName, pct, type Tone } from '@/lib/format'
import { cn } from '@/lib/utils'

const STATUS: Record<CauseFactor['status'], { label: string; tone: Tone }> = {
  stands_out: { label: '눈에 띔', tone: 'warn' },
  explained: { label: '앞 후보와 겹침', tone: 'idle' },
  normal: { label: '차이 작음', tone: 'idle' },
  too_few: { label: '표본 부족', tone: 'idle' },
}

/** The thing itself, opening the screen that shows it: a machine in 3D, a coil or batch on its lot screen, a material lot in the warehouse. */
function Value({ f }: { f: CauseFactor }) {
  if (f.kind === 'equipment') return <EquipmentCode code={f.value} />
  if (f.lotCode) return <Link className="font-mono text-[13px] text-primary hover:underline" to={`/lots/${encodeURIComponent(f.lotCode)}`}>{f.value}</Link>
  if (f.kind === 'material') return <Link className="font-mono text-[13px] text-primary hover:underline" to="/warehouse" title="창고 화면에서 자재 lot 보기">{f.value}</Link>
  return <span className="font-mono text-[13px]">{f.value}</span>
}

const Share = ({ ng, checked }: { ng: number; checked: number }) => (
  <span className="tabular-nums">NG {num(ng)} / {num(checked)}<span className="ml-1.5 text-muted-foreground">{pct(ng, checked)}</span></span>
)

function Times({ f }: { f: CauseFactor }) {
  if (f.ratio !== null) return <>{f.ratio.toFixed(1)}배</>
  return <span className="text-muted-foreground">{f.ng > 0 ? '나머지 NG 없음' : '–'}</span>
}

/** Why an "explained" factor is not a candidate of its own: what is left of it once the better-ranked factor's cells are taken out. */
function Rider({ by, w, min }: { by: string; w: CauseCount; min: number }) {
  if (w.checked === 0) return <>이 후보의 셀은 모두 {by}을(를) 거쳤습니다</>
  if (w.checked < min) return <>{by}을(를) 거친 셀을 빼면 {num(w.checked)}개만 남아 따로 판단할 수 없습니다(NG {num(w.ng)})</>
  return <>{by}을(를) 거친 셀을 빼면 NG {num(w.ng)} / {num(w.checked)}({pct(w.ng, w.checked)})로 차이가 없습니다</>
}

function Square({ title, c }: { title: string; c: CauseCount }) {
  return (
    <div className="rounded-lg border px-3 py-2">
      <div className="text-[11px] text-muted-foreground">{title}</div>
      <div className="mt-0.5 font-mono text-[13px]"><Share ng={c.ng} checked={c.checked} /></div>
    </div>
  )
}

/** One equipment-side factor against one material-side factor: the cells split four ways, so "the machine or the material" can be told apart, or not. */
function PairView({ p }: { p: CausePair }) {
  return (
    <div data-testid="cause-pair" className="rounded-xl border p-3">
      <p className="mb-2 text-xs"><span className="font-medium">{p.equipmentLabel} <span className="font-mono">{p.equipmentValue}</span></span> × <span className="font-medium">{p.materialLabel} <span className="font-mono">{p.materialValue}</span></span></p>
      <div className="grid grid-cols-2 gap-2">
        <Square title="같은 설비 · 같은 재료" c={p.both} />
        <Square title="같은 설비 · 다른 재료" c={p.equipmentOnly} />
        <Square title="다른 설비 · 같은 재료" c={p.materialOnly} />
        <Square title="다른 설비 · 다른 재료" c={p.neither} />
      </div>
      {p.inseparable && <p className="mt-2 text-xs text-muted-foreground">이 둘은 거의 늘 함께 쓰여 기록만으로는 어느 쪽인지 가를 수 없습니다.</p>}
    </div>
  )
}

function Body({ a }: { a: CauseCompare }) {
  if (!a.opCode) return <p className="px-5 py-6 text-sm text-muted-foreground">{a.summary}</p>
  const outstanding = a.factors.some(f => f.status === 'stands_out')
  const minChecked = a.minChecked
  return (
    <>
      <div className="space-y-2 px-5 py-4">
        <p data-testid="cause-summary" className={cn('rounded-lg px-3 py-2 text-sm', outstanding ? 'bg-warn-soft' : 'bg-muted')}>{a.summary}</p>
        <p className="text-xs text-muted-foreground">
          비교 대상: {factoryDay(a.windowFrom!)} ~ {factoryDay(a.windowTo!)}(NG 판정 앞뒤 {a.windowHalfSeconds / 3600}시간)에 {a.opCode} {opName(a.opCode)}에서 판정한 셀 {num(a.checked)}개, 그중 NG {num(a.ng)}개({pct(a.ng, a.checked)}).
        </p>
        <details>
          <summary className="cursor-pointer text-xs text-muted-foreground">판단 기준</summary>
          <p className="mt-1 text-xs text-muted-foreground">한쪽이라도 셀이 {num(a.minChecked)}개보다 적으면 표본 부족, NG가 {a.minNg}개 이상이고 NG 비율이 나머지의 {a.minRatio}배 이상이면 눈에 띔, 눈에 띈 후보도 앞 순위 후보를 거친 셀을 빼고 다시 세어 기준에 못 미치면 앞 후보와 겹침, 두 후보가 {a.samePercent}% 넘게 함께 쓰였으면 구분 불가로 적습니다.</p>
        </details>
      </div>
      <Table data-testid="cause-table">
        <TableHeader><TableRow><TableHead className="w-12 text-right">순위</TableHead><TableHead>후보</TableHead><TableHead>이것을 거친 셀</TableHead><TableHead>나머지 셀</TableHead><TableHead className="text-right">몇 배</TableHead><TableHead>판단</TableHead></TableRow></TableHeader>
        <TableBody>
          {a.factors.map(f => (
            <TableRow key={`${f.kind}-${f.scope}-${f.value}`} data-status={f.status} className={cn(f.status === 'stands_out' && 'bg-warn-soft/40', f.status === 'too_few' && 'text-muted-foreground')}>
              <TableCell className="text-right font-mono tabular-nums">{f.rank}</TableCell>
              <TableCell><div className="text-xs text-muted-foreground">{f.label}</div><Value f={f} /></TableCell>
              <TableCell className="font-mono text-[13px]"><Share ng={f.ng} checked={f.checked} /></TableCell>
              <TableCell className="font-mono text-[13px]"><Share ng={f.restNg} checked={f.restChecked} /></TableCell>
              <TableCell className="text-right font-mono text-[13px] tabular-nums"><Times f={f} /></TableCell>
              <TableCell>
                <StatusPill tone={STATUS[f.status].tone}>{STATUS[f.status].label}</StatusPill>
                {f.explainedBy && f.without && <div className="mt-1 max-w-56 text-[11px] whitespace-normal text-muted-foreground"><Rider by={f.explainedBy.join(', ')} w={f.without} min={minChecked} /></div>}
                {f.sameAs.length > 0 && <div className="mt-1 max-w-56 text-[11px] whitespace-normal text-muted-foreground">구분 불가 · 늘 함께 쓰인 후보: {f.sameAs.join(', ')}</div>}
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
      {a.pairs.length > 0 && (
        <div className="border-t px-5 py-4">
          <p className="mb-3 text-sm font-semibold">설비와 재료를 나눠 보기</p>
          <div className="grid grid-cols-2 gap-3 max-lg:grid-cols-1">{a.pairs.map((p, i) => <PairView key={i} p={p} />)}</div>
        </div>
      )}
      <div className="border-t"><OperationsBrief cell={a.cell} topic="cause" bare /></div>
    </>
  )
}

/** "어디부터 확인할까요?": the MES comparison of the cells judged with this one (always, no AI), then the optional Gemini explanation of it. */
export function CauseSection({ cell }: { cell: string }) {
  const q = useCauseCompare(cell)
  return (
    <section data-testid="cause-section" className="mb-5 overflow-hidden rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]">
      <header className="flex flex-wrap items-baseline gap-x-3 gap-y-1 border-b px-5 py-3.5">
        <h2 className="text-sm font-semibold">어디부터 확인할까요?</h2>
        <p className="text-xs text-muted-foreground">MES 집계 · 원인 확정이 아니라 확인 순서</p>
      </header>
      {q.isPending && <div className="space-y-2 p-5">{Array.from({ length: 5 }, (_, i) => <Skeleton key={i} className="h-8 w-full" />)}</div>}
      {q.isError && <p role="alert" className="px-5 py-6 text-sm text-muted-foreground">비교표를 불러오지 못했습니다. 서버 연결을 확인하세요.</p>}
      {q.data && <Body a={q.data} />}
      {q.data && <SqlNote sql={q.data.sql} testId="sql-compare" />}
    </section>
  )
}
