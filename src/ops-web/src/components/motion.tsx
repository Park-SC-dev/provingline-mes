import { useLayoutEffect, useRef, useState } from 'react'
import { cn } from '@/lib/utils'

// Small motion helpers for the live on-call lists; the CSS is in index.css (.roll, .enter-clip, [data-enter]).

/**
 * A word that changes in place: the old word slides up and out, the new one rises in, and the box eases to the new width so what follows
 * moves with it. Under reduced motion it simply changes.
 */
export function RollText({ children, className }: { children: string; className?: string }) {
  const [view, setView] = useState({ now: children, prev: null as string | null, key: 0 })
  if (view.now !== children) setView({ now: children, prev: view.now, key: view.key + 1 })
  const now = useRef<HTMLSpanElement>(null)
  const [width, setWidth] = useState<number | undefined>(undefined)
  useLayoutEffect(() => { if (now.current) setWidth(now.current.getBoundingClientRect().width) }, [view.now])
  return (
    <span className={cn('roll', className)} style={{ width }}>
      {view.prev !== null && (
        <span key={`out-${view.key}`} aria-hidden className="roll-out" onAnimationEnd={() => setView(v => ({ ...v, prev: null }))}>{view.prev}</span>
      )}
      <span key={`in-${view.key}`} ref={now} className={view.key ? 'roll-in' : undefined}>{view.now}</span>
    </span>
  )
}

/**
 * Which keys arrived after the first answer, for a list that polls: those rows open their height ([data-enter]) instead of appearing at
 * once; the first load shows as it is. A key counts as new for a second, longer than its opening.
 */
export function useArrivals<K>(keys: readonly K[] | undefined): (key: K) => boolean {
  const [seen] = useState(() => new Map<K, number>())
  const [first, setFirst] = useState(true)
  const t = performance.now()
  if (keys) {
    for (const k of keys) if (!seen.has(k)) seen.set(k, first ? -Infinity : t)
    if (first) setFirst(false)
  }
  return key => t - (seen.get(key) ?? -Infinity) < 1000
}
