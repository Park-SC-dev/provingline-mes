import { Link, useNavigate, useParams } from 'react-router'
import { ArrowLeft, MapPin, Package } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import { Skeleton } from '@/components/ui/skeleton'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { StatusPill } from '@/components/tone'
import { useLot, type FloorLotDetail } from '@/lib/api'
import { duration, factoryTime, locationText, num, OP_NAME, opName, RUN_STATE, ZONES, ZONE_TONE } from '@/lib/format'
import { EquipmentCode, OpLabel } from '@/components/jump'
import { cn } from '@/lib/utils'

const ZONE_OF = (op: number) => (op <= 6 ? 'electrode' : op <= 12 ? 'assembly' : op <= 21 ? 'formation' : 'shipping') as 'electrode'

/** The 25 operations as one route, with where this lot has been, where it is, and what is left. */
function Route({ lot }: { lot: FloorLotDetail }) {
  const done = new Set(lot.runs.filter(r => r.runState === 'D').map(r => r.opCode))
  const first = lot.runs.length ? Number(lot.runs[0].opCode.slice(1)) : (lot.currentOpId ?? 1)
  const codes = Object.keys(OP_NAME)
  return (
    <div className="overflow-x-auto rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)] px-5 py-5">
      <div className="flex min-w-[880px] gap-4">
        {ZONES.map(z => {
          const ops = codes.filter(c => ZONE_OF(Number(c.slice(1))) === z.id)
          return (
            <div key={z.id} className="min-w-0" style={{ flex: ops.length }}>
              <div className="mb-2 flex items-center gap-1.5 text-xs font-medium text-muted-foreground"><span className="size-2 rounded-full" style={{ background: ZONE_TONE[z.id] }} />{z.name}</div>
              <div className="flex">
                {ops.map(c => {
                  const n = Number(c.slice(1))
                  const isCurrent = lot.currentOpCode === c
                  const isDone = done.has(c)
                  const skipped = n < first && !isDone
                  return (
                    <div key={c} className="group relative flex flex-1 flex-col items-center" title={`${c} ${opName(c)}`}>
                      <div className={cn('absolute top-[7px] left-0 h-[2px] w-full', isDone || isCurrent ? 'bg-primary/70' : 'bg-border')} />
                      <span className={cn('relative z-10 size-4 rounded-full border-2 bg-surface',
                        isDone && 'border-primary bg-primary', isCurrent && 'size-4 border-primary ring-4 ring-primary/20', skipped && 'border-dashed border-border', !isDone && !isCurrent && !skipped && 'border-muted-foreground/40')} />
                      <span className={cn('mt-1.5 font-mono text-[10px]', isCurrent ? 'font-semibold text-primary' : 'text-muted-foreground')}>{c}</span>
                    </div>
                  )
                })}
              </div>
            </div>
          )
        })}
      </div>
      <p className="mt-4 text-xs text-muted-foreground">● 마친 공정 · ○ 지금 공정 · ┄ 경로 아님</p>
    </div>
  )
}

export default function LotPage() {
  const { code } = useParams()
  const q = useLot(code)
  const navigate = useNavigate()
  if (q.isPending) return <div className="space-y-4"><Skeleton className="h-10 w-80" /><Skeleton className="h-32 w-full rounded-xl" /><Skeleton className="h-72 w-full rounded-xl" /></div>
  if (q.isError) {
    const missing = (q.error as { status?: number }).status === 404
    return (
      <div className="mx-auto max-w-lg py-20 text-center">
        <h1 className="text-xl font-semibold">{missing ? `'${code}' lot이 없습니다` : 'lot 정보를 불러오지 못했습니다'}</h1>
        <p className="mt-2 text-sm text-muted-foreground">{missing ? '코드를 다시 확인하세요. 셀 코드(CELL-…)는 셀 추적에서 찾을 수 있습니다.' : '서버 연결을 확인한 뒤 다시 시도하세요.'}</p>
        <Link to="/lots" className="mt-6 inline-flex h-9 items-center rounded-lg border px-4 text-sm">Lot 조회로</Link>
      </div>
    )
  }
  const lot = q.data
  const current = lot.runs.find(r => r.runState === 'A' || r.runState === 'R')
  const statusTone = lot.closedAt ? 'idle' : current ? 'ok' : lot.holds.some(h => h.status === 'active') ? 'warn' : 'idle'
  const statusLabel = lot.closedAt ? '완료' : current ? '작업 중' : lot.holds.some(h => h.status === 'active') ? 'Hold' : '대기'
  const totalNg = lot.runs.reduce((s, r) => s + (r.qtyNg ?? 0), 0)
  return (
    <>
      <button type="button" onClick={() => navigate(-1)} className="mb-3 inline-flex items-center gap-1 text-sm text-muted-foreground hover:text-foreground"><ArrowLeft className="size-4" />뒤로</button>
      <PageHeader
        title={lot.lotCode}
        description={<>{lot.kind === 'tray' ? '트레이 lot' : `${lot.kind} lot`} · 공장 {factoryTime(lot.openedAt)}에 생성{lot.closedAt ? ` · ${factoryTime(lot.closedAt)}에 완료` : ''}</>}
        actions={<StatusPill tone={statusTone} className="h-7 px-3 text-sm">{statusLabel}</StatusPill>}
      />
      <div className="grid grid-cols-3 gap-4 max-lg:grid-cols-1">
        <div className="rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)] px-5 py-4">
          <div className="flex items-center gap-2 text-xs text-muted-foreground"><MapPin className="size-3.5" />지금 위치</div>
          <div className="mt-2 text-lg font-semibold">{current ? <>설비 <span className="font-mono">{current.equipment}</span></> : lot.closedAt ? '라인 밖' : locationText(lot.location, lot.locationKind)}</div>
          <div className="mt-1 text-sm text-muted-foreground">{lot.currentOpCode ? `${lot.currentOpCode} ${opName(lot.currentOpCode)}` : '–'}{current && ` · ${duration(lot.asOf - current.trackInAt)}째`}{current && lot.location && <> · {locationText(lot.location, lot.locationKind)}</>}</div>
        </div>
        <div className="rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)] px-5 py-4">
          <div className="flex items-center gap-2 text-xs text-muted-foreground"><Package className="size-3.5" />수량</div>
          <div className="mt-2 text-lg font-semibold tabular-nums">{num(lot.qty)} <span className="text-sm font-normal text-muted-foreground">/ 처음 {num(lot.initialQty)}</span></div>
          <div className="mt-1 text-sm text-muted-foreground">{lot.carrier ? `트레이 ${lot.carrier}` : '운반구 없음'} · 지나온 공정에서 NG {num(totalNg)}</div>
        </div>
        <div className="rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)] px-5 py-4">
          <div className="text-xs text-muted-foreground">Hold</div>
          {lot.holds.length === 0 ? <div className="mt-2 text-lg font-semibold">없음</div> : lot.holds.map((h, i) => (
            <div key={i} className="mt-2 flex items-center gap-2 text-sm"><StatusPill tone={h.status === 'active' ? 'warn' : 'idle'}>{h.status === 'active' ? '걸림' : '해제'}</StatusPill><span className="font-mono">{h.reason}</span><span className="text-muted-foreground">{factoryTime(h.placedAt)}</span></div>
          ))}
        </div>
      </div>
      <h2 className="mt-8 mb-3 text-sm font-semibold">경로</h2>
      <Route lot={lot} />
      <h2 className="mt-8 mb-3 text-sm font-semibold">공정 실행 기록 <span className="font-normal text-muted-foreground">{lot.runs.length}건</span></h2>
      <div className="overflow-hidden rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]">
        <Table>
          <TableHeader><TableRow><TableHead>공정</TableHead><TableHead>설비</TableHead><TableHead>상태</TableHead><TableHead>투입</TableHead><TableHead>완료</TableHead><TableHead className="text-right">걸린 시간</TableHead><TableHead className="text-right">양품 / 투입</TableHead><TableHead className="text-right">NG</TableHead></TableRow></TableHeader>
          <TableBody>
            {lot.runs.map((r, i) => {
              const st = RUN_STATE[r.runState] ?? { label: r.runState, tone: 'idle' as const }
              return (
                <TableRow key={i}>
                  <TableCell><OpLabel opCode={r.opCode} /></TableCell>
                  <TableCell>{r.equipment ? <EquipmentCode code={r.equipment} /> : <span className="text-muted-foreground">–</span>}</TableCell>
                  <TableCell><StatusPill tone={st.tone}>{st.label}</StatusPill></TableCell>
                  <TableCell className="font-mono text-[13px] tabular-nums">{factoryTime(r.trackInAt)}</TableCell>
                  <TableCell className="font-mono text-[13px] tabular-nums">{r.trackOutAt ? factoryTime(r.trackOutAt) : '–'}</TableCell>
                  <TableCell className="text-right text-muted-foreground tabular-nums">{duration((r.trackOutAt ?? lot.asOf) - r.trackInAt)}</TableCell>
                  <TableCell className="text-right tabular-nums">{r.qtyGood ?? '–'} / {r.qtyIn}</TableCell>
                  <TableCell className={cn('text-right tabular-nums', (r.qtyNg ?? 0) > 0 && 'font-medium text-crit')}>{r.qtyNg ?? '–'}</TableCell>
                </TableRow>
              )
            })}
          </TableBody>
        </Table>
      </div>
    </>
  )
}
