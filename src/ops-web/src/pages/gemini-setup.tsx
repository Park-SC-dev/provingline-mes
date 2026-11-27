import { useEffect, useState } from 'react'
import { Link } from 'react-router'
import { PageHeader } from '@/components/app-shell'
import { Button } from '@/components/ui/button'

const endpoint = '/api/oncall/gemini-setup'
export default function GeminiSetup() {
  const [configured, setConfigured] = useState<boolean | null>(null)
  const [key, setKey] = useState('')
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  useEffect(() => {
    const controller = new AbortController()
    fetch(endpoint, { signal: controller.signal, cache: 'no-store' }).then(async r => {
      if (!r.ok) throw new Error()
      setConfigured((await r.json()).configured)
    }).catch(() => { if (!controller.signal.aborted) setMessage('연결 설정을 읽지 못했습니다. 로컬 데모의 OnCall 서버를 확인하세요.') })
    return () => controller.abort()
  }, [])
  async function connect() {
    setBusy(true)
    setMessage('')
    try {
      const r = await fetch(endpoint, { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-ProvingLine-Setup': 'local' },
        body: JSON.stringify({ key: configured ? null : key.trim() }) })
      const data = await r.json()
      if (!r.ok) throw new Error(data.error || '이 컴퓨터에서 실행한 데모로 접속하세요.')
      setConfigured(true)
      setKey('')
      setMessage('Google 모델 접근 확인 완료 · ' + data.model)
    } catch (e) { setMessage(e instanceof Error && !(e instanceof SyntaxError) ? e.message : '연결을 확인하지 못했습니다.') }
    finally { setBusy(false) }
  }
  return <><PageHeader title="Gemini 연결" />
    <form className="max-w-xl space-y-4 rounded-xl border bg-surface p-5" onSubmit={e => { e.preventDefault(); void connect() }}>
      {configured === false && <><p>1. <a className="underline" href="https://aistudio.google.com/app/apikey" target="_blank" rel="noreferrer">Google AI Studio에서 키 발급 또는 복사 ↗</a></p>
        <label className="block">2. API 키 붙여넣기<input className="mt-1 block w-full rounded border p-2" type="password" autoComplete="off"
          spellCheck={false} value={key} maxLength={512} onChange={e => setKey(e.target.value)} /></label>
        <p className="text-sm text-muted-foreground">키는 이 컴퓨터에만 저장되고, 사용량은 본인 Google 프로젝트에 집계됩니다.</p></>}
      {configured && <p>이 컴퓨터에 키가 설정되어 있습니다.</p>}
      <Button disabled={configured === null || busy || (!configured && !key.trim())}>{busy ? 'Google에 확인 중…' : configured ? '연결 확인' : '확인하고 연결'}</Button>
      <p role="status">{message}</p>
      {configured && <p className="flex gap-4"><Link className="underline" to="/">교대 요약 열기</Link><Link className="underline" to="/oncall/call">녹음 통화 열기</Link></p>}
    </form></>
}
