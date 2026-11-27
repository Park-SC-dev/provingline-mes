import { Link } from 'react-router'
import { Box, Workflow } from 'lucide-react'
import { opName } from '@/lib/format'
import { cn } from '@/lib/utils'

// Small buttons beside a code that open the same thing on another screen: a machine in the 3D factory, an operation on the line overview
// (its sheet open). They sit inside clickable rows, so a press here does not also open the row.
const stop = (e: React.MouseEvent) => e.stopPropagation()
const base = 'inline-grid size-6 shrink-0 place-items-center rounded-md border bg-surface text-muted-foreground transition-colors hover:border-primary/40 hover:text-primary focus-visible:ring-3 focus-visible:ring-ring/30 focus-visible:outline-none'

/** "3D 공장에서 보기" for one machine (/factory-3d?eq=CODE). */
export function EquipmentJump({ code, className, onGo }: { code: string; className?: string; onGo?: () => void }) {
  return (
    <Link to={`/factory-3d?eq=${encodeURIComponent(code)}`} onClick={e => { stop(e); onGo?.() }} data-testid="jump-3d" data-equipment={code}
      aria-label={`${code} 3D 공장에서 보기`} title="3D 공장에서 보기" className={cn(base, className)}>
      <Box className="size-3.5" aria-hidden />
    </Link>
  )
}

/** "라인 현황에서 이 공정 보기" (/?op=N opens the operation's sheet there). */
export function OpJump({ opCode, className }: { opCode: string; className?: string }) {
  const op = Number(opCode.slice(1))
  if (!Number.isInteger(op) || op <= 0) return null
  return (
    <Link to={`/?op=${op}`} onClick={stop} data-testid="jump-op" data-op={opCode}
      aria-label={`${opCode} ${opName(opCode)} 공정 현황 보기`} title="라인 현황에서 이 공정 보기" className={cn(base, className)}>
      <Workflow className="size-3.5" aria-hidden />
    </Link>
  )
}

/** A machine code with its 3D button. */
export function EquipmentCode({ code }: { code: string }) {
  return <span className="inline-flex items-center gap-1.5"><span className="font-mono text-[13px]">{code}</span><EquipmentJump code={code} /></span>
}

/** An operation code and name with its line-overview button. */
export function OpLabel({ opCode }: { opCode: string }) {
  return (
    <span className="inline-flex items-center gap-1.5">
      <span><span className="font-mono text-xs text-muted-foreground">{opCode}</span> {opName(opCode)}</span>
      <OpJump opCode={opCode} />
    </span>
  )
}
