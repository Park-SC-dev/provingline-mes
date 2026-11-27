import { useSearchParams } from 'react-router'
import { CartesianGrid, Line, LineChart, ReferenceLine, XAxis, YAxis } from 'recharts'
import { PageHeader } from '@/components/app-shell'
import { ChartContainer, ChartTooltip, ChartTooltipContent, type ChartConfig } from '@/components/ui/chart'
import { Skeleton } from '@/components/ui/skeleton'
import { SqlNote } from '@/components/sql-note'
import { useSpc, type SpcAnswer } from '@/lib/api'
import { factoryTime } from '@/lib/format'
import { cn } from '@/lib/utils'

/** The summaries MES judges: one chart each. The key is the URL's ?c=. */
const CHARTS = [
  { key: 'loading', op: 3, characteristic: 'loading_mg_cm2', label: '코팅 로딩', note: 'P03 양극 모롤마다 프로파일 1,000개의 평균' },
  { key: 'thickness', op: 4, characteristic: 'thickness_um', label: '압연 두께', note: 'P04 양극 롤마다 한 값' },
  { key: 'moisture', op: 6, characteristic: 'moisture_ppm', label: '건조 수분', note: 'P06 건조 배치마다 칼 피셔 표본 한 값' },
  { key: 'solids', op: 1, characteristic: 'solid_pct', label: '슬러리 고형분', note: 'P01 양극 슬러리 배치마다 한 값' },
] as const

const config = { value: { label: '값', color: 'var(--chart-5)' } } satisfies ChartConfig

const fmt = (v: number | null, d = 3) => (v === null ? '–' : Number(v.toFixed(d)).toString())

/** Control limits dashed, spec limits solid in the alarm colour, the center line thin; NG points red and larger. */
function Chart({ a }: { a: SpcAnswer }) {
  const data = a.points.map((p, i) => ({ i: i + 1, value: p.value, ng: p.result === 'NG', lot: p.lotCode, eq: p.equipmentCode, at: p.measuredAt }))
  const lines = [a.ucl, a.lcl, a.lsl, a.usl, a.centerLine].filter((v): v is number => v !== null)
  const values = [...a.points.map(p => p.value), ...lines]
  const lo = Math.min(...values), hi = Math.max(...values)
  const pad = (hi - lo || Math.abs(hi) || 1) * 0.08
  return (
    <ChartContainer config={config} className="aspect-auto h-72 w-full" data-testid="spc-chart">
      <LineChart data={data} margin={{ left: 0, right: 12, top: 8 }}>
        <CartesianGrid vertical={false} />
        <XAxis dataKey="i" tickLine={false} axisLine={false} fontSize={10} minTickGap={24} />
        <YAxis tickLine={false} axisLine={false} fontSize={10} width={56} domain={[lo - pad, hi + pad]} tickFormatter={v => fmt(Number(v), 2)} />
        <ChartTooltip content={<ChartTooltipContent hideIndicator formatter={(v, _n, p) => (
          <span className="tabular-nums">{p.payload.lot} · {p.payload.eq} · {factoryTime(p.payload.at)} · {fmt(Number(v))} {a.uom ?? ''}{p.payload.ng ? ' · NG' : ''}</span>
        )} />} />
        {a.ucl !== null && <ReferenceLine y={a.ucl} stroke="var(--warn)" strokeDasharray="5 4" label={{ value: 'UCL', position: 'right', fontSize: 10, fill: 'var(--muted-foreground)' }} />}
        {a.lcl !== null && <ReferenceLine y={a.lcl} stroke="var(--warn)" strokeDasharray="5 4" label={{ value: 'LCL', position: 'right', fontSize: 10, fill: 'var(--muted-foreground)' }} />}
        {a.centerLine !== null && <ReferenceLine y={a.centerLine} stroke="var(--muted-foreground)" strokeOpacity={0.6} />}
        {a.usl !== null && <ReferenceLine y={a.usl} stroke="var(--crit)" label={{ value: 'USL', position: 'right', fontSize: 10, fill: 'var(--crit)' }} />}
        {a.lsl !== null && <ReferenceLine y={a.lsl} stroke="var(--crit)" label={{ value: 'LSL', position: 'right', fontSize: 10, fill: 'var(--crit)' }} />}
        <Line dataKey="value" stroke="var(--chart-5)" strokeWidth={1.5} isAnimationActive={false}
          dot={({ cx, cy, payload, index }) => <circle key={index} cx={cx} cy={cy} r={payload.ng ? 4.5 : 2.5} fill={payload.ng ? 'var(--crit)' : 'var(--chart-5)'} data-ng={payload.ng ? '1' : undefined} />} />
      </LineChart>
    </ChartContainer>
  )
}

export default function SpcPage() {
  const [params, setParams] = useSearchParams()
  const chart = CHARTS.find(c => c.key === params.get('c')) ?? CHARTS[0]
  const q = useSpc(chart.op, chart.characteristic)
  const a = q.data && q.data.characteristic === chart.characteristic ? q.data : undefined
  const ng = a?.points.filter(p => p.result === 'NG').length ?? 0
  const outside = a && a.ucl !== null && a.lcl !== null ? a.points.filter(p => p.value > a.ucl! || p.value < a.lcl!).length : 0
  return (
    <>
      <PageHeader title="SPC 관리도" description="롤·배치별 MES 요약 값입니다. 관리 한계 이탈이 규격 이탈보다 먼저 공정 변화를 알립니다." />
      <div className="mb-4 flex flex-wrap gap-2" role="tablist" aria-label="특성">
        {CHARTS.map(c => (
          <button key={c.key} type="button" role="tab" aria-selected={c.key === chart.key} data-testid={`spc-${c.key}`} onClick={() => setParams({ c: c.key })}
            className={cn('rounded-lg border px-3 py-1.5 text-sm transition-colors', c.key === chart.key ? 'border-primary bg-primary text-primary-foreground' : 'bg-surface hover:bg-muted')}>
            {c.label}
          </button>
        ))}
      </div>
      <section className="overflow-hidden rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]">
        <header className="flex flex-wrap items-baseline gap-x-3 gap-y-1 border-b px-5 py-3.5">
          <h2 className="text-sm font-semibold">{chart.label} ({a?.uom ?? '…'})</h2>
          <p className="text-xs text-muted-foreground">{chart.note}. 판정: MES</p>
        </header>
        <div className="px-5 py-4">
          {!a && q.isError ? (
            <p data-testid="spc-error" role="alert" className="py-10 text-center text-sm text-crit">관리도 값을 불러오지 못했습니다. 서버 연결을 확인하세요.</p>
          ) : !a ? <Skeleton className="h-72 w-full" /> : a.points.length === 0 ? (
            <p data-testid="spc-empty" className="py-10 text-center text-sm text-muted-foreground">아직 저장된 값이 없습니다. 이 공정의 Track-out이 끝나면 점이 생깁니다.</p>
          ) : (
            <>
              <p data-testid="spc-summary" className="mb-3 text-sm text-muted-foreground">
                점 {a.points.length}개 · 규격 밖 <b className={cn(ng ? 'text-crit' : 'text-foreground')}>{ng}개</b>
                {a.centerLine !== null
                  ? <> · 중심 {fmt(a.centerLine)} · 관리 한계 {fmt(a.lcl)} ~ {fmt(a.ucl)} · 관리 한계 밖 <b className="text-foreground">{outside}개</b></>
                  : <> · 관리 한계는 처음 {25}점이 모이면 그립니다(지금 {a.baselinePoints}점)</>}
                {(a.lsl !== null || a.usl !== null) && <> · 규격 {fmt(a.lsl)} ~ {fmt(a.usl)}</>}
              </p>
              <Chart a={a} />
              <p className="mt-2 text-xs text-muted-foreground">점선 관리 한계(첫 25점 평균±3σ) · 빨간 선 규격 · 빨간 점 MES NG</p>
            </>
          )}
        </div>
        {a && <SqlNote sql={a.sql} testId="spc-sql" />}
      </section>
    </>
  )
}
