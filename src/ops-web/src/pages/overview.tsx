import { OperationsBrief } from '@/components/operations-brief'
import { RejectSummaryPanel } from '@/components/reject-summary'
import { useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { Bar, BarChart, CartesianGrid, Cell, Pie, PieChart, Tooltip as RTooltip, XAxis, YAxis } from 'recharts'
import { Activity, AlertTriangle, Box, ChartColumn, CircleCheck, Clock3, Cog, Factory, Layers, OctagonAlert, PackageMinus, PauseCircle, PercentCircle, PhoneCall, RefreshCw, Waypoints } from 'lucide-react'
import { ChartContainer, type ChartConfig } from '@/components/ui/chart'
import { Skeleton } from '@/components/ui/skeleton'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Delta, Kpi, MiniBars, MiniDonut, Panel, Spark } from '@/components/dash'
import { LineMap } from '@/components/floor/line-map'
import { OpSheet } from '@/components/floor/op-sheet'
import { isOpen, pageStatus } from '@/components/oncall'
import { DutyTag } from '@/components/oncall/duty-tag'
import { RollText } from '@/components/motion'
import { StatusDot, StatusPill } from '@/components/tone'
import { startPage, useOverview, usePages, type FloorAlert, type FloorOverview, type PageSummary } from '@/lib/api'
import { duration, factoryTime, locationText, materialName, num, opName, pct, ZONES, ZONE_TONE } from '@/lib/format'
import { cn } from '@/lib/utils'

const STATE_COLOR: Record<string, string> = {
  productive: 'var(--ok)', standby: 'oklch(0.86 0.01 250)', engineering: 'var(--info)', scheduled_down: 'var(--warn)', unscheduled_down: 'var(--crit)', nonscheduled: 'oklch(0.75 0.01 250)',
}
const STATE_LABEL: Record<string, string> = { productive: '가동', standby: '대기', engineering: '엔지니어링', scheduled_down: '계획 정지', unscheduled_down: '고장 정지', nonscheduled: '비가동' }

function Kpis({ d }: { d: FloorOverview }) {
  const k = d.kpis, p = d.previous
  const zoneLots = ZONES.map(z => d.ops.filter(o => o.zone === z.id).reduce((s, o) => s + o.lots, 0))
  const eqTotal = Object.values(d.equipmentByStatus).reduce((s, n) => s + n, 0)
  const running = d.equipmentByStatus.productive ?? 0
  const stopped = (d.equipmentByStatus.unscheduled_down ?? 0) + (d.equipmentByStatus.scheduled_down ?? 0)
  const ngNow = k.cellsJudged24h ? (k.cellsNg24h / k.cellsJudged24h) * 100 : 0
  const ngBefore = p.cellsJudged24h ? (p.cellsNg24h / p.cellsJudged24h) * 100 : 0
  return (
    <div className="grid grid-cols-4 gap-4 max-xl:grid-cols-2 max-sm:grid-cols-1">
      <Kpi label="공장 안 재공" icon={Layers} value={num(k.wipCells)} unit="셀" foot={<>lot {num(d.ops.reduce((s, o) => s + o.lots, 0))}개</>}
        chart={<MiniBars data={zoneLots} colors={ZONES.map(z => ZONE_TONE[z.id])} />} />
      <Kpi label="공정 완료 (24시간)" icon={ChartColumn} value={num(k.trackOuts24h)} unit="회" foot={<><Delta now={k.trackOuts24h} before={p.trackOuts24h} /> 전날</>}
        chart={<Spark data={d.hours.map(h => h.trackOuts)} color="var(--primary)" />} />
      <Kpi label="셀 NG율 (24시간)" icon={PercentCircle} value={pct(k.cellsNg24h, k.cellsJudged24h).replace('%', '')} unit="%" foot={<><Delta now={ngNow} before={ngBefore} upIsBad unit="pt" /> 전날</>}
        chart={<Spark data={d.hours.map(h => (h.judged ? h.ng / h.judged : 0))} color="var(--crit)" />} />
      <Kpi label="설비 가동" icon={Cog} value={`${running}`} unit={`/ ${eqTotal}대`} foot={stopped ? <span className="font-medium text-crit">멈춤 {stopped}대</span> : '멈춘 설비 없음'}
        chart={<div className="ml-auto size-12"><MiniDonut parts={Object.entries(d.equipmentByStatus).map(([s, n]) => ({ value: n, color: STATE_COLOR[s] ?? 'gray' }))} /></div>} />
    </div>
  )
}

const ICON = { equipment_down: OctagonAlert, material_low: PackageMinus, queue: AlertTriangle, held: PauseCircle }

/** The demo button of a breakdown row (spec 5): pages the machine and opens the page; OnCall's refusal (409 when the machine is not in breakdown stop) is shown under it. */
function DemoPage({ code, open }: { code: string; open: PageSummary | undefined }) {
  const navigate = useNavigate()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const go = async () => {
    setBusy(true)
    setError(null)
    try { navigate(`/oncall/${(await startPage(code)).pageId}`) } catch (e) { setError((e as Error).message || '호출을 시작하지 못했습니다.') } finally { setBusy(false) }
  }
  return (
    <span className="flex shrink-0 flex-col items-end gap-1">
      <span className="flex items-center gap-1.5">
        {open && (
          <span data-testid="page-dot" data-equipment={code} title={`호출 #${open.pageId} · ${pageStatus(open.status).label}`}
            className="inline-flex items-center gap-1 text-[11px] font-medium whitespace-nowrap text-muted-foreground">
            <StatusDot tone={pageStatus(open.status).tone} className={open.status === 'notifying' || open.status === 'calling' ? 'motion-safe:animate-pulse' : undefined} />
            <RollText>{pageStatus(open.status).short}</RollText>
          </span>
        )}
        <button type="button" data-testid="demo-page" data-equipment={code} onClick={go} disabled={busy} title="담당자에게 메신저와 전화로 알립니다"
          className="inline-flex h-7 items-center gap-1 rounded-md border px-2 text-xs font-medium hover:bg-muted disabled:opacity-50">
          <PhoneCall className="size-3.5" />시연 호출
        </button>
      </span>
      {error && <span role="alert" className="max-w-52 text-right text-[11px] leading-snug text-crit">{error}</span>}
    </span>
  )
}

function Alerts({ d, onOpen }: { d: FloorOverview; onOpen: (op: number) => void }) {
  const navigate = useNavigate()
  const pages = usePages()
  const openPage = (code: string) => pages.data?.find(p => p.equipmentCode === code && isOpen(p.status))
  return (
    <Panel title="확인 필요" icon={AlertTriangle} className="h-full" actions={<span className="rounded-md bg-crit-soft px-2 py-0.5 text-xs font-semibold text-crit tabular-nums">{d.alerts.length}</span>} bodyClassName="overflow-hidden">
      {d.alerts.length === 0 ? (
        <div className="flex h-full flex-col items-center justify-center gap-2 p-8 text-center"><CircleCheck className="size-7 text-ok" /><p className="text-sm font-medium">모두 정상</p></div>
      ) : (
        <ol className="divide-y">
          {d.alerts.map((a: FloorAlert, i) => {
            const Icon = ICON[a.kind]
            const crit = a.severity === 'critical'
            return (
              <li key={i} data-testid="alert-row" data-kind={a.kind} className="group px-3.5 py-3 hover:bg-muted/40">
                <div className="flex items-center gap-3">
                  <button type="button" onClick={() => (a.kind === 'material_low' ? navigate('/warehouse') : onOpen(a.opId))} className="flex min-w-0 flex-1 items-center gap-3 text-left focus-visible:outline-none">
                    <span className={cn('grid size-8 shrink-0 place-items-center rounded-lg border', crit ? 'border-crit/20 bg-crit-soft text-crit' : 'border-warn/25 bg-warn-soft text-warn')}><Icon className="size-4" /></span>
                    <span className="min-w-0 flex-1">
                      <span className="block truncate text-[13px] font-semibold">{a.kind === 'equipment_down' ? a.subject : a.kind === 'material_low' ? `${materialName(a.subject)} 재고 부족` : `${opName(a.opCode)} 대기 줄`}</span>
                      <span className="block truncate text-xs text-muted-foreground">{a.kind === 'equipment_down' ? `${a.opCode} ${opName(a.opCode)} · ${a.detail}` : a.detail}</span>
                    </span>
                    {a.since !== null && <span className="shrink-0 text-xs text-muted-foreground tabular-nums">{duration(d.asOf - a.since)}</span>}
                  </button>
                  {a.kind === 'equipment_down' && a.severity === 'critical' && <DemoPage code={a.subject} open={openPage(a.subject)} />}
                  {a.kind === 'equipment_down' && (
                    <button type="button" aria-label={`${a.subject} 3D로 보기`} title="3D로 보기" onClick={() => navigate(`/factory-3d?eq=${a.subject}`)}
                      className="grid size-7 shrink-0 place-items-center rounded-md border text-muted-foreground opacity-0 transition-opacity group-hover:opacity-100 hover:text-foreground focus-visible:opacity-100"><Box className="size-3.5" /></button>
                  )}
                </div>
                {a.kind === 'equipment_down' && (
                  <div className="mt-1.5 flex items-center gap-2 pl-11 text-xs text-muted-foreground">근무자 <DutyTag equipmentCode={a.subject} opCode={a.opCode} breakdown={crit} /></div>
                )}
              </li>
            )
          })}
        </ol>
      )}
    </Panel>
  )
}

const throughputConfig = { trackOuts: { label: '공정 완료', color: 'var(--ink-bar)' } } satisfies ChartConfig

function Throughput({ d }: { d: FloorOverview }) {
  const [active, setActive] = useState<number | null>(null)
  const data = d.hours.map(h => ({ hour: factoryTime(h.hourStart).split(':')[0] + '시', label: factoryTime(h.hourStart), trackOuts: h.trackOuts, ng: h.ng, judged: h.judged }))
  const peak = data.reduce((m, x, i) => (x.trackOuts > data[m].trackOuts ? i : m), 0)
  const focus = active ?? peak
  const total = data.reduce((s, x) => s + x.trackOuts, 0)
  return (
    <Panel title="시간대별 공정 완료" icon={Activity} className="h-full" actions={<span className="text-xs text-muted-foreground">최근 24시간</span>}>
      <div className="px-4 pt-4">
        <div className="flex items-baseline gap-2">
          <span className="text-[26px] leading-none font-semibold tabular-nums">{num(total)}</span>
          <Delta now={d.kpis.trackOuts24h} before={d.previous.trackOuts24h} />
          <span className="ml-auto text-xs text-muted-foreground tabular-nums">공장 {data[focus]?.label} · <b className="text-foreground">{data[focus]?.trackOuts}</b>회 · NG {data[focus]?.ng}셀</span>
        </div>
      </div>
      <ChartContainer config={throughputConfig} className="aspect-auto h-56 w-full px-2 pb-2">
        <BarChart data={data} margin={{ top: 16, right: 8, left: -12, bottom: 0 }} onMouseMove={s => { if (typeof s?.activeTooltipIndex === 'number') setActive(s.activeTooltipIndex) }} onMouseLeave={() => setActive(null)}>
          <CartesianGrid vertical={false} strokeDasharray="3 3" />
          <XAxis dataKey="hour" tickLine={false} axisLine={false} fontSize={10.5} interval={2} />
          <YAxis tickLine={false} axisLine={false} fontSize={10.5} width={40} />
          <RTooltip cursor={false} content={() => null} />
          <Bar dataKey="trackOuts" radius={[6, 6, 2, 2]} isAnimationActive={false}>
            {data.map((_, i) => <Cell key={i} fill={i === focus ? 'var(--ink-bar)' : 'oklch(0.9 0.006 250)'} />)}
          </Bar>
        </BarChart>
      </ChartContainer>
    </Panel>
  )
}

function EquipmentMix({ d }: { d: FloorOverview }) {
  const entries = Object.entries(d.equipmentByStatus).sort((a, b) => b[1] - a[1])
  const total = entries.reduce((s, [, n]) => s + n, 0)
  return (
    <Panel title="설비 상태" icon={Factory} className="h-full" bodyClassName="flex flex-col">
      <div className="relative mx-auto mt-4 size-44">
        <PieChart width={176} height={176}>
          <Pie data={entries.map(([s, n]) => ({ s, n }))} dataKey="n" innerRadius={58} outerRadius={84} paddingAngle={2} cornerRadius={6} stroke="none" startAngle={90} endAngle={-270} isAnimationActive={false}>
            {entries.map(([s]) => <Cell key={s} fill={STATE_COLOR[s] ?? 'gray'} />)}
          </Pie>
        </PieChart>
        <div className="pointer-events-none absolute inset-0 grid place-items-center text-center">
          <div><div className="text-xs text-muted-foreground">전체</div><div className="text-[26px] leading-none font-semibold tabular-nums">{total}</div></div>
        </div>
      </div>
      <div className="mt-auto flex flex-wrap justify-center gap-1.5 p-4">
        {entries.map(([s, n]) => (
          <span key={s} className="inline-flex items-center gap-1.5 rounded-lg border px-2 py-1 text-xs">
            <span className="size-2 rounded-full" style={{ background: STATE_COLOR[s] }} />{STATE_LABEL[s] ?? s} <b className="tabular-nums">{n}</b>
          </span>
        ))}
      </div>
    </Panel>
  )
}

function LongestWaiting({ d, onOpen }: { d: FloorOverview; onOpen: (op: number) => void }) {
  return (
    <Panel title="오래 기다린 lot" icon={Clock3} actions={<Link to="/lots" className="text-xs text-muted-foreground hover:text-foreground">Lot 조회</Link>} bodyClassName="overflow-hidden">
      <Table>
        <TableHeader><TableRow className="bg-muted/40 hover:bg-muted/40"><TableHead>Lot</TableHead><TableHead>공정</TableHead><TableHead>상태</TableHead><TableHead>위치</TableHead><TableHead className="text-right">셀</TableHead><TableHead className="text-right">기다린 시간</TableHead></TableRow></TableHeader>
        <TableBody>
          {d.longestWaiting.map(l => {
            const op = Number(l.opCode.slice(1))
            const hours = (d.asOf - l.since) / 3600
            return (
              <TableRow key={l.lotCode}>
                <TableCell><Link to={`/lots/${l.lotCode}`} className="font-mono text-[13px] text-primary hover:underline">{l.lotCode}</Link></TableCell>
                <TableCell><button type="button" onClick={() => onOpen(op)} className="hover:underline"><span className="font-mono text-xs text-muted-foreground">{l.opCode}</span> {opName(l.opCode)}</button></TableCell>
                <TableCell>{l.lastReject ? <StatusPill tone="warn">거부 {l.lastReject}</StatusPill> : <StatusPill tone="idle">대기</StatusPill>}</TableCell>
                <TableCell className="text-[13px] text-muted-foreground">{locationText(l.location, l.locationKind)}</TableCell>
                <TableCell className="text-right tabular-nums">{l.qty}</TableCell>
                <TableCell className={cn('text-right font-medium tabular-nums', hours >= 6 ? 'text-crit' : hours >= 2 ? 'text-warn' : '')}>{duration(d.asOf - l.since)}</TableCell>
              </TableRow>
            )
          })}
        </TableBody>
      </Table>
    </Panel>
  )
}

export default function OverviewPage() {
  const q = useOverview()
  const [params, setParams] = useSearchParams()
  const op = params.get('op') ? Number(params.get('op')) : null
  const open = (id: number) => setParams(p => { p.set('op', String(id)); return p })
  const close = () => setParams(p => { p.delete('op'); return p })

  return (
    <>
      <div className="mb-5 flex flex-wrap items-end justify-between gap-3">
        <div>
          <h1 className="text-[22px] font-semibold tracking-tight">라인 현황</h1>
          <p className="mt-1 text-sm text-muted-foreground">{q.data ? <>공장 {factoryTime(q.data.asOf)} 기준{q.data.alerts.length > 0 && <> · 확인 필요 <b className="text-crit">{q.data.alerts.length}</b>건</>}</> : '불러오는 중'}</p>
        </div>
        <button type="button" onClick={() => q.refetch()} className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted">
          <RefreshCw className={cn('size-3.5', q.isFetching && 'animate-spin')} />새로고침
        </button>
      </div>

      {q.isError && !q.data && (
        <div role="alert" data-testid="api-down" className="mb-5 rounded-xl border border-crit/40 bg-crit-soft px-5 py-4 text-sm text-crit">
          MES 서버가 응답하지 않습니다. 서버가 켜지면 화면이 저절로 이어집니다.
        </div>
      )}
      {!q.data ? (
        <div className="space-y-4"><div className="grid grid-cols-4 gap-4">{Array.from({ length: 4 }, (_, i) => <Skeleton key={i} className="h-32 rounded-2xl" />)}</div><Skeleton className="h-[480px] w-full rounded-2xl" /></div>
      ) : (
        <div className="space-y-4">
          {q.isError && <div role="status" data-testid="api-stale" className="rounded-xl border border-warn/40 bg-warn-soft px-4 py-2.5 text-sm">서버 연결이 끊겼습니다. 아래 값은 공장 {factoryTime(q.data.asOf)}에 받은 마지막 값입니다.</div>}
          <Kpis d={q.data} />
          <OperationsBrief />
          <div className="grid grid-cols-12 gap-4">
            <Panel title="라인 흐름" icon={Waypoints} className="col-span-8 max-xl:col-span-12"
              actions={<span className="hidden items-center gap-3 text-[11px] text-muted-foreground md:flex">
                <span className="inline-flex items-center gap-1"><span className="h-1 w-3 rounded-full bg-primary/80" />작업 중</span>
                <span className="inline-flex items-center gap-1"><span className="h-1 w-3 rounded-full bg-muted-foreground/30" />대기</span>
                <span className="inline-flex items-center gap-1"><span className="size-[5px] rounded-full bg-ok" />설비</span>
              </span>}>
              <LineMap ops={q.data.ops} alerts={q.data.alerts} asOf={q.data.asOf} selected={op} onSelect={open} />
            </Panel>
            <div className="col-span-4 max-xl:col-span-12"><Alerts d={q.data} onOpen={open} /></div>
            <div className="col-span-8 max-xl:col-span-12"><Throughput d={q.data} /></div>
            <div className="col-span-4 max-xl:col-span-12"><EquipmentMix d={q.data} /></div>
            <div className="col-span-12"><LongestWaiting d={q.data} onOpen={open} /></div>
            <div className="col-span-12"><RejectSummaryPanel /></div>
          </div>
        </div>
      )}
      <OpSheet op={op} onClose={close} />
    </>
  )
}
