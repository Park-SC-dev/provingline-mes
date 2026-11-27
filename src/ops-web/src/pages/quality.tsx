import { useState } from 'react'
import { CircleCheck, CircleHelp, OctagonAlert } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import { RowsTable } from '@/components/rows-table'
import { SqlNote } from '@/components/sql-note'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/components/ui/sheet'
import { Skeleton } from '@/components/ui/skeleton'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { StatusPill } from '@/components/tone'
import { useInvariantRows, useInvariants } from '@/lib/api'
import { factoryTime } from '@/lib/format'

const ENFORCED: Record<string, string> = { constraint: 'DB 제약', trigger: 'DB 트리거', watch: '주기 점검', check: '주기 점검' }
const wall = (iso: string | null) => (iso ? new Date(iso).toLocaleTimeString('ko-KR', { hour12: false }) : '–')

export default function QualityPage() {
  const q = useInvariants()
  const [open, setOpen] = useState<string | null>(null)
  const rows = useInvariantRows(open)
  if (!q.data) return <><PageHeader title="불변식 점검" /><Skeleton className="h-96 w-full rounded-xl" /></>
  const b = q.data
  const stopped = b.watch.intervalSeconds > 0 && b.watch.lastSuccessWall !== null && Date.now() - new Date(b.watch.lastSuccessWall).getTime() > b.watch.intervalSeconds * 3_000
  const unknown = b.rows.filter(r => r.violations === null).length
  const bad = b.rows.filter(r => (r.violations ?? 0) > 0).length
  const healthy = bad === 0 && unknown === 0 && !stopped
  return (
    <>
      <PageHeader title="불변식 점검" />
      <div className={`mb-6 flex items-center gap-4 rounded-xl border px-5 py-4 ${healthy ? 'bg-surface' : 'border-crit/40 bg-crit-soft/50'}`}>
        {healthy ? <CircleCheck className="size-7 text-ok" /> : bad ? <OctagonAlert className="size-7 text-crit" /> : <CircleHelp className="size-7 text-warn" />}
        <div>
          <div className="text-base font-semibold">{healthy ? `불변식 ${b.rows.length}개 모두 지켜지고 있습니다` : bad ? `${bad}개 규칙이 깨졌습니다` : '검사하지 못한 규칙이 있습니다'}</div>
          <div className="text-sm text-muted-foreground">마지막 성공 점검 {wall(b.watch.lastSuccessWall)} · {b.watch.intervalSeconds ? `${Math.round(b.watch.intervalSeconds / 60)}분마다` : '자동 점검 꺼짐'} · 공장 {factoryTime(b.factoryAsOf)} 기준{stopped && ' · 점검이 멈춰 있어 값이 오래됐습니다'}</div>
        </div>
      </div>
      <div className="overflow-hidden rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]">
        <Table>
          <TableHeader><TableRow><TableHead className="w-24">번호</TableHead><TableHead>지켜야 할 규칙</TableHead><TableHead>지키는 방법</TableHead><TableHead>결과</TableHead><TableHead className="text-right">검사 시간</TableHead><TableHead className="text-right">점검 시각</TableHead></TableRow></TableHeader>
          <TableBody>
            {b.rows.map(r => (
              <TableRow key={r.invariantId}>
                <TableCell className="font-mono text-[13px] text-muted-foreground">{r.invariantId}</TableCell>
                <TableCell className="font-medium">{r.nameKo}</TableCell>
                <TableCell className="text-muted-foreground">{ENFORCED[r.enforcedBy] ?? r.enforcedBy} · {r.cadence}</TableCell>
                <TableCell>
                  {r.violations === null ? <StatusPill tone="warn">검사 못 함</StatusPill>
                    : r.violations > 0 ? <button type="button" onClick={() => setOpen(r.invariantId)} className="rounded-md focus-visible:ring-3 focus-visible:ring-ring/40 focus-visible:outline-none"><StatusPill tone="crit" className="hover:brightness-95">위반 {r.violations}건 · 보기</StatusPill></button>
                    : <StatusPill tone="ok">지켜짐</StatusPill>}
                </TableCell>
                <TableCell className="text-right text-muted-foreground tabular-nums">{r.elapsedMs !== null ? `${r.elapsedMs} ms` : '–'}</TableCell>
                <TableCell className="text-right font-mono text-[13px] text-muted-foreground tabular-nums">{wall(r.checkedWall)}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </div>
      <Sheet open={open !== null} onOpenChange={o => { if (!o) setOpen(null) }}>
        <SheetContent className="w-full gap-0 p-0 data-[side=right]:w-full data-[side=right]:sm:max-w-[760px]">
          <SheetHeader className="border-b px-6 py-4"><SheetTitle>{open} 위반 행</SheetTitle><SheetDescription>원인을 고친 뒤 다음 점검에서 0이 되는지 확인하세요.</SheetDescription></SheetHeader>
          {rows.data ? <><RowsTable answer={rows.data} /><SqlNote sql={rows.data.sql} title="검사 SQL" /></> : <div className="p-6"><Skeleton className="h-40 w-full" /></div>}
        </SheetContent>
      </Sheet>
    </>
  )
}
