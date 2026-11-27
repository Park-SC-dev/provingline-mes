import { Sparkles } from 'lucide-react'
import { wallTime } from '@/components/oncall'
import { useLlmUsage } from '@/lib/api'

/**
 * How much the AI was used today: every request OnCall sent to Gemini, by purpose. The fixed sentences (greeting, hold lines, the call
 * summary) are not requests, so they are not counted. Hidden while OnCall does not answer.
 */
export function LlmUsageCard() {
  const q = useLlmUsage()
  if (!q.data) return null
  const u = q.data
  const today = u.answerRequests + u.translationRequests
  return (
    <section data-testid="llm-usage" aria-label="오늘 AI 사용량" className="mb-5 rounded-2xl border bg-surface px-5 py-4">
      <div className="flex flex-wrap items-center gap-x-6 gap-y-3">
        <div className="flex items-center gap-2.5">
          <span className="grid size-8 place-items-center rounded-lg bg-primary/10 text-primary"><Sparkles className="size-4" aria-hidden /></span>
          <div>
            <div className="text-xs text-muted-foreground">오늘 Gemini 요청</div>
            <div className="text-xl leading-tight font-semibold tabular-nums">{today.toLocaleString('ko-KR')}<span className="ml-0.5 text-sm font-normal text-muted-foreground">건</span></div>
          </div>
        </div>
        <dl className="flex flex-wrap gap-x-6 gap-y-2 text-[13px]">
          <div><dt className="text-xs text-muted-foreground">통화 답변</dt><dd className="font-medium tabular-nums">{u.answerRequests.toLocaleString('ko-KR')}건</dd></div>
          <div><dt className="text-xs text-muted-foreground">기록 번역</dt><dd className="font-medium tabular-nums">{u.translationRequests.toLocaleString('ko-KR')}건</dd></div>
          <div><dt className="text-xs text-muted-foreground">실패·시간 초과</dt><dd className={u.failures ? 'font-medium text-crit tabular-nums' : 'font-medium tabular-nums'}>{u.failures.toLocaleString('ko-KR')}건</dd></div>
          <div><dt className="text-xs text-muted-foreground">지금까지</dt><dd className="font-medium tabular-nums">{u.allDaysRequests.toLocaleString('ko-KR')}건</dd></div>
        </dl>
        <div className="ml-auto text-right text-xs text-muted-foreground">
          <div className="font-mono">{u.model}</div>
          <div>{u.lastWall ? `마지막 요청 ${wallTime(u.lastWall)}` : '아직 요청 없음'}</div>
        </div>
      </div>
      <p className="mt-3 text-xs text-muted-foreground">답변 1개는 보통 요청 2건 · 정해진 문장은 Gemini를 부르지 않습니다</p>
    </section>
  )
}
