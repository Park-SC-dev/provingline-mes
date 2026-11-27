import { cn } from '@/lib/utils'
import type { Tone } from '@/lib/format'

const DOT: Record<Tone, string> = {
  ok: 'bg-ok', warn: 'bg-warn', crit: 'bg-crit', info: 'bg-info', idle: 'bg-muted-foreground/40',
}
const PILL: Record<Tone, string> = {
  ok: 'bg-ok-soft text-ok', warn: 'bg-warn-soft text-[oklch(0.45_0.1_65)]', crit: 'bg-crit-soft text-crit', info: 'bg-info-soft text-info', idle: 'bg-muted text-muted-foreground',
}

/** A status is never colour alone: the pill always carries the word, and stop states get a square instead of a dot. */
export function StatusDot({ tone, className }: { tone: Tone; className?: string }) {
  return <span aria-hidden className={cn('inline-block size-2 shrink-0 transition-[border-radius,background-color] duration-200', tone === 'crit' ? 'rounded-[2px]' : 'rounded-full', DOT[tone], className)} />
}

export function StatusPill({ tone, children, className }: { tone: Tone; children: React.ReactNode; className?: string }) {
  return (
    <span className={cn('inline-flex h-6 items-center gap-1.5 rounded-md px-2 text-xs font-medium whitespace-nowrap transition-colors duration-200', PILL[tone], className)}>
      <StatusDot tone={tone} />
      {children}
    </span>
  )
}
