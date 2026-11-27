import { useState } from 'react'
import { useNavigate } from 'react-router'
import { Search } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import { Button } from '@/components/ui/button'
import { useOverview } from '@/lib/api'

export default function LotSearchPage() {
  const [code, setCode] = useState('')
  const [error, setError] = useState<string | null>(null)
  const navigate = useNavigate()
  const overview = useOverview()
  const go = () => {
    const c = code.trim().toUpperCase()
    if (!c) { setError('lot 코드를 넣으세요.'); return }
    navigate(`/lots/${encodeURIComponent(c)}`)
  }
  const busiest = overview.data?.ops.filter(o => o.waiting > 0).sort((a, b) => b.waiting - a.waiting).slice(0, 3) ?? []
  return (
    <>
      <PageHeader title="Lot 조회" />
      <form onSubmit={e => { e.preventDefault(); go() }} className="flex max-w-xl gap-2">
        <div className="relative flex-1">
          <Search className="pointer-events-none absolute top-1/2 left-3 size-4 -translate-y-1/2 text-muted-foreground" />
          <input autoFocus value={code} onChange={e => { setCode(e.target.value); setError(null) }} placeholder="LOT-T-01494-005902" aria-invalid={!!error}
            className="h-10 w-full rounded-lg border bg-surface pr-3 pl-9 font-mono text-sm outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/30 aria-invalid:border-crit" />
        </div>
        <Button type="submit" className="h-10 px-5">조회</Button>
      </form>
      {error && <p className="mt-2 text-sm text-crit">{error}</p>}
      {busiest.length > 0 && (
        <p className="mt-6 text-sm text-muted-foreground">
          대기 lot이 많은 공정: {busiest.map((o, i) => <span key={o.opId}>{i > 0 && ', '}<a className="text-primary hover:underline" href={`/?op=${o.opId}`}>{o.opCode} ({o.waiting})</a></span>)}.
        </p>
      )}
    </>
  )
}
