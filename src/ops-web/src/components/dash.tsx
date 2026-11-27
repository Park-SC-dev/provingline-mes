import { Area, AreaChart, Bar, BarChart, Cell, Pie, PieChart, ResponsiveContainer } from 'recharts'
import { ArrowDownRight, ArrowUpRight, type LucideIcon } from 'lucide-react'
import { cn } from '@/lib/utils'

/** A dashboard card: a quiet title bar and a white body, the "card in card" look of the reference dashboards. */
export function Panel({ title, icon: Icon, actions, children, className, bodyClassName }: {
  title: string; icon?: LucideIcon; actions?: React.ReactNode; children: React.ReactNode; className?: string; bodyClassName?: string
}) {
  return (
    <section className={cn('flex min-w-0 flex-col rounded-2xl border bg-muted/50 p-1.5', className)}>
      <header className="flex h-10 items-center gap-2 px-3">
        {Icon && <Icon className="size-4 text-muted-foreground" aria-hidden />}
        <h2 className="text-sm font-semibold">{title}</h2>
        <div className="ml-auto flex items-center gap-1.5">{actions}</div>
      </header>
      <div className={cn('min-h-0 flex-1 rounded-xl border bg-surface shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]', bodyClassName)}>{children}</div>
    </section>
  )
}

/** Change against the previous window. Up is good unless `upIsBad`. */
export function Delta({ now, before, upIsBad = false, unit = '%' }: { now: number; before: number; upIsBad?: boolean; unit?: '%' | 'pt' }) {
  if (!before) return null
  const diff = unit === 'pt' ? now - before : ((now - before) / before) * 100
  const up = diff >= 0
  const good = up !== upIsBad
  const Icon = up ? ArrowUpRight : ArrowDownRight
  return (
    <span className={cn('inline-flex items-center gap-0.5 text-xs font-medium tabular-nums', good ? 'text-ok' : 'text-crit')}>
      <Icon className="size-3.5" />{Math.abs(diff).toFixed(unit === 'pt' ? 2 : 1)}{unit === 'pt' ? '%p' : '%'}
    </span>
  )
}

export function Kpi({ label, icon: Icon, value, unit, foot, chart }: {
  label: string; icon: LucideIcon; value: string; unit?: string; foot?: React.ReactNode; chart?: React.ReactNode
}) {
  return (
    <Panel title={label} icon={Icon}>
      <div className="flex items-end justify-between gap-3 px-4 pt-4 pb-3.5">
        <div className="min-w-0">
          <div className="flex items-baseline gap-1">
            <span className="text-[28px] leading-none font-semibold tracking-tight tabular-nums">{value}</span>
            {unit && <span className="text-sm text-muted-foreground">{unit}</span>}
          </div>
          <div className="mt-2 flex items-center gap-1.5 text-xs whitespace-nowrap text-muted-foreground">{foot}</div>
        </div>
        <div className="h-12 w-24 shrink-0">{chart}</div>
      </div>
    </Panel>
  )
}

export function Spark({ data, color, area = true }: { data: number[]; color: string; area?: boolean }) {
  const points = data.map((v, i) => ({ i, v }))
  const id = `sp${color.replace(/[^a-z0-9]/gi, '')}`
  return (
    <ResponsiveContainer width="100%" height="100%">
      <AreaChart data={points} margin={{ top: 2, bottom: 2, left: 0, right: 0 }}>
        <defs><linearGradient id={id} x1="0" y1="0" x2="0" y2="1"><stop offset="0%" stopColor={color} stopOpacity={area ? 0.25 : 0} /><stop offset="100%" stopColor={color} stopOpacity={0} /></linearGradient></defs>
        <Area dataKey="v" type="monotone" stroke={color} strokeWidth={1.75} fill={`url(#${id})`} isAnimationActive={false} />
      </AreaChart>
    </ResponsiveContainer>
  )
}

export function MiniBars({ data, colors }: { data: number[]; colors?: string[] }) {
  return (
    <ResponsiveContainer width="100%" height="100%">
      <BarChart data={data.map((v, i) => ({ i, v }))} margin={{ top: 2, bottom: 0, left: 0, right: 0 }} barCategoryGap={3}>
        <Bar dataKey="v" radius={[3, 3, 0, 0]} isAnimationActive={false}>
          {data.map((_, i) => <Cell key={i} fill={colors?.[i] ?? 'var(--primary)'} />)}
        </Bar>
      </BarChart>
    </ResponsiveContainer>
  )
}

export function MiniDonut({ parts }: { parts: { value: number; color: string }[] }) {
  return (
    <ResponsiveContainer width="100%" height="100%">
      <PieChart>
        <Pie data={parts} dataKey="value" innerRadius="62%" outerRadius="100%" startAngle={90} endAngle={-270} stroke="none" isAnimationActive={false}>
          {parts.map((p, i) => <Cell key={i} fill={p.color} />)}
        </Pie>
      </PieChart>
    </ResponsiveContainer>
  )
}
