import { Link } from 'react-router'
import { useEffect, useRef, useState } from 'react'
import { Button } from '@/components/ui/button'
import { factoryDay } from '@/lib/format'

const lines = [
  'COAT-A1 정지 안내 · 과거 시연에서 녹음한 첫 인사입니다.',
  '네, 코바치 벤체입니다. 기계 앞에 대기 중인 생산 묶음은 몇 개인가요?',
  '알겠습니다. 지금 출발해서 10분 뒤에 도착하겠습니다.',
]

type Reply = { model: string; text: string }
type Draft = { model: string; asOf: number; asOfText?: string; text: string; label: string }

/** After both turns: "통화 기록 초안" (OnCall POST /api/oncall/recorded-call/summary). Gemini drafts the on-call log; nothing is stored, the person copies it. */
function LogDraft({ replies }: { replies: Reply[] }) {
  const [draft, setDraft] = useState<Draft | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [offline, setOffline] = useState(false)
  const [copied, setCopied] = useState(false)
  async function make() {
    setBusy(true); setError(''); setOffline(false); setDraft(null); setCopied(false)
    try {
      const r = await fetch('/api/oncall/recorded-call/summary', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ replies: replies.map(x => x.text) }) })
      const body = await r.json()
      if (r.status === 503) setOffline(true)
      if (!r.ok) throw new Error(body.error || '기록 초안 요청에 실패했습니다.')
      setDraft(body)
    } catch (e) {
      setError(e instanceof Error && !(e instanceof SyntaxError) ? e.message : '운영 도우미 서버에 연결할 수 없습니다.')
    } finally { setBusy(false) }
  }
  async function copy() {
    if (!draft) return
    try { await navigator.clipboard.writeText(draft.text); setCopied(true) } catch { setError('복사하지 못했습니다. 글을 직접 선택해 복사하세요.') }
  }
  return <div data-testid="call-log-draft" className="rounded-lg border p-3">
    <Button type="button" variant="outline" disabled={busy} onClick={make}>{busy ? '응답 기다리는 중…' : '통화 기록 초안'}</Button>
    <p className="mt-2 text-xs text-muted-foreground">녹음·AI 답변·MES 기록을 Google에 보내 초안을 받습니다 · 저장하지 않습니다</p>
    {offline && <p role="alert" className="mt-2 text-sm">Gemini 미연결 · 키가 등록되지 않았습니다. <Link className="underline" to="/settings/gemini">Gemini 연결 설정</Link>에서 키를 등록하세요.</p>}
    {error && !offline && <p role="alert" className="mt-2 text-sm">{error}</p>}
    {draft && <div aria-live="polite">
      <p className="mt-3 text-sm"><span className="font-medium">실시간 AI 답변</span> · {draft.model} · {draft.asOfText ?? factoryDay(draft.asOf)} 기준</p>
      <p data-testid="call-log-label" className="mt-1 text-xs font-medium text-muted-foreground">{draft.label}</p>
      <p data-testid="call-log-text" className="my-2 whitespace-pre-wrap">{draft.text}</p>
      <div className="flex items-center gap-3"><Button type="button" size="sm" variant="outline" onClick={copy}>기록 초안 복사</Button>{copied && <span role="status" className="text-xs text-muted-foreground">복사했습니다. 당직 기록에는 담당자가 확인한 뒤 저장하세요.</span>}</div>
    </div>}
  </div>
}

export function RecordedCall() {
  const [turn, setTurn] = useState(0)
  const [phase, setPhase] = useState<'ready' | 'playing' | 'waiting' | 'done'>('ready')
  const [history, setHistory] = useState<Reply[]>([])
  const [caption, setCaption] = useState('')
  const [error, setError] = useState('')
  const session = useRef<AbortController | null>(null)
  const player = useRef<HTMLAudioElement | null>(null)
  const speaking = useRef(false)

  function stop() {
    session.current?.abort()
    session.current = null
    if (player.current) {
      player.current.onended = null
      player.current.onerror = null
      player.current.pause()
    }
    if (speaking.current) window.speechSynthesis?.cancel()
    speaking.current = false
  }
  useEffect(() => () => stop(), [])

  async function play(line: number, signal: AbortSignal) {
    if (signal.aborted) return
    setCaption(lines[line])
    setPhase('playing')
    const audio = new Audio('/api/oncall/recorded-call/' + line + '/audio')
    player.current = audio
    audio.onerror = () => {
      if (!signal.aborted) { setError('녹음을 재생할 수 없습니다. 다시 시도하세요.'); setPhase('ready') }
    }
    audio.onended = async () => {
      if (signal.aborted) return
      if (line === 0) { await play(1, signal); return }
      setPhase('waiting')
      try {
        const r = await fetch('/api/oncall/recorded-call/' + line + '/reply', { method: 'POST', signal })
        const body = await r.json()
        if (!r.ok) throw new Error(body.error || '응답 요청 실패')
        if (signal.aborted) return
        setHistory(prev => [...prev, { model: body.model, text: body.text }])
        setTurn(line)
        setPhase(line === 2 ? 'done' : 'ready')
      } catch (e) {
        if (!signal.aborted) { setError(e instanceof Error ? e.message : '응답 요청 실패'); setPhase('ready') }
      }
    }
    try { await audio.play() } catch { if (!signal.aborted) { setError('녹음 재생이 중단됐습니다. 다시 시도하세요.'); setPhase('ready') } }
  }

  function advance() {
    stop()
    setError('')
    const controller = new AbortController()
    session.current = controller
    void play(turn === 0 && !error ? 0 : turn + 1, controller.signal)
  }
  function reset() {
    stop(); setPhase('ready'); setTurn(0); setHistory([]); setCaption(''); setError('')
  }
  function read(text: string) {
    const voice = window.speechSynthesis?.getVoices().find(v => v.localService && v.lang.startsWith('ko'))
    if (!voice) { setError('이 기기에 한국어 낭독 음성이 없습니다. 화면에서 답변을 읽을 수 있습니다.'); return }
    window.speechSynthesis.cancel()
    const utterance = new SpeechSynthesisUtterance(text)
    utterance.voice = voice
    speaking.current = true
    window.speechSynthesis.speak(utterance)
  }

  return <section className="mb-5 max-w-3xl space-y-3 rounded-xl border bg-surface p-5">
    <Link className="mb-2 block text-sm underline" to="/settings/gemini">Gemini 연결 설정</Link>
    <h2 className="font-semibold">녹음으로 받는 당직 전화</h2>
    <p className="text-sm text-muted-foreground">헝가리어 녹음을 재생하고, 발화마다 MES 기록과 함께 Gemini에 보냅니다.</p>
    <div className="flex gap-2">{phase === 'ready' && <Button onClick={advance}>{turn === 0 ? error ? '첫 질문 다시 듣기' : '녹음 전화 받기' : '다음 담당자 발화 듣기'}</Button>}
      {(caption || history.length > 0) && <Button variant="outline" onClick={reset}>{phase === 'done' ? '처음으로' : '시연 종료'}</Button>}</div>
    {caption && <p aria-live="polite">녹음 자막 · {caption}</p>}
    {phase === 'waiting' && <p role="status">Gemini 응답 기다리는 중…</p>}
    {history.map((reply, i) => <div key={i} className="rounded-lg border p-3"><p className="text-xs text-muted-foreground">담당자 녹음 · {lines[i + 1]}</p><p>실시간 응답 · {reply.model} · {reply.text}</p>
      <button className="text-sm underline" onClick={() => read(reply.text)}>기기 음성으로 답변 듣기</button></div>)}
    {phase === 'done' && history.length === 2 && <LogDraft replies={history} />}
    {error && <p role="alert">{error}</p>}
  </section>
}
