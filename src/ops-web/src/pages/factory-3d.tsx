import { useEffect, useRef, useState } from 'react'
import { useSearchParams } from 'react-router'
import { Info } from 'lucide-react'
import { DutyCard } from '@/components/oncall/duty-tag'
import { StatusDot } from '@/components/tone'
import { dutyFor, useDuty, useEquipment, useLiveEquipment, useOverview } from '@/lib/api'
import { num } from '@/lib/format'

// The model names a few machines differently from MES: the unit number is left off (COAT-A for COAT-A1) or the
// model uses the machine's common name. Exact code first, then this table, then the prefix rule.
// Tanks (no pole in MES), cranes and DEG-4 have no counterpart in the model and stay unlinked.
const ALIAS: Record<string, string> = {
  'PRESS-C': 'CAL-C1', 'PRESS-A': 'CAL-A1', 'VDRY-1': 'VD-1', 'VDRY-2': 'VD-2', 'PACK-1': 'PKG-1', 'PACK-2': 'PKG-2',
  'RACK-P13': 'AGE-PRE', 'HT-CHAMBER': 'AGE-HT', 'RACK-RT': 'AGE-RT', 'STOCKER-W1': 'WH-1',
}

/**
 * The 3D line embedded as its own page. Its beacons follow the live
 * equipment states from MES; ?op=12 or ?eq=FILL-1 opens that operation or machine.
 * Moving trays, cranes and forklifts are display motion, not MES records; the note says so.
 * The on-duty person (spec D11) floats over the selected machine and every stopped one, and the selected machine's card sits beside the scene.
 */
export default function Factory3DPage() {
  const frame = useRef<HTMLIFrameElement>(null)
  const [ready, setReady] = useState(false)
  const [known, setKnown] = useState<Set<string>>(new Set())
  const [params] = useSearchParams()
  const live = useLiveEquipment()
  const overview = useOverview()
  const board = useDuty()
  // The machine picked in the scene (its model id, null when cleared); undefined until the scene says, so ?eq= stands meanwhile.
  const [picked, setPicked] = useState<string | null | undefined>(undefined)

  useEffect(() => {
    const onMessage = (ev: MessageEvent) => {
      if (ev.origin !== location.origin) return
      if (ev.data?.type === 'pl-selected') setPicked(ev.data.code ?? null)
      if (ev.data?.type !== 'pl-ready') return
      setKnown(new Set(ev.data.equipment as string[]))
      setReady(true)
    }
    addEventListener('message', onMessage)
    return () => removeEventListener('message', onMessage)
  }, [])

  const post = (msg: object) => frame.current?.contentWindow?.postMessage(msg, location.origin)

  const states = (() => {
    const byCode = new Map((live.data?.equipment ?? []).map(e => [e.code, e]))
    const out = new Map<string, (typeof live.data & {})['equipment'][number]>()
    for (const id of known) {
      const exact = byCode.get(id) ?? (ALIAS[id] ? byCode.get(ALIAS[id]) : undefined)
      const prefixed = exact ? undefined : [...byCode.values()].filter(e => e.code.startsWith(id) && /^\d+$/.test(e.code.slice(id.length)))
      const hit = exact ?? (prefixed && prefixed.length === 1 ? prefixed[0] : undefined)
      if (hit) out.set(id, hit)
    }
    return out
  })()

  useEffect(() => {
    if (!ready || !live.data) return
    post({ type: 'pl-status', equipment: Object.fromEntries([...states].map(([id, e]) => [id, e.status])) })
  }, [ready, live.data, known])

  useEffect(() => {
    if (!ready) return
    const eq = params.get('eq'), op = Number(params.get('op'))
    // ?eq= takes the MES code; find the model's name for it (exact, the alias table, or the code without its unit number).
    const modelId = eq && (known.has(eq) ? eq : Object.keys(ALIAS).find(k => ALIAS[k] === eq) ?? [...known].find(id => eq.startsWith(id) && /^\d+$/.test(eq.slice(id.length))))
    if (modelId) post({ type: 'pl-equipment', code: modelId })
    else if (op) post({ type: 'pl-op', op })
  }, [ready, params, known])

  // The selected machine by its MES code: the one picked in the scene, or ?eq= (also a machine the model does not have) before any pick.
  const selectedCode = picked === undefined ? params.get('eq') : picked === null ? null : states.get(picked)?.code ?? null
  const selected = useEquipment(selectedCode)
  const selectedOp = selected.data?.code === selectedCode ? selected.data : undefined
  const downs = (overview.data?.alerts ?? []).filter(a => a.kind === 'equipment_down')

  useEffect(() => {
    if (!ready || !board.data) return
    const modelOf = new Map([...states].map(([id, e]) => [e.code, id]))
    const tags: Record<string, { name: string; substitute: boolean }> = {}
    const add = (code: string, opCode: string | undefined) => {
      const id = modelOf.get(code), d = dutyFor(board.data, code, opCode)
      if (id && d) tags[id] = { name: d.name, substitute: d.substitute }
    }
    for (const a of downs) add(a.subject, a.opCode)
    if (selectedCode && selectedOp) add(selectedCode, selectedOp.opCode)
    post({ type: 'pl-duty', tags })
  }, [ready, board.data, overview.data, live.data, known, selectedCode, selectedOp?.opCode])

  const shown = [...states.values()]
  const stopped = shown.filter(e => e.status === 'unscheduled_down' || e.status === 'scheduled_down')
  const running = shown.filter(e => e.status === 'productive')

  return (
    <div className="-mx-6 -my-6 flex h-[calc(100dvh-3.5rem)] flex-col">
      <div className="flex flex-wrap items-center gap-x-5 gap-y-2 border-b bg-surface px-6 py-3 text-sm">
        <h1 className="text-base font-semibold">3D 공장</h1>
        <span className="inline-flex items-center gap-1.5 text-muted-foreground"><StatusDot tone="ok" />가동 {num(running.length)}</span>
        <span className="inline-flex items-center gap-1.5 text-muted-foreground"><StatusDot tone="crit" />멈춤 {num(stopped.length)}{stopped.length > 0 && <span className="font-mono text-xs text-crit">{stopped.map(e => e.code).join(', ')}</span>}</span>
        <span className="text-muted-foreground">경광등이 MES 설비 상태를 따릅니다 ({ready ? `${num(shown.length)}대 연결` : '불러오는 중'})</span>
        <span className="ml-auto inline-flex items-center gap-1.5 text-xs text-muted-foreground"><Info className="size-3.5" />트레이·크레인·지게차 움직임은 연출(MES 기록 아님)</span>
      </div>
      <div className="relative min-h-0 flex-1">
        <iframe ref={frame} src="/factory3d/index.html" title="ProvingLine 3D 공장" className="size-full border-0 bg-[#e9edf0]" />
        {selectedCode && board.data && selectedOp && (
          <aside data-testid="duty-panel" aria-label="선택한 설비의 근무자" className="absolute top-16 left-3 w-64 rounded-xl border bg-surface p-3.5 shadow-lg">
            <DutyCard equipmentCode={selectedCode} duty={dutyFor(board.data, selectedCode, selectedOp.opCode)} board={board.data}
              breakdown={downs.some(a => a.subject === selectedCode && a.severity === 'critical')} />
          </aside>
        )}
      </div>
    </div>
  )
}
