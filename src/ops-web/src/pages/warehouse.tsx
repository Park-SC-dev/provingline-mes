import { AlertTriangle, ClipboardCheck, CircleCheck, FlaskConical, Package, PackageCheck, RefreshCw, Truck, Warehouse as WarehouseIcon } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import { OperationsBrief } from '@/components/operations-brief'
import { Panel } from '@/components/dash'
import { Term } from '@/components/term'
import { Skeleton } from '@/components/ui/skeleton'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { StatusPill } from '@/components/tone'
import { useWarehouse, type WarehouseSummary, type WhMaterial } from '@/lib/api'
import { duration, factoryTime, materialName, num, type Tone } from '@/lib/format'
import { cn } from '@/lib/utils'

const dayWord = (offset: number) => (offset <= 0 ? '오늘' : offset === 1 ? '내일' : `${offset}일 뒤`)
const TONE_TEXT: Record<Tone, string> = { ok: 'text-ok', warn: 'text-warn', crit: 'text-crit', info: 'text-info', idle: 'text-muted-foreground' }
const BAR: Record<Tone, string> = { ok: 'bg-ok', warn: 'bg-warn', crit: 'bg-crit', info: 'bg-info', idle: 'bg-muted-foreground/40' }

/** Under 3 days the line overview raises an alert too (material_low); 3 to 5 is a heads-up. */
const coverTone = (days: number | null): Tone => (days === null ? 'idle' : days < 3 ? 'crit' : days < 5 ? 'warn' : 'ok')

const qty = (n: number, uom: string) => `${num(Math.round(n))} ${uom}`
const lowest = (ms: WhMaterial[]) => ms.filter(m => m.readyDays !== null).sort((a, b) => a.readyDays! - b.readyDays!)[0]

/** The three answers at the top, worked out from the numbers (nothing here is typed in by hand): what is the state, and what to do about it. */
function answers(d: WarehouseSummary): { id: string; tone: Tone; icon: typeof Package; text: string }[] {
  const low = lowest(d.materials)
  const inLab = d.materials.reduce((s, m) => s + m.qualityLots, 0)
  const available = d.materials.reduce((s, m) => s + m.availableLots, 0)
  const truck = d.nextTruck
  const material = [
    low
      ? `바로 투입할 수 있는 재고는 가장 적은 ${materialName(low.code)}도 ${low.readyDays!.toFixed(1)}일치 있습니다.`
      : `원자재는 ${d.materials.length}종, 검사를 통과한 lot이 ${num(available)}개 있습니다. 이 라인에는 계획 속도가 없어 며칠치인지는 계산하지 않습니다.`,
    low && low.readyDays! < 3 ? '3일치 아래입니다. 공급사에 입고 일정을 확인하세요.' : null,
    d.truckInfoMissing ? '트럭 정보 없음: 입고 예정(ASN)이 30공장시간 넘게 들어오지 않았습니다. 입고 도크가 꺼져 있거나 시뮬레이터와 다른 라인 파일을 읽고 있는지 확인하세요.' : null,
    truck ? (truck.eta <= d.asOf ? '트럭이 도착해 입고하는 중입니다.' : `다음 트럭은 ${dayWord(truck.dayOffset)} ${truck.clock} 도착 예정입니다.`) : '아직 입고 예정이 없습니다.',
    inLab > 0 ? `검사실에서 결과를 기다리는 lot이 ${num(inLab)}개 있습니다.` : null,
  ].filter(Boolean).join(' ')

  const f = d.finished
  const units = f.availableUnits + f.blockedUnits
  const usedPct = f.slotsTotal ? Math.round((f.slotsUsed / f.slotsTotal) * 100) : 0
  const finished = [
    units === 0
      ? `완제품 창고는 비어 있습니다. 창고 칸은 ${num(f.slotsTotal)}개입니다.`
      : `완제품 창고에는 트레이 ${num(units)}개(셀 ${num(f.availableCells + f.blockedCells)}개)가 있고, 창고 칸 ${num(f.slotsTotal)}개 중 ${num(f.slotsUsed)}개(${usedPct}%)를 쓰고 있습니다.`,
    f.blockedUnits > 0 ? `Hold로 막힌 트레이 ${num(f.blockedUnits)}개는 나가지 못합니다.` : null,
    f.activeAllocations > 0 ? `출하하려고 확보해 둔 트레이는 ${num(f.activeAllocations)}개입니다.` : null,
  ].filter(Boolean).join(' ')

  const r = d.reconciliation
  const recon = r.last
    ? `재고 대사는 공장 ${factoryTime(r.last.at)}에 마지막으로 돌았고, ${num(r.last.checked)}개를 맞춰 보아 ${r.last.diffs === 0 ? '어긋난 것이 없었습니다.' : `어긋난 것 ${num(r.last.diffs)}건을 찾았습니다. 아래 표에서 장부(WMS) 위치와 크레인(MCS) 기록 위치를 확인하세요.`}`
    : '재고 대사는 아직 한 번도 돌지 않았습니다. 공장 시각 8시간마다 돕니다.'

  return [
    { id: 'materials', tone: low && coverTone(low.readyDays) === 'crit' ? 'crit' : d.truckInfoMissing ? 'warn' : low ? coverTone(low.readyDays) : 'idle', icon: d.truckInfoMissing || (low && low.readyDays! < 5) ? AlertTriangle : Truck, text: material },
    { id: 'finished', tone: f.blockedUnits > 0 ? 'warn' : 'ok', icon: PackageCheck, text: finished },
    { id: 'recon', tone: r.last ? (r.last.diffs > 0 ? 'crit' : 'ok') : 'idle', icon: ClipboardCheck, text: recon },
  ]
}

function Answers({ d }: { d: WarehouseSummary }) {
  return (
    <section data-testid="wh-answer" aria-label="요약" className="rounded-2xl border bg-surface p-1.5 shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]">
      <ul className="divide-y">
        {answers(d).map(a => (
          <li key={a.id} data-testid={`wh-answer-${a.id}`} data-tone={a.tone} className="flex items-start gap-3 px-4 py-3.5">
            <span className={cn('mt-0.5 grid size-8 shrink-0 place-items-center rounded-lg border bg-muted/40', TONE_TEXT[a.tone])}><a.icon className="size-4" aria-hidden /></span>
            <p className="max-w-[80ch] text-[15px] leading-relaxed">{a.text}</p>
          </li>
        ))}
      </ul>
    </section>
  )
}

function Lots({ n, q, uom, dim }: { n: number; q: number; uom: string; dim?: boolean }) {
  if (n === 0) return <span className="text-muted-foreground/60">–</span>
  return (
    <div className={cn('leading-tight', dim && 'text-muted-foreground')}>
      <div className="font-medium tabular-nums">{num(n)}개</div>
      <div className="text-xs text-muted-foreground tabular-nums">{qty(q, uom)}</div>
    </div>
  )
}

function Materials({ d }: { d: WarehouseSummary }) {
  const rows = [...d.materials].sort((a, b) => (a.readyDays ?? Infinity) - (b.readyDays ?? Infinity) || a.code.localeCompare(b.code))
  const t = d.nextTruck
  return (
    <Panel title="원자재" icon={Package} bodyClassName="overflow-hidden">
      <div data-testid="wh-next-truck" className="flex flex-wrap items-center gap-x-3 gap-y-1 border-b bg-muted/30 px-4 py-2.5 text-[13px]">
        <Truck className="size-4 text-muted-foreground" aria-hidden />
        {t ? (
          <span>다음 트럭 <b>{dayWord(t.dayOffset)} {t.clock}</b> · 자재 {t.materials}종 {num(t.lots)}개 lot 도착 예정 <span className="text-muted-foreground">({t.eta <= d.asOf ? '도착함' : `${duration(t.eta - d.asOf)} 뒤`})</span></span>
        ) : <span className="text-muted-foreground">입고 예정이 아직 없습니다.</span>}
        <span className="ml-auto text-xs text-muted-foreground"><Term id="asn">입고 예정</Term>은 도착 하루 전에 받습니다.</span>
      </div>
      <Table>
        <TableHeader>
          <TableRow className="bg-muted/40 hover:bg-muted/40">
            <TableHead>자재</TableHead>
            <TableHead className="w-56"><Term id="cover">즉시 투입 가능</Term></TableHead>
            <TableHead><Term tip="입고 검사를 통과한 창고 lot입니다. 유효기간은 즉시 투입 가능 일수에 반영합니다.">검사 합격</Term></TableHead>
            <TableHead><Term id="iqc">검사 중</Term></TableHead>
            <TableHead><Term tip="문제가 있어 쓰지 못하게 잠가 둔 lot입니다. 불합격 lot은 공급사에 돌려보내 여기 남지 않습니다.">막힘</Term></TableHead>
            <TableHead><Term tip="공정이 쓰기 시작해 창고를 떠났고 아직 라인 옆에서 쓰는 중인 lot입니다. 라인이 다음 lot로 넘어가면 앞 lot은 다 쓴 것으로 닫혀 이 숫자에서 빠집니다. 며칠치 계산에는 들어가지 않습니다.">라인으로 나감</Term></TableHead>
            <TableHead>다음 입고</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {rows.map(m => {
            const tone = coverTone(m.readyDays)
            return (
              <TableRow key={m.code} data-testid={`wh-material-${m.code}`} data-tone={tone}>
                <TableCell><div className="font-medium">{materialName(m.code)}</div><div className="font-mono text-xs text-muted-foreground">{m.code}</div></TableCell>
                <TableCell>
                  {m.readyDays === null ? <span className="text-muted-foreground">계산 안 함</span> : (
                    <div className="flex items-center gap-2.5">
                      <span data-testid={`wh-cover-${m.code}`} className={cn('w-14 shrink-0 text-right text-[15px] font-semibold tabular-nums', tone === 'ok' ? '' : TONE_TEXT[tone])}>{m.readyDays.toFixed(1)}일</span>
                      <span className="h-1.5 min-w-16 flex-1 overflow-hidden rounded-full bg-muted" aria-hidden><span className={cn('block h-full rounded-full', BAR[tone])} style={{ width: `${Math.min(100, (m.readyDays / 10) * 100)}%` }} /></span>
                      {tone !== 'ok' && <StatusPill tone={tone}>{tone === 'crit' ? '부족' : '적음'}</StatusPill>}
                    </div>
                  )}
                  {m.coverDays !== null && <small className="text-muted-foreground">검사 대기 포함 장부 재고 {m.coverDays.toFixed(1)}일</small>}
                </TableCell>
                <TableCell><Lots n={m.availableLots} q={m.availableQty} uom={m.uom} /></TableCell>
                <TableCell><Lots n={m.qualityLots} q={m.qualityQty} uom={m.uom} /></TableCell>
                <TableCell><Lots n={m.blockedLots} q={m.blockedQty} uom={m.uom} /></TableCell>
                <TableCell><Lots n={m.issuedLots} q={m.issuedQty} uom={m.uom} dim /></TableCell>
                <TableCell className="text-[13px] text-muted-foreground">{m.nextNotice ? `${num(m.nextNotice.lotCount)}개 lot · ${m.nextNotice.eta <= d.asOf ? '도착함' : `${duration(m.nextNotice.eta - d.asOf)} 뒤`}` : '–'}</TableCell>
              </TableRow>
            )
          })}
        </TableBody>
      </Table>
    </Panel>
  )
}

const IQC: Record<string, { label: string; tone: Tone }> = { pass: { label: '합격', tone: 'ok' }, fail: { label: '불합격 · 공급사 반품', tone: 'crit' }, pending: { label: '검사 중', tone: 'info' } }

function Receipts({ d }: { d: WarehouseSummary }) {
  return (
    <Panel title="최근 도착한 lot" icon={FlaskConical} bodyClassName="overflow-hidden">
      <div data-testid="wh-receipts">
        {d.receipts.length === 0 ? (
          <p className="px-5 py-6 text-sm text-muted-foreground">아직 도착한 트럭이 없습니다. 지금 창고에 있는 자재는 공장을 열 때 채워 둔 재고입니다.</p>
        ) : (
          <Table>
            <TableHeader><TableRow className="bg-muted/40 hover:bg-muted/40"><TableHead>Lot</TableHead><TableHead>자재</TableHead><TableHead className="text-right">수량</TableHead><TableHead className="text-right">도착</TableHead><TableHead>검사 결과</TableHead></TableRow></TableHeader>
            <TableBody>
              {d.receipts.map(r => {
                const v = IQC[r.iqc]
                const uom = d.materials.find(m => m.code === r.material)?.uom ?? ''
                return (
                  <TableRow key={r.lotCode} data-testid="wh-receipt" data-iqc={r.iqc}>
                    <TableCell className="font-mono text-[13px]">{r.lotCode}</TableCell>
                    <TableCell>{materialName(r.material)}</TableCell>
                    <TableCell className="text-right tabular-nums">{qty(r.qty, uom)}</TableCell>
                    <TableCell className="text-right text-muted-foreground tabular-nums">공장 {factoryTime(r.receivedAt)}</TableCell>
                    <TableCell><StatusPill tone={v.tone}>{v.label}</StatusPill>{r.inspectedAt !== null && <span className="ml-2 text-xs text-muted-foreground tabular-nums">공장 {factoryTime(r.inspectedAt)}</span>}</TableCell>
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        )}
      </div>
    </Panel>
  )
}

function Tile({ label, tip, value, unit, foot, tone = 'ok' }: { label: React.ReactNode; tip?: string; value: string; unit: string; foot?: React.ReactNode; tone?: Tone; }) {
  return (
    <div className="rounded-xl border bg-surface px-4 py-3.5">
      <div className="text-xs text-muted-foreground">{tip ? <Term tip={tip}>{label}</Term> : label}</div>
      <div className="mt-1.5 flex items-baseline gap-1"><span className={cn('text-[26px] leading-none font-semibold tabular-nums', tone !== 'ok' && TONE_TEXT[tone])}>{value}</span><span className="text-sm text-muted-foreground">{unit}</span></div>
      {foot && <div className="mt-2 text-xs text-muted-foreground">{foot}</div>}
    </div>
  )
}

function Finished({ d }: { d: WarehouseSummary }) {
  const f = d.finished
  const pct = f.slotsTotal ? (f.slotsUsed / f.slotsTotal) * 100 : 0
  return (
    <Panel title="완제품 · 출하" icon={WarehouseIcon} bodyClassName="overflow-hidden">
      <div data-testid="wh-finished" className="grid grid-cols-4 gap-3 p-3 max-lg:grid-cols-2">
        <Tile label="창고 칸 사용" tip="완제품 트레이를 하나씩 놓는 창고 칸 중 지금 차 있는 칸입니다." value={num(f.slotsUsed)} unit={`/ ${num(f.slotsTotal)}칸`}
          foot={<span className="block h-1.5 overflow-hidden rounded-full bg-muted" aria-hidden><span className="block h-full rounded-full bg-primary/70" style={{ width: `${pct}%` }} /></span>} />
        <Tile label="내보낼 수 있는 트레이" tip="검사를 마치고 Hold도 없어 바로 출하할 수 있는 트레이입니다." value={num(f.availableUnits)} unit="개" foot={`셀 ${num(f.availableCells)}개`} />
        <Tile label="Hold로 막힌 트레이" tip="품질 문제가 의심돼 멈춰 둔 트레이입니다. Hold가 풀리기 전에는 출하하지 못합니다." value={num(f.blockedUnits)} unit="개" tone={f.blockedUnits > 0 ? 'warn' : 'ok'} foot={`셀 ${num(f.blockedCells)}개`} />
        <Tile label={<Term id="allocation">출하 할당 중</Term>} value={num(f.activeAllocations)} unit="개" foot="주문에 확보해 두고 아직 나가지 않은 트레이" />
      </div>
      <div data-testid="wh-shipments" className="border-t">
        <div className="px-4 py-2.5 text-[13px] font-medium">최근 출하</div>
        {f.shipments.length === 0 ? <p className="px-4 pb-5 text-sm text-muted-foreground">아직 출하한 트레이가 없습니다.</p> : (
          <Table>
            <TableHeader><TableRow className="bg-muted/40 hover:bg-muted/40"><TableHead>출하 번호</TableHead><TableHead>고객</TableHead><TableHead className="text-right">셀</TableHead><TableHead className="text-right">출하 시각</TableHead></TableRow></TableHeader>
            <TableBody>
              {f.shipments.map(s => (
                <TableRow key={s.code}>
                  <TableCell className="font-mono text-[13px]">{s.code}</TableCell><TableCell>{s.customer}</TableCell>
                  <TableCell className="text-right tabular-nums">{num(s.cells)}</TableCell><TableCell className="text-right text-muted-foreground tabular-nums">공장 {factoryTime(s.shippedAt)}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </div>
    </Panel>
  )
}

const DIFF_KIND: Record<string, string> = {
  location_mismatch: '위치가 다름', issued_without_use: '라인으로 나갔는데 쓴 기록이 없음', use_without_issue: '쓴 기록은 있는데 라인으로 나간 기록이 없음', other: '그 밖',
}
const TRIGGER: Record<string, string> = { periodic: '정기', recovery: '장애 복구 뒤', manual: '수동' }

function Reconciliation({ d }: { d: WarehouseSummary }) {
  const r = d.reconciliation
  return (
    <Panel title="재고 대사" icon={ClipboardCheck} bodyClassName="overflow-hidden"
      actions={<span className="text-xs text-muted-foreground">8시간마다 <Term id="reconciliation">WMS 장부와 크레인·라인 기록</Term>을 대조</span>}>
      <div data-testid="wh-recon">
        {r.runs === 0 ? <p className="px-5 py-6 text-sm text-muted-foreground">아직 대사가 돌지 않았습니다.</p> : (
          <>
            <Table data-testid="wh-runs">
              <TableHeader><TableRow className="bg-muted/40 hover:bg-muted/40"><TableHead>돈 시각</TableHead><TableHead>종류</TableHead><TableHead className="text-right">맞춰 본 개수</TableHead><TableHead>결과</TableHead></TableRow></TableHeader>
              <TableBody>
                {r.recent.map(x => (
                  <TableRow key={x.runId}>
                    <TableCell className="tabular-nums">공장 {factoryTime(x.at)}</TableCell><TableCell className="text-muted-foreground">{TRIGGER[x.trigger] ?? x.trigger}</TableCell>
                    <TableCell className="text-right tabular-nums">{num(x.checked)}</TableCell>
                    <TableCell>{x.diffs === 0 ? <StatusPill tone="ok">어긋남 없음</StatusPill> : <StatusPill tone="crit">어긋남 {num(x.diffs)}건</StatusPill>}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
            {r.diffs.length > 0 && (
              <div data-testid="wh-diffs" className="border-t">
                <div className="px-4 py-2.5 text-[13px] font-medium">가장 최근 대사에서 어긋난 것</div>
                <Table>
                  <TableHeader><TableRow className="bg-muted/40 hover:bg-muted/40"><TableHead>대상</TableHead><TableHead>무엇이 다른가</TableHead><TableHead>장부(WMS) 위치</TableHead><TableHead>크레인(MCS) 기록 위치</TableHead><TableHead>설명</TableHead></TableRow></TableHeader>
                  <TableBody>
                    {r.diffs.map((x, i) => (
                      <TableRow key={i}><TableCell className="font-mono text-[13px]">{x.unit}</TableCell><TableCell>{DIFF_KIND[x.kind] ?? x.kind}</TableCell>
                        <TableCell className="font-mono text-[13px]">{x.wmsLocation ?? '–'}</TableCell><TableCell className="font-mono text-[13px]">{x.mesLocation ?? '–'}</TableCell>
                        <TableCell className="text-[13px] text-muted-foreground">{x.note}</TableCell></TableRow>
                    ))}
                  </TableBody>
                </Table>
              </div>
            )}
          </>
        )}
      </div>
    </Panel>
  )
}

export default function WarehousePage() {
  const q = useWarehouse()
  return (
    <>
      <PageHeader title="창고" description={q.data ? `공장 ${factoryTime(q.data.asOf)} 기준` : '불러오는 중'}
        actions={<button type="button" onClick={() => q.refetch()} className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted"><RefreshCw className={cn('size-3.5', q.isFetching && 'animate-spin')} />새로고침</button>} />
      {q.isError && !q.data && (
        <div role="alert" data-testid="api-down" className="mb-5 rounded-xl border border-crit/40 bg-crit-soft px-5 py-4 text-sm text-crit">MES 서버가 응답하지 않습니다. 서버가 켜지면 화면이 저절로 이어집니다.</div>
      )}
      {!q.data ? <div className="space-y-4"><Skeleton className="h-40 w-full rounded-2xl" /><Skeleton className="h-96 w-full rounded-2xl" /></div> : (
        <div className="space-y-4">
          {q.isError && <div role="status" data-testid="api-stale" className="rounded-xl border border-warn/40 bg-warn-soft px-4 py-2.5 text-sm">서버 연결이 끊겼습니다. 아래 값은 공장 {factoryTime(q.data.asOf)}에 받은 마지막 값입니다.</div>}
          <Answers d={q.data} />
          <div data-testid="wh-section-materials"><Materials d={q.data} /></div>
          <OperationsBrief topic="warehouse" />
          <div data-testid="wh-section-receipts"><Receipts d={q.data} /></div>
          <div data-testid="wh-section-finished"><Finished d={q.data} /></div>
          <div data-testid="wh-section-recon"><Reconciliation d={q.data} /></div>
        </div>
      )}
      {q.data && q.data.materials.length === 0 && <p className="mt-4 text-sm text-muted-foreground"><CircleCheck className="mr-1 inline size-4" aria-hidden />이 라인에는 원자재 재고 기록이 없습니다.</p>}
    </>
  )
}
