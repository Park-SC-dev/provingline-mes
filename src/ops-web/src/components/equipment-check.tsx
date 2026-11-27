import { OperationsBrief } from '@/components/operations-brief'
import { SqlNote } from '@/components/sql-note'
import { StatusPill } from '@/components/tone'
import { Skeleton } from '@/components/ui/skeleton'
import { useEquipmentCheck } from '@/lib/api'
import { duration, equipmentStatus, factoryDay, num } from '@/lib/format'
import { cn } from '@/lib/utils'

/** "무엇부터 확인할까요?" for one machine: the records MES gathered (always shown, no AI), then the optional Gemini checking order. */
export function EquipmentCheckSection({ code }: { code: string }) {
  const q = useEquipmentCheck(code)
  const e = q.data
  const hours = e ? e.windowSeconds / 3600 : 72
  return (
    <section data-testid="equipment-check" data-equipment={code} className="overflow-hidden rounded-xl border bg-surface">
      <header className="flex flex-wrap items-baseline gap-x-3 gap-y-1 border-b px-4 py-3">
        <h3 className="text-sm font-semibold"><span className="font-mono">{code}</span> 무엇부터 확인할까요?</h3>
      </header>
      {q.isPending && <div className="space-y-2 p-4"><Skeleton className="h-12 w-full" /><Skeleton className="h-20 w-full" /></div>}
      {q.isError && <p role="alert" className="px-4 py-4 text-sm text-muted-foreground">설비 기록을 불러오지 못했습니다. 서버 연결을 확인하세요.</p>}
      {e && <>
        <div className="space-y-3 px-4 py-3">
          <p data-testid="equipment-check-summary" className="rounded-lg bg-muted px-3 py-2 text-sm leading-relaxed">{e.summary}</p>
          <dl className="grid grid-cols-3 gap-2 text-center max-sm:grid-cols-2">
            {([
              ['지금 상태 지속', duration(e.stateSeconds)],
              [`${hours}시간 고장 정지`, `${num(e.downCount)}번 · ${duration(e.downSeconds)}`],
              ['열린 알람', `${num(e.openAlarms)}건`],
              [`${hours}시간 거부`, `${num(e.rejectsInWindow)}건`],
              ['걸린 Hold', `${num(e.activeHolds)}건`],
              ['다음 정비', e.nextPmDueAt === null ? '예정 없음' : e.pmOverdue ? `${duration(e.asOf - e.nextPmDueAt)} 지남` : `${duration(e.nextPmDueAt - e.asOf)} 뒤`],
            ] as const).map(([k, v]) => (
              <div key={k} className="rounded-lg border px-2 py-2">
                <dt className="text-[11px] text-muted-foreground">{k}</dt>
                <dd className="mt-0.5 text-sm font-semibold tabular-nums">{v}</dd>
              </div>
            ))}
          </dl>
          {e.alarms.length > 0 && (
            <div>
              <p className="mb-1 text-xs font-medium">알람 (열린 것부터)</p>
              <ul className="divide-y rounded-lg border text-[13px]">
                {e.alarms.slice(0, 5).map(a => (
                  <li key={`${a.code}-${a.raisedAt}`} className="flex flex-wrap items-center gap-x-3 gap-y-0.5 px-3 py-1.5">
                    <span className="font-mono text-xs">{a.code}</span><span>{a.labelKo}</span>
                    <span className="text-xs text-muted-foreground tabular-nums">{factoryDay(a.raisedAt)}</span>
                    {a.withStop && <span className="text-xs text-warn">지금 상태와 함께 올라옴</span>}
                    <span className={cn('ml-auto text-xs', a.clearedAt === null ? 'font-medium text-crit' : 'text-muted-foreground')}>{a.clearedAt === null ? '열림' : `해제 ${factoryDay(a.clearedAt)}`}</span>
                  </li>
                ))}
              </ul>
            </div>
          )}
          <div>
            <p className="mb-1 text-xs font-medium">상태 이력 (최근 것부터)</p>
            <ul className="divide-y rounded-lg border text-[13px]">
              {e.states.slice(0, 6).map(s => {
                const st = equipmentStatus(s.status)
                return (
                  <li key={s.from} className="flex items-center gap-3 px-3 py-1.5">
                    <StatusPill tone={st.tone}>{st.label}</StatusPill>
                    <span className="text-xs text-muted-foreground tabular-nums">{factoryDay(s.from)} ~ {s.to === null ? '지금' : factoryDay(s.to)}</span>
                    <span className="ml-auto tabular-nums">{duration(s.seconds)}</span>
                  </li>
                )
              })}
            </ul>
          </div>
        </div>
        <div className="border-t"><OperationsBrief topic="equipment" code={e.code} bare /></div>
        <SqlNote sql={e.sql} testId="sql-equipment-check" />
      </>}
    </section>
  )
}
