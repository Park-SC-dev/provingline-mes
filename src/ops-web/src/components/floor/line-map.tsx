import { cn } from '@/lib/utils'
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip'
import type { FloorAlert, FloorOp } from '@/lib/api'
import { duration, num, opName, ZONES, ZONE_TONE } from '@/lib/format'

/**
 * The line as four zone tracks, each operation a stop: its lot count, a bar split into running / waiting / held, and one mark per machine.
 * Red when a machine there is stopped, amber when its queue is long. Everything else is in the tooltip, so the map stays a picture.
 */
export function LineMap({ ops, alerts, asOf, selected, onSelect }: {
  ops: FloorOp[]; alerts: FloorAlert[]; asOf: number; selected: number | null; onSelect: (op: number) => void
}) {
  const queued = new Set(alerts.filter(a => a.kind === 'queue').map(a => a.opId))
  return (
    <div className="divide-y">
      {ZONES.map(z => (
        <section key={z.id} aria-label={`${z.name} 구역`} className="flex items-stretch gap-3 px-4 py-3.5">
          <div className="flex w-[68px] shrink-0 items-center gap-1.5">
            <span className="size-2 rounded-full" style={{ background: ZONE_TONE[z.id] }} />
            <span className="text-[13px] font-semibold whitespace-nowrap">{z.name}</span>
          </div>
          <div className="relative flex min-w-0 flex-1 gap-1 overflow-x-auto">
            <div aria-hidden className="pointer-events-none absolute top-1/2 right-4 left-4 h-px" style={{ background: `color-mix(in oklch, ${ZONE_TONE[z.id]} 40%, transparent)` }} />
            {ops.filter(o => o.zone === z.id).map(o => (
              <Stop key={o.opId} op={o} asOf={asOf} queued={queued.has(o.opId)} selected={selected === o.opId} onSelect={onSelect} />
            ))}
          </div>
        </section>
      ))}
    </div>
  )
}

function Stop({ op, asOf, queued, selected, onSelect }: { op: FloorOp; asOf: number; queued: boolean; selected: boolean; onSelect: (op: number) => void }) {
  const stopped = op.equipmentStopped > 0
  const idle = Math.max(0, op.equipment - op.equipmentRunning - op.equipmentStopped)
  const total = Math.max(1, op.running + op.waiting + op.held)
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <button
          type="button"
          data-testid="stop"
          data-op={op.opCode}
          onClick={() => onSelect(op.opId)}
          aria-pressed={selected}
          aria-label={`${op.opCode} ${opName(op.opCode)}, lot ${op.lots}개${stopped ? ', 설비 멈춤' : ''}${queued ? ', 대기 줄 김' : ''}`}
          className={cn(
            'relative z-10 flex min-w-[60px] max-w-[150px] flex-1 basis-0 flex-col rounded-xl border bg-surface px-2 py-2 text-left transition-[border-color,box-shadow,transform] duration-150',
            'hover:-translate-y-px hover:shadow-[0_6px_16px_-8px_oklch(0.3_0.03_255/0.3)] focus-visible:ring-3 focus-visible:ring-ring/40 focus-visible:outline-none',
            stopped && 'border-crit/50 bg-crit-soft/50',
            !stopped && queued && 'border-warn/60 bg-warn-soft/50',
            selected && 'border-primary ring-2 ring-primary/25',
          )}
        >
          <span className="flex items-center justify-between font-mono text-[10.5px] text-muted-foreground">
            {op.opCode}
            {(stopped || queued) && <span className={cn('size-1.5 rounded-full', stopped ? 'bg-crit' : 'bg-warn')} />}
          </span>
          <span className="mt-0.5 truncate text-xs font-medium">{opName(op.opCode)}</span>
          <span data-testid={`lots-${op.opCode}`} className={cn('mt-1 text-lg leading-none font-semibold tabular-nums', op.lots === 0 && 'text-muted-foreground/40')}>{num(op.lots)}</span>
          <span className="mt-1.5 flex h-1 overflow-hidden rounded-full bg-muted" aria-hidden>
            {op.lots > 0 && <>
              <span className="bg-primary/80" style={{ width: `${(op.running / total) * 100}%` }} />
              <span className={queued ? 'bg-warn' : 'bg-muted-foreground/30'} style={{ width: `${(op.waiting / total) * 100}%` }} />
              <span className="bg-crit" style={{ width: `${(op.held / total) * 100}%` }} />
            </>}
          </span>
          <span className="mt-1.5 flex flex-wrap gap-[2px]" aria-hidden>
            {Array.from({ length: Math.min(op.equipmentRunning, 16) }, (_, i) => <span key={`r${i}`} className="size-[5px] rounded-full bg-ok" />)}
            {Array.from({ length: op.equipmentStopped }, (_, i) => <span key={`s${i}`} className="size-[5px] rounded-[1px] bg-crit" />)}
            {Array.from({ length: Math.min(idle, 16) }, (_, i) => <span key={`i${i}`} className="size-[5px] rounded-full bg-muted-foreground/25" />)}
          </span>
        </button>
      </TooltipTrigger>
      <TooltipContent side="bottom" className="text-xs">
        <div className="font-semibold">{op.opCode} {opName(op.opCode)}</div>
        <div className="mt-1 grid grid-cols-[auto_auto] gap-x-3 gap-y-0.5 tabular-nums">
          <span className="opacity-70">작업 중</span><span>{num(op.running)} lot</span>
          <span className="opacity-70">대기</span><span>{num(op.waiting)} lot{op.oldestWaitSince ? ` · 최장 ${duration(asOf - op.oldestWaitSince)}` : ''}</span>
          {op.held > 0 && <><span className="opacity-70">Hold</span><span>{num(op.held)} lot</span></>}
          <span className="opacity-70">설비</span><span>가동 {op.equipmentRunning} · 대기 {idle}{op.equipmentStopped ? ` · 멈춤 ${op.equipmentStopped}` : ''}</span>
          <span className="opacity-70">셀</span><span>{num(op.cells)}</span>
        </div>
      </TooltipContent>
    </Tooltip>
  )
}
