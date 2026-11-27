import { useDeferredValue, useState } from 'react'
import { Search } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import { SqlNote } from '@/components/sql-note'
import { Skeleton } from '@/components/ui/skeleton'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip'
import { useDictionary } from '@/lib/api'

const SCHEMA: Record<string, string> = { wip: '재공', mdm: '기준정보', audit: '거래 장부', qual: '품질', eqp: '설비', mcs: '물류', inv: '재고', ops: '운영', ui: '화면' }

export default function DictionaryPage() {
  const [q, setQ] = useState('')
  const deferred = useDeferredValue(q.trim())
  const d = useDictionary(deferred)
  return (
    <>
      <PageHeader title="데이터 사전" />
      <div className="relative mb-4 max-w-xl">
        <Search className="pointer-events-none absolute top-1/2 left-3 size-4 -translate-y-1/2 text-muted-foreground" />
        <input value={q} onChange={e => setQ(e.target.value)} placeholder="qty, Hold, 금형, MES …" aria-label="검색어"
          className="h-10 w-full rounded-lg border bg-surface pr-3 pl-9 text-sm outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/30" />
      </div>
      {!d.data ? <Skeleton className="h-96 w-full rounded-xl" /> : (
        <section className="overflow-hidden rounded-2xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]">
          <header className="border-b px-5 py-3 text-xs text-muted-foreground">{d.data.rows.length}개 칸{d.data.truncated && ' (앞 200개만, 검색어를 좁히세요)'}</header>
          <Table className="table-fixed">
            <TableHeader><TableRow><TableHead className="w-[17%]">표</TableHead><TableHead className="w-[13%]">칸</TableHead><TableHead className="w-[10%]">형식</TableHead><TableHead className="w-[34%]">왜 있나</TableHead><TableHead className="w-[10%]">쓰는 쪽</TableHead><TableHead className="w-[16%]">보존</TableHead></TableRow></TableHeader>
            <TableBody>
              {d.data.rows.map(r => (
                <TableRow key={`${r.schema}.${r.table}.${r.column}`}>
                  <TableCell>
                    <Tooltip><TooltipTrigger asChild><span className="block cursor-help truncate font-mono text-[12.5px]"><span className="text-muted-foreground">{r.schema}.</span>{r.table}</span></TooltipTrigger>
                      <TooltipContent className="max-w-xs">{SCHEMA[r.schema] ?? r.schema} 서랍. {r.tableWhy ?? ''}</TooltipContent></Tooltip>
                  </TableCell>
                  <TableCell className="truncate font-mono text-[12.5px]">{r.column}{!r.notNull && <span className="text-muted-foreground" title="비어 있을 수 있음">?</span>}</TableCell>
                  <TableCell className="truncate font-mono text-xs text-muted-foreground">{r.dataType}</TableCell>
                  <TableCell className="text-[13px] whitespace-normal">{r.why ?? '–'}</TableCell>
                  <TableCell className="text-[13px] whitespace-normal text-muted-foreground">{r.ownerModule ?? r.writers ?? '–'}</TableCell>
                  <TableCell className="text-[12.5px] whitespace-normal text-muted-foreground">{r.retention ?? '–'}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
          <SqlNote sql={d.data.sql} />
        </section>
      )}
    </>
  )
}
