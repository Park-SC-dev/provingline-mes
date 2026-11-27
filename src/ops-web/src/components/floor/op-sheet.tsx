import { Link } from 'react-router'
import { ArrowUpRight, Box } from 'lucide-react'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/components/ui/sheet'
import { Tabs, TabsContent, TabsList, TabsTrigger } from '@/components/ui/tabs'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Skeleton } from '@/components/ui/skeleton'
import { DutyTag } from '@/components/oncall/duty-tag'
import { StatusPill } from '@/components/tone'
import { useOpDetail, type FloorOpDetail } from '@/lib/api'
import { EquipmentJump } from '@/components/jump'
import { EquipmentCheckSection } from '@/components/equipment-check'
import { duration, equipmentStatus, LOT_STATUS, locationText, num, opName, ZONES } from '@/lib/format'

/** What a person needs to know about one operation, in one sentence, before any table. */
function summary(d: FloorOpDetail) {
  const stopped = d.equipment.filter(e => e.status === 'unscheduled_down' || e.status === 'scheduled_down')
  const parts: string[] = []
  if (stopped.length) {
    const s = stopped[0]
    parts.push(`${stopped.map(e => e.code).join(', ')} 설비가 ${equipmentStatus(s.status).label} 상태입니다(${duration(d.asOf - s.since)}째).`)
    // Electrode machines carry their pole in the code (COAT-A1 anode, COAT-C1 cathode): a machine of the other pole cannot take over.
    const pole = (code: string) => /-([AC])\d/.exec(code)?.[1]
    const others = d.equipment.filter(e => !stopped.includes(e))
    const usable = others.filter(e => pole(e.code) === pole(s.code))
    if (usable.length > 0) parts.push(`같은 공정의 다른 설비 ${usable.length}대는 계속 쓸 수 있습니다.`)
    else if (others.length > 0) parts.push(`같은 공정의 다른 설비 ${others.length}대는 다른 극용이라 대신 쓸 수 없습니다.`)
  }
  if (d.op.waiting > 0) {
    parts.push(`lot ${num(d.op.waiting)}개가 투입을 기다리고 있고, 가장 오래 기다린 lot은 ${d.op.oldestWaitSince ? duration(d.asOf - d.op.oldestWaitSince) : '–'}째입니다.`)
    if (d.op.equipmentRunning === d.op.equipment && d.op.equipment > 0) parts.push('설비가 모두 가동 중이라 이 공정이 지금 병목입니다.')
  }
  if (!parts.length) parts.push(d.op.lots ? `lot ${num(d.op.lots)}개가 정상적으로 진행 중입니다.` : '지금 이 공정에는 lot이 없습니다.')
  return parts.join(' ')
}

export function OpSheet({ op, onClose }: { op: number | null; onClose: () => void }) {
  const q = useOpDetail(op)
  const d = q.data && q.data.op.opId === op ? q.data : undefined
  const zone = d ? ZONES.find(z => z.id === d.op.zone) : undefined
  return (
    <Sheet open={op !== null} onOpenChange={open => { if (!open) onClose() }}>
      <SheetContent side="right" data-testid="op-sheet" className="w-full gap-0 p-0 data-[side=right]:w-full data-[side=right]:sm:max-w-[640px]">
        <SheetHeader className="border-b px-6 pt-5 pb-4">
          <div className="flex items-center gap-2 text-xs text-muted-foreground">
            <span className="font-mono">{d?.op.opCode ?? `P${String(op ?? 0).padStart(2, '0')}`}</span>
            {zone && <><span>·</span><span>{zone.name} 구역</span></>}
          </div>
          <div className="flex items-center gap-3">
            <SheetTitle className="text-xl">{d ? opName(d.op.opCode) : '불러오는 중'}</SheetTitle>
            {op !== null && <Link to={`/factory-3d?op=${op}`} className="ml-auto mr-8 inline-flex h-8 items-center gap-1.5 rounded-lg border px-3 text-xs font-medium hover:bg-muted"><Box className="size-3.5" />3D에서 보기</Link>}
          </div>
          <SheetDescription className="sr-only">공정의 설비와 lot 목록</SheetDescription>
        </SheetHeader>

        {!d ? (
          <div className="space-y-3 p-6">
            {q.isError ? <p className="text-sm text-crit">공정 정보를 불러오지 못했습니다. 서버 연결을 확인한 뒤 다시 열어 주세요.</p>
              : <><Skeleton className="h-16 w-full" /><Skeleton className="h-8 w-2/3" /><Skeleton className="h-64 w-full" /></>}
          </div>
        ) : (
          <div className="flex min-h-0 flex-1 flex-col">
            <div className="space-y-4 px-6 py-5">
              <p className="rounded-lg bg-muted/60 px-4 py-3 text-sm leading-relaxed">{summary(d)}</p>
              <dl className="grid grid-cols-4 gap-2 text-center">
                {[
                  ['작업 중', d.op.running], ['대기', d.op.waiting], ['Hold', d.op.held], ['셀', d.op.cells],
                ].map(([k, v]) => (
                  <div key={k} className="rounded-lg border px-2 py-2.5">
                    <dt className="text-xs text-muted-foreground">{k}</dt>
                    <dd className="mt-0.5 text-lg font-semibold tabular-nums">{num(v as number)}</dd>
                  </div>
                ))}
              </dl>
            </div>
            <Tabs defaultValue={d.op.equipmentStopped > 0 ? 'equipment' : 'lots'} className="flex min-h-0 flex-1 flex-col px-6 pb-6">
              <TabsList>
                <TabsTrigger value="equipment">설비 {d.equipment.length}</TabsTrigger>
                <TabsTrigger value="lots">Lot {num(d.op.lots)}</TabsTrigger>
              </TabsList>
              <TabsContent value="equipment" className="mt-3 min-h-0 overflow-auto rounded-lg border">
                {d.equipment.some(e => e.status === 'unscheduled_down' || e.status === 'scheduled_down') && (
                  <div className="space-y-3 border-b bg-muted/30 p-3">
                    {d.equipment.filter(e => e.status === 'unscheduled_down' || e.status === 'scheduled_down').slice(0, 2).map(e => <EquipmentCheckSection key={e.code} code={e.code} />)}
                  </div>
                )}
                <Table>
                  <TableHeader><TableRow><TableHead>설비</TableHead><TableHead>상태</TableHead><TableHead>지속</TableHead><TableHead>작업 중인 lot</TableHead><TableHead>근무자</TableHead></TableRow></TableHeader>
                  <TableBody>
                    {d.equipment.map(e => {
                      const st = equipmentStatus(e.status)
                      return (
                        <TableRow key={e.code}>
                          <TableCell className="font-mono text-[13px]"><span className="inline-flex items-center gap-1.5">{e.code}<EquipmentJump code={e.code} /></span>{e.pole && <span className="ml-1.5 font-sans text-xs text-muted-foreground">{e.pole === 'C' ? '양극' : '음극'}</span>}</TableCell>
                          <TableCell><StatusPill tone={st.tone}>{st.label}</StatusPill>{e.commStatus !== 'online' && <span className="ml-2 text-xs text-crit">통신 끊김</span>}</TableCell>
                          <TableCell className="text-muted-foreground tabular-nums">{duration(d.asOf - e.since)}</TableCell>
                          <TableCell>{e.currentLot ? <Link className="font-mono text-[13px] text-primary hover:underline" to={`/lots/${e.currentLot}`}>{e.currentLot}</Link> : <span className="text-muted-foreground">–</span>}</TableCell>
                          <TableCell><DutyTag equipmentCode={e.code} opCode={d.op.opCode} breakdown={e.status === 'unscheduled_down'} /></TableCell>
                        </TableRow>
                      )
                    })}
                  </TableBody>
                </Table>
              </TabsContent>
              <TabsContent value="lots" className="mt-3 min-h-0 overflow-auto rounded-lg border">
                {d.lots.length === 0 ? <p className="p-6 text-center text-sm text-muted-foreground">이 공정에 있는 lot이 없습니다.</p> : (
                  <Table>
                    <TableHeader className="sticky top-0 bg-surface"><TableRow><TableHead>Lot</TableHead><TableHead>상태</TableHead><TableHead>지금 위치</TableHead><TableHead className="text-right">경과</TableHead></TableRow></TableHeader>
                    <TableBody>
                      {d.lots.map(l => {
                        const st = LOT_STATUS[l.status]
                        return (
                          <TableRow key={l.lotCode} data-testid="lot-row" data-lot={l.lotCode} className="group">
                            <TableCell>
                              <Link to={`/lots/${l.lotCode}`} className="inline-flex items-center gap-1 font-mono text-[13px] text-primary hover:underline">{l.lotCode}<ArrowUpRight className="size-3 opacity-0 group-hover:opacity-100" /></Link>
                              <div className="text-xs text-muted-foreground">{l.carrier ? `트레이 ${l.carrier} · ` : ''}{l.qty}셀</div>
                            </TableCell>
                            <TableCell>
                              <StatusPill tone={st.tone}>{st.label}</StatusPill>
                              {l.lastReject && <div className="mt-1 font-mono text-[11px] text-warn">거부 {l.lastReject}</div>}
                            </TableCell>
                            <TableCell className="text-[13px]">{l.equipment ? <>설비 <span className="font-mono">{l.equipment}</span></> : locationText(l.location, l.locationKind)}</TableCell>
                            <TableCell className="text-right text-muted-foreground tabular-nums">{duration(d.asOf - l.since)}</TableCell>
                          </TableRow>
                        )
                      })}
                    </TableBody>
                  </Table>
                )}
                {d.lotsTruncated && <p className="border-t px-4 py-2 text-xs text-muted-foreground">앞의 300개만 보여 줍니다. 오래 기다린 순서입니다.</p>}
              </TabsContent>
            </Tabs>
          </div>
        )}
      </SheetContent>
    </Sheet>
  )
}
