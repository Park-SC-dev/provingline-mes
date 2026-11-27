import { OperationsBrief } from '@/components/operations-brief'
import { CauseSection } from '@/components/cause-compare'
import { useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { Bar, BarChart, CartesianGrid, Cell, Line, LineChart, ReferenceLine, XAxis, YAxis } from 'recharts'
import { Search } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import { Button } from '@/components/ui/button'
import { ChartContainer, ChartTooltip, ChartTooltipContent, type ChartConfig } from '@/components/ui/chart'
import { Progress } from '@/components/ui/progress'
import { Skeleton } from '@/components/ui/skeleton'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { SqlNote } from '@/components/sql-note'
import { StatusPill } from '@/components/tone'
import { useCurve, useNgCells, useTrace, type TraceAnswer, type TraceMeasure, type TrayMate } from '@/lib/api'
import { factoryTime, num, opName } from '@/lib/format'
import { EquipmentJump, OpLabel } from '@/components/jump'
import { cn } from '@/lib/utils'

const KIND: Record<string, string> = { cell: '셀', stack: '스택', notched_coil: '노칭 코일', slit_roll: '슬릿 롤', mother_roll: '모롤', slurry_batch: '슬러리 배치', material_lot: '원자재 lot' }
const kindName = (k: string) => KIND[k] ?? k
const fmt = (v: number | null, d = 4) => (v === null ? '–' : Number(v.toFixed(d)).toString())

function Panel({ title, note, children, sql, sqlId }: { title: string; note?: string; children: React.ReactNode; sql?: string; sqlId?: string }) {
  return (
    <section className="overflow-hidden rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]">
      <header className="flex flex-wrap items-baseline gap-x-3 gap-y-1 border-b px-5 py-3.5">
        <h2 className="text-sm font-semibold">{title}</h2>
        {note && <p className="text-xs text-muted-foreground">{note}</p>}
      </header>
      {children}
      {sql && <SqlNote sql={sql} testId={sqlId} />}
    </section>
  )
}

/** Where the value sits between its limits. The band is the spec window; the mark is the reading. */
function SpecBar({ m }: { m: TraceMeasure }) {
  if (m.value === null || (m.lsl === null && m.usl === null)) return <span className="text-xs text-muted-foreground">규격 없음</span>
  const lo = m.lsl ?? m.value - Math.abs(m.usl! - m.value) * 2
  const hi = m.usl ?? m.value + Math.abs(m.value - m.lsl!) * 2
  const span = hi - lo || 1
  const pad = span * 0.25
  const min = lo - pad, max = hi + pad
  const x = (v: number) => `${Math.min(100, Math.max(0, ((v - min) / (max - min)) * 100))}%`
  const ng = m.result === 'NG'
  return (
    <div className="relative h-2 w-40 rounded-full bg-muted" aria-hidden>
      <div className="absolute inset-y-0 rounded-full bg-ok-soft ring-1 ring-ok/30" style={{ left: x(lo), right: `calc(100% - ${x(hi)})` }} />
      <div className={cn('absolute top-1/2 size-2.5 -translate-1/2 rounded-full ring-2 ring-surface', ng ? 'bg-crit' : 'bg-foreground/70')} style={{ left: x(m.value) }} />
    </div>
  )
}

const trayConfig = { drop: { label: '전압 강하', color: 'var(--chart-5)' } } satisfies ChartConfig

/** The tray's K limit (mV/day) as MES stored it with the readings: one value per tray, the drop limit per day. Null on readings stored before Task 7. */
const kLimit = (mates: TrayMate[]) => mates.find(m => m.kLimitMvPerDay !== null)?.kLimitMvPerDay ?? null

const curveConfig = { v: { label: '전압 V', color: 'var(--chart-1)' }, i: { label: '전류 A', color: 'var(--chart-5)' } } satisfies ChartConfig

/** A P15 charge curve file: voltage and current over the step, from the file outside MES that the reading's curve_uri names. */
function CurveView({ uri, onClose }: { uri: string; onClose: () => void }) {
  const q = useCurve(uri)
  return (
    <div data-testid="trace-curve" className="border-t px-5 py-4">
      <div className="mb-2 flex flex-wrap items-baseline justify-between gap-2">
        <p className="text-sm font-semibold">P15 충전 곡선 <span className="ml-1 font-mono text-[11px] font-normal text-muted-foreground">{uri}</span></p>
        <button type="button" onClick={onClose} className="text-xs text-muted-foreground hover:text-foreground">닫기</button>
      </div>
      {q.isPending && <Skeleton className="h-48 w-full" />}
      {q.isError && <p className="text-sm text-muted-foreground">곡선 파일을 읽지 못했습니다. 파일이 지워졌거나 곡선 폴더 설정이 다릅니다. 측정값은 MES에 그대로 있습니다.</p>}
      {q.data && (
        <>
          <ChartContainer config={curveConfig} className="aspect-auto h-48 w-full">
            <LineChart data={q.data.points.map(p => ({ h: p.t / 3600, v: p.v, i: p.i }))} margin={{ left: -8, right: -8 }}>
              <CartesianGrid vertical={false} />
              <XAxis dataKey="h" type="number" tickLine={false} axisLine={false} fontSize={10} tickFormatter={h => `${Number(h).toFixed(1)}h`} domain={['dataMin', 'dataMax']} />
              <YAxis yAxisId="v" tickLine={false} axisLine={false} fontSize={10} domain={['auto', 'auto']} />
              <YAxis yAxisId="i" orientation="right" tickLine={false} axisLine={false} fontSize={10} />
              <ChartTooltip content={<ChartTooltipContent labelFormatter={(_l, p) => `${Number(p?.[0]?.payload?.h ?? 0).toFixed(2)} h`} />} />
              <Line yAxisId="v" dataKey="v" stroke="var(--color-v)" dot={false} strokeWidth={1.5} isAnimationActive={false} />
              <Line yAxisId="i" dataKey="i" stroke="var(--color-i)" dot={false} strokeWidth={1.5} isAnimationActive={false} />
            </LineChart>
          </ChartContainer>
          <p className="mt-2 text-xs text-muted-foreground">왼쪽 축 전압 · 오른쪽 축 전류 · 점 {q.data.total}개{q.data.total > q.data.points.length ? ` 중 ${q.data.points.length}개` : ''}.</p>
        </>
      )}
    </div>
  )
}

function Result({ a }: { a: TraceAnswer }) {
  const [curve, setCurve] = useState<string | null>(null)
  const ng = a.measures.find(m => m.result === 'NG')
  return (
    <>
      <div className="mb-6 flex flex-wrap items-center gap-3">
        <h2 data-testid="trace-title" className="font-mono text-2xl font-semibold tracking-tight">{a.cell}</h2>
        {ng ? <StatusPill tone="crit" className="h-7 px-3 text-sm">NG · {ng.opCode} {opName(ng.opCode)}</StatusPill> : <StatusPill tone="ok" className="h-7 px-3 text-sm">NG 없음</StatusPill>}
        <span className="text-sm text-muted-foreground">공장 {factoryTime(a.asOf)} 기준 · MES에 남은 기록만 씁니다</span>
      </div>
      <OperationsBrief key={a.cell} cell={a.cell} />
      {ng && <CauseSection key={`cause-${a.cell}`} cell={a.cell} />}
      <div className="grid grid-cols-[minmax(0,1.25fr)_minmax(0,1fr)] gap-5 max-xl:grid-cols-1">
        <Panel title="공정별 측정값" note="규격은 측정한 시각에 유효했던 버전" sql={a.statements[0]?.sql} sqlId="sql-0">
          <Table data-testid="trace-measures">
            <TableHeader><TableRow><TableHead>공정</TableHead><TableHead className="text-right">측정값</TableHead><TableHead>규격 안 위치</TableHead><TableHead>판정</TableHead><TableHead className="text-right">시각</TableHead></TableRow></TableHeader>
            <TableBody>
              {a.measures.map((m, i) => {
                // one reading has a line per characteristic (cell value, then its extras): the operation is named on its first line only
                const prev = i > 0 ? a.measures[i - 1] : null
                const sameReading = prev !== null && prev.opCode === m.opCode && prev.measuredAt === m.measuredAt
                return (
                <TableRow key={i} className={cn(m.result === 'NG' && 'bg-crit-soft/50 hover:bg-crit-soft/70', sameReading && 'border-t-0')}>
                  <TableCell>{!sameReading && <OpLabel opCode={m.opCode} />}<div className="font-mono text-[11px] text-muted-foreground">{m.characteristic ?? ''}</div></TableCell>
                  <TableCell className="text-right font-mono tabular-nums">{fmt(m.value)}<span className="ml-1 font-sans text-xs text-muted-foreground">{m.uom ?? ''}</span></TableCell>
                  <TableCell><SpecBar m={m} /><div className="mt-1 font-mono text-[11px] text-muted-foreground">{m.lsl !== null ? fmt(m.lsl) : ''}{m.lsl !== null && m.usl !== null ? ' ~ ' : m.lsl !== null ? ' 이상' : ''}{m.usl !== null ? `${fmt(m.usl)}${m.lsl === null ? ' 이하' : ''}` : ''}</div>{m.opCode === 'P22' && m.characteristic === 'ocv2_v' && <div data-testid="trace-ocv-note" className="mt-0.5 whitespace-normal text-[11px] text-muted-foreground">범위는 설비 판정, 강하는 MES의 트레이 OCV 강하 규칙</div>}</TableCell>
                  <TableCell><StatusPill tone={m.result === 'NG' ? 'crit' : m.result === 'OK' ? 'ok' : 'idle'}>{m.result}</StatusPill>{m.grade && <span data-testid="trace-grade" className="ml-2 text-xs text-muted-foreground" title="MES가 용량·ACIR·K로 매긴 등급">등급 {m.grade}</span>}{m.curveAvailable && m.curveUri && <button type="button" data-testid="trace-curve-link" onClick={() => setCurve(m.curveUri)} className="ml-2 text-xs text-primary hover:underline">곡선 보기</button>}</TableCell>
                  <TableCell className="text-right font-mono text-[13px] text-muted-foreground tabular-nums">{sameReading ? '' : factoryTime(m.measuredAt)}</TableCell>
                </TableRow>
                )
              })}
            </TableBody>
          </Table>
          {curve && <CurveView uri={curve} onClose={() => setCurve(null)} />}
        </Panel>
        <Panel title="계보" sql={a.statements[1]?.sql} sqlId="sql-1">
          <ol data-testid="trace-chain" className="px-5 py-4">
            {a.chain.map((n, i) => (
              <li key={i} className="relative flex gap-3 pb-4 last:pb-0" style={{ marginLeft: `${n.depth * 14}px` }}>
                {i < a.chain.length - 1 && <span aria-hidden className="absolute top-5 left-[5px] h-[calc(100%-12px)] w-px bg-border" />}
                <span className={cn('mt-1.5 size-[11px] shrink-0 rounded-full border-2', n.depth === 0 ? 'border-primary bg-primary' : 'border-muted-foreground/50 bg-surface')} />
                <div className="min-w-0">
                  <div className="text-xs text-muted-foreground">{kindName(n.kind)}{n.pole && ` · ${n.pole === 'C' ? '양극' : '음극'}`}</div>
                  <div className="font-mono text-[13px]">{n.code.startsWith('LOT-') ? <Link className="text-primary hover:underline" to={`/lots/${n.code}`}>{n.code}</Link> : n.code}</div>
                  <div className="text-[11px] text-muted-foreground tabular-nums">공장 {factoryTime(n.bornAt)}{n.qty !== null && ` · 소비 ${num(n.qty)}`}</div>
                </div>
              </li>
            ))}
          </ol>
        </Panel>
      </div>
      <div className="mt-5 grid grid-cols-2 gap-5 max-xl:grid-cols-1">
        <Panel title="노칭 금형" note="찍을 때 타수 · 한도에 가까울수록 burr 위험" sql={a.statements[2]?.sql} sqlId="sql-2">
          <div className="divide-y">
            {a.dies.length === 0 && <p className="px-5 py-6 text-sm text-muted-foreground">이 셀의 코일 노칭 기록이 없습니다.</p>}
            {a.dies.map(d => {
              const ratio = d.strokeLimit ? (d.strokesAfter / d.strokeLimit) * 100 : 0
              return (
                <div key={d.coilCode} className="grid grid-cols-[1fr_auto] gap-x-4 gap-y-2 px-5 py-4">
                  <div>
                    <div className="text-xs text-muted-foreground">{d.pole === 'C' ? '양극' : '음극'} · {d.coilCode} · 설비 <span className="font-mono">{d.equipmentCode}</span> <EquipmentJump code={d.equipmentCode} className="ml-1 size-5 align-middle" /></div>
                    <div data-testid={`die-${d.coilCode}`} className="mt-0.5 font-mono text-base font-semibold">{d.toolCode}</div>
                  </div>
                  <div className="text-right"><div className="text-xs text-muted-foreground">그때 타수</div><div data-testid={`strokes-${d.coilCode}`} className="font-mono font-semibold tabular-nums">{num(d.strokesAfter)}</div></div>
                  <div className="col-span-2">
                    <Progress value={ratio} className={cn('h-1.5', ratio > 90 && '[&>div]:bg-crit', ratio > 75 && ratio <= 90 && '[&>div]:bg-warn')} />
                    <div className="mt-1.5 flex justify-between text-[11px] text-muted-foreground tabular-nums">
                      <span>한도 {d.strokeLimit ? num(d.strokeLimit) : '–'} 중 {ratio.toFixed(0)}%</span>
                      <span>{d.firstArticleBurrUm !== null ? `마지막 초품 burr ${d.firstArticleBurrUm.toFixed(1)} µm` : '초품 burr 기록 없음'}</span>
                    </div>
                  </div>
                </div>
              )
            })}
          </div>
        </Panel>
        <Panel title="같은 트레이의 OCV 강하" note="판정 MES · 트레이 중앙값보다 규격만큼 넘게 크면 NG" sql={a.statements[3]?.sql} sqlId="sql-3">
          {!a.tray ? <p className="px-5 py-6 text-sm text-muted-foreground">이 셀은 아직 P22(OCV2)를 거치지 않았습니다. 트레이 비교는 P22 뒤에 생깁니다.</p> : (
            <div className="px-5 py-4">
              <p data-testid="tray-summary" className="mb-3 text-sm text-muted-foreground">
                {a.tray.fixedRule ? `판정 셀이 ${a.tray.minCells}개보다 적어 고정 한도 ${a.tray.fixedMv.toFixed(1)} mV를 씁니다.` : <>중앙값 <b className="text-foreground">{a.tray.medianDropMv?.toFixed(2)} mV</b> + 규격 {a.tray.uslMv?.toFixed(1)} mV = 한계 <b className="text-foreground">{a.tray.thresholdMv?.toFixed(2)} mV</b></>}
                {kLimit(a.tray.mates) !== null && <> · K 한계 <b className="text-foreground">{kLimit(a.tray.mates)!.toFixed(2)} mV/일</b></>}
              </p>
              <ChartContainer config={trayConfig} className="aspect-auto h-52 w-full">
                <BarChart data={a.tray.mates.map(m => ({ code: m.code.slice(-4), drop: m.dropMv ?? 0, self: m.isSelf, ng: m.result === 'NG' }))} margin={{ left: -16, right: 4 }}>
                  <CartesianGrid vertical={false} />
                  <XAxis dataKey="code" tickLine={false} axisLine={false} interval={0} height={22}
                    tick={({ x, y, payload, index }) => {
                      const shown = trayLabels(a.tray!.mates)
                      if (!shown.has(index)) return <g />
                      const self = a.tray!.mates[index]?.isSelf
                      return <text x={x} y={Number(y) + 10} textAnchor="middle" fontSize={10} fontWeight={self ? 700 : 400} fill={self ? 'var(--foreground)' : 'var(--muted-foreground)'}>{payload.value}</text>
                    }} />
                  <YAxis tickLine={false} axisLine={false} fontSize={10} unit="" />
                  <ChartTooltip content={<ChartTooltipContent hideIndicator formatter={(v, _n, p) => <span className="tabular-nums">셀 …{p.payload.code} · {Number(v).toFixed(2)} mV{p.payload.ng ? ' · NG' : ''}</span>} />} />
                  {a.tray.thresholdMv !== null && <ReferenceLine y={a.tray.thresholdMv} stroke="var(--crit)" strokeDasharray="4 3" />}
                  <Bar dataKey="drop" radius={[3, 3, 0, 0]} isAnimationActive={false}>
                    {a.tray.mates.map((m, i) => <Cell key={i} fill={m.result === 'NG' ? 'var(--crit)' : m.isSelf ? 'var(--primary)' : 'var(--chart-5)'} fillOpacity={m.isSelf || m.result === 'NG' ? 1 : 0.45} />)}
                  </Bar>
                </BarChart>
              </ChartContainer>
              <p className="mt-2 text-xs text-muted-foreground">진한 막대 = 이 셀 · 빨강 = NG · 점선 = 한계</p>
              <details className="mt-3 rounded-lg border">
                <summary className="cursor-pointer px-3 py-2 text-xs text-muted-foreground">트레이 셀 {a.tray.mates.length}개 값 보기</summary>
                <Table>
                  <TableHeader><TableRow><TableHead>셀</TableHead><TableHead className="text-right">OCV1</TableHead><TableHead className="text-right">OCV2</TableHead><TableHead className="text-right">강하 mV</TableHead><TableHead className="text-right">K mV/일</TableHead><TableHead>판정</TableHead></TableRow></TableHeader>
                  <TableBody data-testid="trace-tray">
                    {a.tray.mates.map(m => (
                      <TableRow key={m.code} data-code={m.code} className={cn(m.isSelf && 'bg-info-soft')}>
                        <TableCell className="font-mono text-[12.5px]">{m.code}{m.isSelf && <span className="ml-1.5 font-sans text-xs text-primary">이 셀</span>}</TableCell>
                        <TableCell className="text-right font-mono tabular-nums">{fmt(m.ocv1V)}</TableCell>
                        <TableCell className="text-right font-mono tabular-nums">{fmt(m.ocv2V)}</TableCell>
                        <TableCell className="text-right font-mono tabular-nums">{m.dropMv?.toFixed(2) ?? '–'}</TableCell>
                        <TableCell className="text-right font-mono tabular-nums">{m.kMvPerDay?.toFixed(2) ?? '–'}</TableCell>
                        <TableCell><StatusPill tone={m.result === 'NG' ? 'crit' : 'ok'}>{m.result}</StatusPill></TableCell>
                      </TableRow>
                    ))}
                  </TableBody>
                </Table>
              </details>
            </div>
          )}
        </Panel>
      </div>
    </>
  )
}

function NgList() {
  const q = useNgCells()
  return (
    <Panel title="최근 NG 셀" sql={q.data?.sql}>
      {!q.data ? <div className="space-y-2 p-5">{Array.from({ length: 6 }, (_, i) => <Skeleton key={i} className="h-8 w-full" />)}</div> : (
        <Table>
          <TableHeader><TableRow><TableHead>셀</TableHead><TableHead>NG 공정</TableHead><TableHead className="text-right">측정값</TableHead><TableHead>사유</TableHead><TableHead className="text-right">시각</TableHead></TableRow></TableHeader>
          <TableBody data-testid="ng-list">
            {q.data.cells.map(c => (
              <TableRow key={c.cell}>
                <TableCell><Link className="font-mono text-[13px] text-primary hover:underline" to={`/trace?cell=${c.cell}`}>{c.cell}</Link></TableCell>
                <TableCell><OpLabel opCode={c.opCode} /></TableCell>
                <TableCell className="text-right font-mono tabular-nums">{fmt(c.value)}</TableCell>
                <TableCell className="font-mono text-xs">{c.reasonCode ?? '–'}</TableCell>
                <TableCell className="text-right font-mono text-[13px] text-muted-foreground tabular-nums">{factoryTime(c.measuredAt)}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}
    </Panel>
  )
}

/**
 * Which bars of the tray chart get their cell number under them: 23 numbers do not fit side by side, so this cell and the NG cells always,
 * then every few bars, and never two numbers within two bars of each other (they would run into each other).
 */
function trayLabels(mates: { isSelf: boolean; result: string | null }[]): Set<number> {
  const shown = new Set<number>()
  const clear = (i: number) => ![...shown].some(j => Math.abs(j - i) < 3)
  mates.forEach((m, i) => { if (m.isSelf) shown.add(i) })
  mates.forEach((m, i) => { if (m.result === 'NG' && clear(i)) shown.add(i) })
  const step = Math.max(3, Math.ceil(mates.length / 7))
  for (let i = 0; i < mates.length; i += step) if (clear(i)) shown.add(i)
  if (mates.length > 1 && clear(mates.length - 1)) shown.add(mates.length - 1)
  return shown
}

export default function TracePage() {
  const [params] = useSearchParams()
  const cell = params.get('cell') ?? undefined
  const navigate = useNavigate()
  const [text, setText] = useState(cell ?? '')
  const q = useTrace(cell)
  const submit = () => { const c = text.trim().toUpperCase(); if (c) navigate(`/trace?cell=${encodeURIComponent(c)}`) }
  return (
    <>
      <PageHeader title="셀 추적" />
      <form onSubmit={e => { e.preventDefault(); submit() }} className="mb-6 flex max-w-xl gap-2">
        <div className="relative flex-1">
          <Search className="pointer-events-none absolute top-1/2 left-3 size-4 -translate-y-1/2 text-muted-foreground" />
          <input value={text} onChange={e => setText(e.target.value)} placeholder="CELL-00128364" aria-label="셀 코드"
            className="h-10 w-full rounded-lg border bg-surface pr-3 pl-9 font-mono text-sm outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/30" />
        </div>
        <Button type="submit" className="h-10 px-5">추적</Button>
      </form>
      {cell && q.isPending && <div className="space-y-4"><Skeleton className="h-9 w-96" /><Skeleton className="h-96 w-full rounded-xl" /></div>}
      {cell && q.isError && (
        <div role="alert" data-testid="trace-message" className="mb-6 rounded-xl border border-warn/40 bg-warn-soft px-5 py-4 text-sm">
          {(q.error as { status?: number }).status === 404 ? `'${cell}' 셀이나 스택을 찾지 못했습니다. 아래 최근 NG 셀에서 골라 보세요.` : '추적 정보를 불러오지 못했습니다. 서버 연결을 확인하세요.'}
        </div>
      )}
      {q.data && <Result a={q.data} />}
      <div className={cn(q.data && 'mt-8')}><NgList /></div>
    </>
  )
}
