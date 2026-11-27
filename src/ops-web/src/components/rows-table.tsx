import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import type { RowsAnswer } from '@/lib/api'

const cell = (v: unknown) => (v === null || v === undefined ? '–' : typeof v === 'object' ? JSON.stringify(v) : String(v))

/** Rows of a query whose columns are only known at run time (violations of an invariant). */
export function RowsTable({ answer }: { answer: RowsAnswer }) {
  if (answer.rows.length === 0) return <p className="px-5 py-6 text-sm text-muted-foreground">해당하는 행이 없습니다.</p>
  return (
    <div className="overflow-auto">
      <Table>
        <TableHeader><TableRow>{answer.columns.map(c => <TableHead key={c} className="font-mono text-xs">{c}</TableHead>)}</TableRow></TableHeader>
        <TableBody>
          {answer.rows.map((r, i) => <TableRow key={i}>{r.map((v, j) => <TableCell key={j} className="font-mono text-[12.5px]">{cell(v)}</TableCell>)}</TableRow>)}
        </TableBody>
      </Table>
      {answer.truncated && <p className="border-t px-4 py-2 text-xs text-muted-foreground">앞의 200행만 보여 줍니다.</p>}
    </div>
  )
}
