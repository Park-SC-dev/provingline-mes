import { useState } from 'react'
import { PageHeader } from '@/components/app-shell'
import { SqlNote } from '@/components/sql-note'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { useAsOf, useOverview } from '@/lib/api'
import { factoryTime, num, opName } from '@/lib/format'

/** "86400" (seconds) or "24:00" (hours:minutes since factory second 0). */
function parse(text: string): number | null {
  const t = text.trim()
  if (/^\d+$/.test(t)) return Number(t)
  const m = /^(\d+):([0-5]\d)$/.exec(t)
  return m ? Number(m[1]) * 3600 + Number(m[2]) * 60 : null
}

export default function AsOfPage() {
  const overview = useOverview()
  const [text, setText] = useState('')
  const [t, setT] = useState<number | null>(null)
  const [error, setError] = useState<string | null>(null)
  const q = useAsOf(t)
  const base = t ?? overview.data?.asOf ?? 0
  const jump = (s: number) => { const v = Math.max(0, s); setT(v); setText(factoryTime(v)); setError(null) }
  const submit = () => { const v = parse(text); if (v === null) { setError('시:분(예: 24:00) 또는 초(예: 86400)로 넣으세요.'); return } jump(v) }
  return (
    <>
      <PageHeader title="과거 시점" description="규격을 고쳐도 옛 규격은 남습니다." />
      <form onSubmit={e => { e.preventDefault(); submit() }} className="mb-2 flex flex-wrap items-center gap-2">
        <span className="text-sm text-muted-foreground">공장 시각</span>
        <input value={text} onChange={e => { setText(e.target.value); setError(null) }} placeholder="455:30" aria-invalid={!!error} aria-label="공장 시각"
          className="h-9 w-32 rounded-lg border bg-surface px-3 font-mono text-sm outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/30 aria-invalid:border-crit" />
        <Button type="submit">조회</Button>
        <Button type="button" variant="outline" onClick={() => jump(base - 86_400)}>하루 전</Button>
        <Button type="button" variant="outline" onClick={() => jump(base - 3_600)}>1시간 전</Button>
        <Button type="button" variant="outline" onClick={() => jump(base + 3_600)}>1시간 뒤</Button>
      </form>
      {error && <p className="text-sm text-crit">{error}</p>}
      {!q.data ? <p className="mt-8 text-sm text-muted-foreground">지금은 공장 {overview.data ? factoryTime(overview.data.asOf) : '–'}입니다.</p> : (
        <div className="mt-6 space-y-5">
          {q.data.t > q.data.recordedUpTo && <div role="status" className="rounded-lg border border-warn/40 bg-warn-soft px-4 py-2.5 text-sm">기록은 공장 {factoryTime(q.data.recordedUpTo)}까지 있습니다. 요청한 {factoryTime(q.data.t)}는 그 뒤라서 기록이 없는 구간을 포함합니다.</div>}
          <div className="grid grid-cols-2 gap-5 max-lg:grid-cols-1">
            <section className="overflow-hidden rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]">
              <header className="border-b px-5 py-3.5 text-sm font-semibold">공장 {factoryTime(q.data.t)}에 진행 중이던 일</header>
              {q.data.wip.length === 0 ? <p className="px-5 py-6 text-sm text-muted-foreground">그 시각에 진행 중이던 실행이 없습니다.</p> : (
                <Table>
                  <TableHeader><TableRow><TableHead>공정</TableHead><TableHead className="text-right">실행</TableHead><TableHead className="text-right">수량</TableHead></TableRow></TableHeader>
                  <TableBody>{q.data.wip.map(w => <TableRow key={w.opCode}><TableCell><span className="font-mono text-xs text-muted-foreground">{w.opCode}</span> {opName(w.opCode)}</TableCell><TableCell className="text-right tabular-nums">{num(w.runs)}</TableCell><TableCell className="text-right tabular-nums">{num(w.qty)}</TableCell></TableRow>)}</TableBody>
                </Table>
              )}
              <SqlNote sql={q.data.wipSql} />
            </section>
            <section className="overflow-hidden rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]">
              <header className="border-b px-5 py-3.5 text-sm font-semibold">그때 유효했던 규격</header>
              <Table>
                <TableHeader><TableRow><TableHead>공정</TableHead><TableHead>항목</TableHead><TableHead className="text-right">하한</TableHead><TableHead className="text-right">상한</TableHead></TableRow></TableHeader>
                <TableBody>{q.data.specs.map((s, i) => <TableRow key={i}><TableCell><span className="font-mono text-xs text-muted-foreground">{s.opCode}</span> {opName(s.opCode)}</TableCell><TableCell className="font-mono text-[12.5px]">{s.characteristic}</TableCell><TableCell className="text-right font-mono tabular-nums">{s.lsl ?? '–'}</TableCell><TableCell className="text-right font-mono tabular-nums">{s.usl ?? '–'}</TableCell></TableRow>)}</TableBody>
              </Table>
              <SqlNote sql={q.data.specSql} />
            </section>
          </div>
        </div>
      )}
    </>
  )
}
