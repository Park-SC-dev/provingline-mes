import { RecordedCall } from '@/components/oncall/recorded-call'
import { useCallback, useEffect, useRef, useState } from 'react'
import { Link, useSearchParams } from 'react-router'
import { ArrowLeft, Mic, Phone, PhoneIncoming, PhoneOff } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import { Panel } from '@/components/dash'
import { RollText } from '@/components/motion'
import { DemoBand, ErrorLine, LANGUAGE, PersonSelect, outcomeText } from '@/components/oncall'
import { callAudioUrl, callFillerUrl, endCall, sendTurn, startCall, usePage, usePages, usePeople, type PageSummary } from '@/lib/api'
import { opName } from '@/lib/format'
import { cn } from '@/lib/utils'
import { TurnDetector, rms } from '@/lib/turn-detector'

const MIC_DENIED = '마이크 권한이 막혀 있습니다. 주소창의 마이크 권한을 허용한 뒤 다시 받으세요.'
const MIC_MISSING = '마이크가 연결되어 있지 않습니다. 마이크를 연결한 뒤 다시 받으세요.'
const MIC_UNSUPPORTED = '이 브라우저는 녹음을 지원하지 않습니다. 데스크톱 Chrome에서 여세요.'
const MIC_FAILED = '마이크를 켜지 못했습니다. 다른 앱이 마이크를 쓰는지 확인한 뒤 다시 받으세요.'
/** A turn needs speech-to-text, the model and text-to-speech; past this the call stops waiting and lets the person speak again. */
const TURN_TIMEOUT_MS = 75_000 // two or more LLM requests of up to 20 s each, plus speech; Ops.Console waits 120 s
const TURN_LATE = '답이 늦어 기다리지 않았습니다. 다시 말해 보세요.'
/** After the AI stops, the microphone is ignored this long: the tail of its own voice in the room is not the person. */
const ECHO_GUARD_MS = 250
/** A recording with no talk in it is thrown away and started again after this long, so it never grows through a long silence. */
const IDLE_RESTART_MS = 20_000
/** How often the microphone's loudness is read. */
const FRAME_MS = 30

/** What getUserMedia's failure means for the person, with the next step. */
function micMessage(e: unknown) {
  const name = (e as { name?: string } | null)?.name
  if (name === 'NotAllowedError' || name === 'SecurityError') return MIC_DENIED
  if (name === 'NotFoundError' || name === 'OverconstrainedError') return MIC_MISSING
  return MIC_FAILED
}

type Phase = 'answering' | 'greeting' | 'ready' | 'recording' | 'waiting' | 'speaking' | 'ended'
/** A live caption: the phone's own speech in its language (AI), or a person turn whose words arrive later as the Korean log. */
type Caption = { turnNo: number; speaker: 'ai' | 'person'; text: string | null }
type Call = { callId: number; pageId: number; language: string; person: string; greetingText: string }

const PHASE_TEXT: Record<Phase, string> = {
  answering: '전화를 받는 중', greeting: 'AI가 말하는 중', ready: '말씀하세요. 말을 마치면 자동으로 보냅니다', recording: '듣는 중. 잠깐 조용하면 보냅니다',
  waiting: '답을 찾는 중', speaking: 'AI가 말하는 중', ended: '통화가 끝났습니다',
}

/** Plays one clip and settles when it ends; a clip that cannot play settles at once so the call goes on. */
function playClip(audio: HTMLAudioElement, url: string) {
  return new Promise<void>(resolve => {
    audio.onended = () => resolve()
    audio.onerror = () => resolve()
    audio.onpause = () => { if (!audio.ended) resolve() }
    audio.src = url
    audio.play().catch(() => resolve())
  })
}

/** The phone of the chosen person (spec 6, D12): answer the ringing call, talk, hear the reply. No button: the end of the person's talk is detected (lib/turn-detector). Desktop Chrome only. */
function CallPanel({ call, stream }: { call: Call; stream: MediaStream }) {
  const [phase, setPhase] = useState<Phase>('answering')
  const [captions, setCaptions] = useState<Caption[]>([])
  const [error, setError] = useState<unknown>(null)
  const [outcome, setOutcome] = useState<string | null>(null)
  // What a screen reader says (polite): each new AI line in its own language, and how the call ended. Not "answering" or "waiting".
  const [said, setSaid] = useState<{ text: string; lang: string } | null>(null)
  const meter = useRef<HTMLSpanElement>(null)
  const phaseRef = useRef(phase)
  phaseRef.current = phase
  // Sticky once set: after the call is over (or the screen is gone) no recording is sent and nothing more plays.
  const over = useRef(false)
  // The server already knows the call is over (the reply ended it, it was refused as over, or 끊기 was sent).
  const serverDone = useRef(false)
  const ended = () => over.current
  const audio = useRef(new Audio())
  const recorder = useRef<MediaRecorder | null>(null)
  const filler = useRef(1)
  // What the next stop of the recorder means: send it as a turn (the person finished) or drop it (only noise, or a long silence).
  const sendNext = useRef(false)
  const openedAt = useRef(0)
  const readyAt = useRef(0)
  const detail = usePage(call.pageId)
  const log = detail.data?.calls.find(c => c.callId === call.callId)
  const korean = (turnNo: number) => log?.turns.find(t => t.turnNo === turnNo)?.textKo ?? null

  const finish = useCallback((o: string | null) => {
    over.current = true
    audio.current.pause()
    if (recorder.current?.state === 'recording') recorder.current.stop()
    stream.getTracks().forEach(t => t.stop()) // the microphone light goes off with the call
    setOutcome(o)
    setPhase('ended')
    setSaid({ text: `통화가 끝났습니다${o ? `. ${outcomeText(o)}` : ''}`, lang: 'ko' })
  }, [stream])

  // Leaving the screen mid-call hangs up: the recording in progress is dropped, the audio stops, and the server is told unless it already knows.
  // The check runs a tick later so StrictMode's trial unmount and remount in development does not hang up a live call.
  const mounted = useRef(false)
  useEffect(() => {
    mounted.current = true
    const player = audio.current
    const callId = call.callId
    return () => {
      mounted.current = false
      setTimeout(() => {
        if (mounted.current) return
        over.current = true
        player.pause()
        if (recorder.current?.state === 'recording') recorder.current.stop()
        stream.getTracks().forEach(t => t.stop())
        if (!serverDone.current) { serverDone.current = true; void endCall(callId).catch(() => {}) }
      }, 0)
    }
  }, [call.callId, stream])

  // The greeting, as soon as the call is answered (the answer itself happened in the parent).
  useEffect(() => {
    let cancelled = false
    void (async () => {
      setPhase('greeting')
      setSaid({ text: call.greetingText, lang: call.language })
      await playClip(audio.current, callAudioUrl(call.callId, 0))
      if (!cancelled && phaseRef.current === 'greeting') setPhase('ready')
    })()
    return () => { cancelled = true }
  }, [call.callId, call.greetingText, call.language])

  // Listening: whenever it is the person's turn a recording runs, from before the first word. The detector below decides when it ends.
  const listen = useCallback(() => {
    if (ended() || recorder.current || phaseRef.current !== 'ready') return
    const type = MediaRecorder.isTypeSupported('audio/webm;codecs=opus') ? 'audio/webm;codecs=opus' : ''
    const r = new MediaRecorder(stream, type ? { mimeType: type } : undefined)
    const chunks: Blob[] = []
    r.ondataavailable = e => { if (e.data.size) chunks.push(e.data) }
    r.onstop = async () => {
      recorder.current = null
      if (ended()) return
      const send = sendNext.current
      sendNext.current = false
      if (!send) {
        // Dropped (noise, or nothing said for a long time): listen again with a fresh recording.
        if (phaseRef.current === 'recording') setPhase('ready')
        else listen()
        return
      }
      const blob = new Blob(chunks, { type: r.mimeType || 'audio/webm' })
      if (blob.size === 0) { setPhase('ready'); return }
      setPhase('waiting')
      setError(null)
      const n = filler.current
      filler.current = (n % 3) + 1
      const fillerDone = playClip(audio.current, callFillerUrl(call.callId, n))
      try {
        const reply = await sendTurn(call.callId, blob, AbortSignal.timeout(TURN_TIMEOUT_MS))
        await fillerDone
        if (ended()) return
        setCaptions(c => [...c, { turnNo: reply.turnNo - 1, speaker: 'person', text: null }, { turnNo: reply.turnNo, speaker: 'ai', text: reply.replyText }])
        setSaid({ text: reply.replyText, lang: call.language })
        setPhase('speaking')
        if (reply.ended) serverDone.current = true
        await playClip(audio.current, callAudioUrl(call.callId, reply.turnNo))
        if (ended()) return
        if (reply.ended) finish(reply.outcome)
        else if (phaseRef.current === 'speaking') setPhase('ready')
      } catch (e) {
        if (ended()) return
        audio.current.pause()
        setError((e as Error).name === 'TimeoutError' ? new Error(TURN_LATE) : e)
        const status = (e as { status?: number }).status
        if (status === 404 || status === 409) { serverDone.current = true; finish(null) }
        else setPhase('ready')
      }
    }
    recorder.current = r
    openedAt.current = performance.now()
    r.start()
  }, [stream, call.callId, call.language, finish])

  useEffect(() => {
    if (phase !== 'ready') return
    readyAt.current = performance.now()
    listen()
  }, [phase, listen])

  // The microphone's loudness, read every FRAME_MS for the whole call: it moves the level meter and drives the turn detector.
  useEffect(() => {
    const ctx = new AudioContext()
    const analyser = ctx.createAnalyser()
    analyser.fftSize = 1024
    ctx.createMediaStreamSource(stream).connect(analyser)
    void ctx.resume()
    const frame = new Float32Array(analyser.fftSize)
    const detector = new TurnDetector()
    const stop = (send: boolean) => {
      sendNext.current = send
      if (recorder.current?.state === 'recording') recorder.current.stop()
    }
    const id = setInterval(() => {
      analyser.getFloatTimeDomainData(frame)
      const level = rms(frame)
      if (meter.current) meter.current.style.transform = `scaleX(${Math.min(1, level / 0.15)})`
      const p = phaseRef.current
      const now = performance.now()
      if ((p !== 'ready' && p !== 'recording') || !recorder.current || now - readyAt.current < ECHO_GUARD_MS) { detector.reset(); return }
      const event = detector.feed(level, now)
      if (event === 'start') setPhase('recording')
      else if (event === 'end') stop(true)
      else if (event === 'discard') stop(false)
      else if (p === 'ready' && !detector.talking && now - openedAt.current > IDLE_RESTART_MS) stop(false)
    }, FRAME_MS)
    return () => { clearInterval(id); void ctx.close() }
  }, [stream])

  const hangUp = async () => {
    if (phaseRef.current === 'ended') return
    finish(null)
    serverDone.current = true
    try { await endCall(call.callId) } catch (e) { setError(e) }
  }

  // A long call grows past the screen: keep the newest line and the microphone state in view (found recording the demo, 2026-11-18).
  const controls = useRef<HTMLDivElement>(null)
  useEffect(() => {
    const smooth = !window.matchMedia('(prefers-reduced-motion: reduce)').matches
    controls.current?.scrollIntoView({ block: 'nearest', behavior: smooth ? 'smooth' : 'auto' })
  }, [captions.length, phase])

  return (
    <Panel title={`${call.person} · ${LANGUAGE[call.language] ?? call.language}`} icon={Phone}
      actions={<Link to={`/oncall/${call.pageId}`} className="text-xs text-muted-foreground hover:text-foreground">호출 #{call.pageId} 기록</Link>}>
      <div className="space-y-4 p-4">
        <p aria-live="polite" className="sr-only" lang={said?.lang}>{said?.text}</p>
        <ol data-testid="captions">
          <CaptionLine speaker="ai" original={call.greetingText} korean={korean(0)} lang={call.language} first />
          {captions.map(c => <CaptionLine key={c.turnNo} speaker={c.speaker} original={c.text} korean={korean(c.turnNo)} lang={call.language} />)}
        </ol>
        <ErrorLine error={error} />
        <div ref={controls} className="flex scroll-mb-6 flex-wrap items-center gap-3 border-t pt-4">
          {/* No talk button: the microphone is on for the whole call, like a phone. This only shows whether it is the person's turn and how loud they are. */}
          <div data-testid="listening" data-state={phase === 'recording' ? 'talking' : phase === 'ready' ? 'listening' : 'off'}
            className={cn('inline-flex h-12 items-center gap-2.5 rounded-xl border px-4 text-sm font-semibold transition-colors',
              phase === 'recording' ? 'border-crit/40 bg-crit-soft text-crit' : phase === 'ready' ? 'border-primary/30 bg-primary/10 text-primary' : 'text-muted-foreground opacity-60')}>
            <Mic className="size-4" aria-hidden /><RollText>{phase === 'recording' ? '듣는 중' : phase === 'ready' ? '말씀하세요' : '마이크 대기'}</RollText>
            <span aria-hidden className="h-1.5 w-14 overflow-hidden rounded-full bg-foreground/10">
              <span ref={meter} className="block h-full origin-left scale-x-0 rounded-full bg-current transition-transform duration-75" />
            </span>
          </div>
          <span data-testid="call-phase" className="inline-flex items-center gap-2 text-sm text-muted-foreground">
            {phase === 'waiting' && (
              <span role="progressbar" aria-label="답을 찾는 중" className="indeterminate h-1 w-16 rounded-full bg-muted"><span className="bg-primary" /></span>
            )}
            {phase === 'ended' ? `통화가 끝났습니다${outcome ? ` · ${outcomeText(outcome)}` : ''}` : PHASE_TEXT[phase]}
          </span>
          <button type="button" data-testid="hang-up" onClick={hangUp} aria-disabled={phase === 'ended' || undefined}
            className="ml-auto inline-flex h-10 items-center gap-1.5 rounded-xl border border-crit/30 bg-crit-soft px-4 text-sm font-medium text-crit hover:bg-crit/15 aria-disabled:cursor-default aria-disabled:opacity-50 aria-disabled:hover:bg-crit-soft">
            <PhoneOff className="size-4" aria-hidden />끊기
          </button>
        </div>
      </div>
    </Panel>
  )
}

/**
 * One line of the call. It arrives by opening its height at the foot of the list (index.css); the Korean that comes later fades in where
 * it will stay. lang marks the language each piece is in, so a screen reader reads English or Hungarian in that voice.
 */
function CaptionLine({ speaker, original, korean, lang, first = false }: { speaker: 'ai' | 'person'; original: string | null; korean: string | null; lang: string; first?: boolean }) {
  const ai = speaker === 'ai'
  // A Korean call needs no second line; for a person turn the only words shown are the Korean log once it is there.
  const main = ai ? original : korean
  const sub = ai && lang !== 'ko' ? korean : null
  return (
    <li data-testid="caption" data-speaker={speaker} data-enter><div className="enter-clip"><div className={cn('flex flex-col gap-1', !first && 'pt-3', ai ? 'items-start' : 'items-end')}>
      <span className="px-1 text-[11px] text-muted-foreground">{ai ? 'AI' : '나'}</span>
      <div lang={ai ? lang : 'ko'} className={cn('max-w-[80%] rounded-2xl px-3.5 py-2 text-[14px] leading-relaxed', ai ? 'rounded-tl-md bg-muted' : 'rounded-tr-md bg-primary/10')}>
        {main ? <span key="main" className="motion-safe:animate-in motion-safe:fade-in-0 motion-safe:duration-300">{main}</span> : <span className="text-muted-foreground">{ai ? '…' : '말한 내용을 옮기는 중'}</span>}
        {sub && <p lang="ko" className="mt-1 border-t border-foreground/10 pt-1 text-[12px] text-muted-foreground motion-safe:animate-in motion-safe:fade-in-0 motion-safe:duration-300">{sub}</p>}
      </div>
    </div></div></li>
  )
}

function Ringing({ pages, onAnswer, busy }: { pages: PageSummary[]; onAnswer: (p: PageSummary) => void; busy: boolean }) {
  if (pages.length === 0)
    return <p className="p-8 text-center text-sm text-muted-foreground">지금 울리는 전화가 없습니다. 메신저 알림을 확인하지 않으면 잠시 뒤 전화가 옵니다.</p>
  return (
    <ol className="divide-y">
      {pages.map(p => (
        <li key={p.pageId} data-testid="ringing" data-page={p.pageId} className="flex items-center gap-3 px-4 py-3">
          <PhoneIncoming className="size-4 text-primary motion-safe:animate-pulse" aria-hidden />
          <span className="min-w-0 flex-1 text-[13px]"><b className="font-mono">{p.equipmentCode}</b> · {p.opCode} {opName(p.opCode)} · 호출 #{p.pageId}</span>
          <button type="button" data-testid="answer" disabled={busy} onClick={() => onAnswer(p)}
            className="inline-flex h-9 items-center gap-1.5 rounded-lg bg-ok px-4 text-sm font-semibold text-white hover:bg-ok/85 disabled:opacity-50">
            <Phone className="size-4" />받기
          </button>
        </li>
      ))}
    </ol>
  )
}

export default function CallDemoPage() {
  const [params, setParams] = useSearchParams()
  const personId = params.get('person') ? Number(params.get('person')) : null
  const people = usePeople()
  const pagesQ = usePages()
  const person = people.data?.find(p => p.personId === personId)
  const [call, setCall] = useState<Call | null>(null)
  const [stream, setStream] = useState<MediaStream | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>(null)
  const [micError, setMicError] = useState<string | null>(null)
  const ringing = (pagesQ.data ?? []).filter(p => p.status === 'calling' && person && p.currentPerson === person.name)
  const choose = (id: number | null) => setParams(p => { if (id === null) p.delete('person'); else p.set('person', String(id)); return p })

  useEffect(() => () => stream?.getTracks().forEach(t => t.stop()), [stream])

  const answer = async (p: PageSummary) => {
    setError(null)
    setMicError(null)
    if (typeof MediaRecorder === 'undefined' || !navigator.mediaDevices?.getUserMedia) { setMicError(MIC_UNSUPPORTED); return }
    setBusy(true)
    let mic: MediaStream
    try { mic = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true } }) } catch (e) { setMicError(micMessage(e)); setBusy(false); return }
    try {
      const started = await startCall(p.pageId)
      setStream(mic)
      setCall({ callId: started.callId, pageId: p.pageId, language: started.language, person: person?.name ?? '', greetingText: started.greetingText })
    } catch (e) {
      mic.getTracks().forEach(t => t.stop())
      setError(e)
    } finally { setBusy(false) }
  }

  /** Leaves the call screen for the list; the microphone is released. */
  const leave = () => {
    stream?.getTracks().forEach(t => t.stop())
    setStream(null)
    setCall(null)
  }

  return (
    <>
      <PageHeader title="통화 시연"
        actions={<Link to="/oncall" className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted"><ArrowLeft className="size-4" />호출 목록</Link>} />
      <DemoBand />
      {!call && <RecordedCall />}
      <div className="mb-4 flex flex-wrap items-center gap-3">
        <PersonSelect people={people.data} value={personId} onChange={id => { leave(); choose(id) }} label="누구의 전화" />
        {call && <button type="button" data-testid="leave-call" onClick={leave} className="text-sm text-muted-foreground hover:text-foreground">다른 전화 받기</button>}
      </div>
      <div className="max-w-3xl space-y-4">
        {micError && <p role="alert" data-testid="mic-error" className="rounded-lg border border-crit/30 bg-crit-soft px-3 py-2 text-sm text-crit">{micError}</p>}
        <ErrorLine error={error ?? (people.isError ? people.error : pagesQ.isError && !pagesQ.data ? pagesQ.error : null)} />
        {call && stream ? (
          <CallPanel key={call.callId} call={call} stream={stream} />
        ) : personId === null ? (
          <p className="rounded-xl border bg-surface p-8 text-center text-sm text-muted-foreground">담당자를 고르면 그 사람에게 온 전화가 나옵니다.</p>
        ) : (
          <Panel title="울리는 전화" icon={PhoneIncoming} bodyClassName="overflow-hidden">
            <Ringing pages={ringing} onAnswer={answer} busy={busy} />
          </Panel>
        )}
      </div>
    </>
  )
}
