import { Link } from 'react-router'
import { useState } from 'react'
import { Button } from '@/components/ui/button'
import { factoryDay } from '@/lib/format'

type Brief = { model: string; asOf: number; asOfText?: string; text: string; evidence: unknown }
export type BriefTopic = 'quality' | 'cause' | 'handover' | 'rejects' | 'warehouse' | 'equipment'

const COPY: Record<BriefTopic, { ask: string; sends: string }> = {
  quality: { ask: 'Gemini에 셀 조사 요청', sends: '셀 측정값과 이력' },
  cause: { ask: 'Gemini에 순위 설명 요청', sends: '위 비교표의 건수' },
  handover: { ask: 'Gemini로 교대 요약 작성', sends: '설비 상태와 경보' },
  rejects: { ask: 'AI 설명 · 어느 설비부터 볼까요', sends: '위 거부 표의 건수와 정비·금형 상태' },
  warehouse: { ask: 'AI 설명 · 어느 자재부터 볼까요', sends: '위 원자재 남은 일수와 입고 예정' },
  equipment: { ask: 'AI 설명 · 무엇부터 확인할까요', sends: '위 설비의 상태 이력, 알람, 거부와 Hold 건수' },
}

/** The OnCall path of a topic: a cell for quality and cause, a machine for equipment, nothing for the others. */
function briefPath(topic: BriefTopic, cell?: string, code?: string) {
  if (topic === 'quality' || topic === 'cause') return `${topic}?cell=${encodeURIComponent(cell ?? '')}`
  if (topic === 'equipment') return `equipment?code=${encodeURIComponent(code ?? '')}`
  return topic
}

/** One read-only Gemini explanation of MES records (OnCall POST /api/oncall/brief/{topic}). The answer is a live AI draft; the numbers on the screen stay MES's. */
export function OperationsBrief({ cell, code, topic = cell ? 'quality' : 'handover', bare = false }: { cell?: string; code?: string; topic?: BriefTopic; bare?: boolean }) {
  const [reply, setReply] = useState<Brief | null>(null)
  const [error, setError] = useState('')
  const [offline, setOffline] = useState(false)
  const [busy, setBusy] = useState(false)
  async function generate() {
    setBusy(true)
    setError('')
    setOffline(false)
    setReply(null)
    try {
      const response = await fetch('/api/oncall/brief/' + briefPath(topic, cell, code), { method: 'POST' })
      const body = await response.json()
      if (response.status === 503) setOffline(true)
      if (!response.ok) throw new Error(body.error || '운영 도우미 요청에 실패했습니다.')
      setReply(body)
    } catch (e) {
      setError(e instanceof Error && !(e instanceof SyntaxError) ? e.message : '운영 도우미 서버에 연결할 수 없습니다.')
    } finally {
      setBusy(false)
    }
  }
  const copy = COPY[topic]
  return <section data-testid={`brief-${topic}`} className={bare ? 'px-5 py-4' : 'mb-4 rounded-xl border bg-surface p-4'}>
    {!bare && <Link className="mb-2 block text-sm underline" to="/settings/gemini">Gemini 연결 설정</Link>}
    <Button type="button" disabled={busy} onClick={generate}>{busy ? '응답 기다리는 중…' : copy.ask}</Button>
    <p className="mt-2 text-xs text-muted-foreground">{copy.sends}를 Google에 보냅니다 · Gemini는 계산하지 않고 설명만 합니다</p>
    {offline && <p role="alert" data-testid="brief-offline" className="mt-2 text-sm">Gemini 미연결 · 키가 등록되지 않았습니다. <Link className="underline" to="/settings/gemini">Gemini 연결 설정</Link>에서 키를 등록하세요. 위 MES 표와 숫자는 Gemini 없이도 그대로 씁니다.</p>}
    {error && !offline && <p role="alert" className="mt-2">{error}</p>}
    {reply && <div aria-live="polite"><p className="mt-3 text-sm"><span className="font-medium">실시간 AI 답변</span> · {reply.model} · {reply.asOfText ?? factoryDay(reply.asOf)} 기준</p>
      <p className="my-2 whitespace-pre-wrap">{reply.text}</p>
      {topic !== 'handover' && <p className="mb-2 text-xs text-muted-foreground">AI 초안 · 숫자는 MES 기준, 보류·정지·폐기는 사람이 정합니다</p>}
      <details><summary>설명에 사용한 MES 기록</summary>
        <pre className="max-h-72 overflow-auto text-xs">{JSON.stringify(reply.evidence, null, 2)}</pre></details></div>}
  </section>
}
