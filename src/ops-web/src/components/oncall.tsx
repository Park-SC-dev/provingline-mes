import { Info } from 'lucide-react'
import { RollText } from '@/components/motion'
import { StatusPill } from '@/components/tone'
import type { OnCallPerson, PageStatus } from '@/lib/api'
import type { Tone } from '@/lib/format'

/** Shown on every on-call screen (spec D4): there is no login, so anyone acts as anyone. */
export function DemoBand() {
  return (
    <div data-testid="demo-band" className="mb-5 flex items-center gap-2 rounded-xl border border-info/25 bg-info-soft px-4 py-2.5 text-sm text-info">
      <Info className="size-4 shrink-0" aria-hidden />
      시연용 화면입니다. 누구나 아무 담당자로 확인할 수 있습니다.
    </div>
  )
}

/** label for pills, short for the small marks beside an overview row. */
export const PAGE_STATUS: Record<PageStatus, { label: string; short: string; tone: Tone }> = {
  notifying: { label: '메신저 알림 중', short: '알림 중', tone: 'warn' },
  calling: { label: '전화 거는 중', short: '전화 중', tone: 'warn' },
  acknowledged: { label: '확인함', short: '확인함', tone: 'ok' },
  en_route: { label: '현장 가는 중', short: '이동 중', tone: 'ok' },
  unanswered: { label: '무응답', short: '무응답', tone: 'crit' },
  resolved: { label: '닫힘', short: '닫힘', tone: 'idle' },
}

export const pageStatus = (s: string) => PAGE_STATUS[s as PageStatus] ?? { label: s, short: s, tone: 'idle' as Tone }

/** The page's status on one pill: when it changes, the tone eases and the word rolls on the same pill (no second element). */
export function PageStatusPill({ status }: { status: string }) {
  const s = pageStatus(status)
  return <StatusPill tone={s.tone}><RollText>{s.label}</RollText></StatusPill>
}

/** A page still needs someone until the machine runs again. */
export const isOpen = (status: string) => status !== 'resolved'

export const OUTCOME: Record<string, string> = {
  acknowledged: '확인함', en_route: '현장 가는 중', declined: '거절', need_help: '도움 요청', no_answer: '응답 없음', failed: '통화 실패', resolved: '설비 재가동',
}
export const outcomeText = (o: string | null) => (o ? OUTCOME[o] ?? o : '통화 중')

export const LANGUAGE: Record<string, string> = { ko: '한국어', en: '영어', hu: '헝가리어' }

const TOOL: Record<string, string> = {
  get_equipment_status: '조회: 설비 상태', get_operation: '조회: 공정', get_waiting_lots: '조회: 대기 lot',
  get_line_alerts: '조회: 라인 알림', get_contacts: '조회: 당직자', record_response: '기록: 응답',
}

/** "get_equipment_status NOTCH-C2" → "조회: 설비 상태 NOTCH-C2". */
export function toolText(tool: string) {
  const [name, ...target] = tool.split(' ')
  return [TOOL[name] ?? name, ...target].join(' ')
}

/** Wall-clock time of the browser's day; the date too when it is not today. */
export function wallTime(iso: string) {
  const d = new Date(iso)
  const time = d.toLocaleTimeString('ko-KR', { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false })
  return d.toDateString() === new Date().toDateString() ? time : `${d.toLocaleDateString('ko-KR', { month: 'numeric', day: 'numeric' })} ${time}`
}

export function PersonSelect({ people, value, onChange, label = '담당자' }: {
  people: OnCallPerson[] | undefined; value: number | null; onChange: (id: number | null) => void; label?: string
}) {
  return (
    <label className="flex items-center gap-2 text-sm">
      <span className="text-muted-foreground">{label}</span>
      <select
        data-testid="person-select"
        value={value ?? ''}
        onChange={e => onChange(e.target.value ? Number(e.target.value) : null)}
        className="h-9 min-w-56 rounded-lg border bg-surface px-2.5 text-sm outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/30"
      >
        <option value="">고르세요</option>
        {people?.map(p => (
          <option key={p.personId} value={p.personId}>{p.name} · {p.role === 'mes_manager' ? 'MES 담당' : '설비 담당'} · {LANGUAGE[p.language] ?? p.language}</option>
        ))}
      </select>
    </label>
  )
}

/** An API failure as one Korean sentence; the server's own sentence when it sent one. */
export function ErrorLine({ error }: { error: unknown }) {
  if (!error) return null
  const message = error instanceof Error && error.message ? error.message : '요청이 실패했습니다.'
  return <p role="alert" className="rounded-lg border border-crit/30 bg-crit-soft px-3 py-2 text-sm text-crit">{message}</p>
}
