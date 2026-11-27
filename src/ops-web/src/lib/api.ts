import { keepPreviousData, useQuery } from '@tanstack/react-query'

// Shapes of Plant.Api answers (ProvingLine.Contracts, camelCase on the wire). Times are factory seconds unless named *Wall.

export type Zone = 'electrode' | 'assembly' | 'formation' | 'shipping'

export interface FloorOp {
  opId: number; opCode: string; nameKo: string; zone: Zone
  lots: number; cells: number; running: number; waiting: number; held: number
  equipment: number; equipmentRunning: number; equipmentStopped: number; oldestWaitSince: number | null
}
export interface FloorAlert { kind: 'equipment_down' | 'material_low' | 'queue' | 'held'; severity: 'critical' | 'warning'; opId: number; opCode: string; subject: string; detail: string; since: number | null }
export interface FloorKpis { trackOuts24h: number; cellsJudged24h: number; cellsNg24h: number; wipCells: number; activeHolds: number }
export interface FloorHour { hourStart: number; judged: number; ng: number; trackOuts: number }
export interface FloorWaitingLot { lotCode: string; opCode: string; qty: number; since: number; location: string | null; locationKind: string | null; lastReject: string | null }
export interface FloorOverview { asOf: number; ops: FloorOp[]; alerts: FloorAlert[]; kpis: FloorKpis; hours: FloorHour[]; previous: FloorKpis; equipmentByStatus: Record<string, number>; longestWaiting: FloorWaitingLot[] }

export interface FloorEquipment { code: string; type: string; pole: string | null; status: string; commStatus: string; since: number; currentLot: string | null; currentSince: number | null }
export interface FloorLot { lotCode: string; status: 'held' | 'running' | 'waiting'; qty: number; carrier: string | null; location: string | null; locationKind: string | null; equipment: string | null; since: number; holdReason: string | null; lastReject: string | null }
export interface FloorOpDetail { asOf: number; op: FloorOp; equipment: FloorEquipment[]; lots: FloorLot[]; lotsTruncated: boolean }
export interface FloorEquipmentDetail { asOf: number; code: string; type: string; opId: number; opCode: string; opNameKo: string; status: string; commStatus: string; since: number; currentLot: string | null; currentSince: number | null }

export interface FloorRun { opCode: string; nameKo: string; equipment: string; runState: string; trackInAt: number; trackOutAt: number | null; qtyIn: number; qtyGood: number | null; qtyNg: number | null }
export interface FloorHold { kind: string; status: string; reason: string; placedAt: number; releasedAt: number | null }
export interface FloorLotDetail {
  asOf: number; lotCode: string; kind: string; status: string; qty: number; initialQty: number; carrier: string | null; location: string | null; locationKind: string | null
  currentOpId: number | null; currentOpCode: string | null; currentOpName: string | null; openedAt: number; closedAt: number | null; runs: FloorRun[]; holds: FloorHold[]
}

/** grade: the MES grade of an OK cell at P23 (A, B, C; report item 3), on the cell-value line only; null elsewhere. */
export interface TraceMeasure { opCode: string; nameKo: string; measuredAt: number; result: string; value: number | null; characteristic: string | null; uom: string | null; lsl: number | null; usl: number | null; grade: string | null; curveUri: string | null; curveAvailable: boolean }
/** GET /api/v1/ops/curves: a P15 charge curve file, at most 2,000 points: seconds, V, A, degC. */
export interface CurvePoint { t: number; v: number; i: number; tc: number }
export interface CurveAnswer { uri: string; total: number; points: CurvePoint[] }
export interface TraceNode { depth: number; rank: number; kind: string; code: string; feedsCode: string | null; qty: number | null; bornAt: number; pole: string | null }
export interface TraceDie { coilCode: string; pole: string | null; equipmentCode: string; toolCode: string; trackInAt: number; trackOutAt: number; sheetsNotched: number; strokesAfter: number; strokeLimit: number | null; mountedAt: number | null; mountReason: string | null; firstArticleBurrUm: number | null; firstArticleAt: number | null }
export interface TrayMate { code: string; isSelf: boolean; ocv1V: number | null; ocv2V: number | null; dropMv: number | null; overMedianMv: number | null; result: string; kMvPerDay: number | null; kLimitMvPerDay: number | null }
export interface TrayView { runId: number; lotCode: string | null; measuredAt: number; judged: number; medianDropMv: number | null; uslMv: number | null; fixedRule: boolean; thresholdMv: number | null; fixedMv: number; minCells: number; mates: TrayMate[] }
export interface TraceAnswer { cell: string; asOf: number; measures: TraceMeasure[]; chain: TraceNode[]; dies: TraceDie[]; tray: TrayView | null; statements: { title: string; sql: string }[] }
/** GET /api/v1/ops/trace/compare (Contracts Ops.cs CauseCompare): MES counts of the cells judged at the same operation in the window, with and without each factor. */
export interface CauseFactor { rank: number; kind: 'equipment' | 'tool' | 'coil' | 'batch' | 'material'; scope: string; label: string; value: string; lotCode: string | null; checked: number; ng: number; restChecked: number; restNg: number; ratio: number | null; status: 'stands_out' | 'explained' | 'normal' | 'too_few'; sameAs: string[]; explainedBy: string[] | null; without: CauseCount | null }
export interface CauseCount { checked: number; ng: number }
export interface CausePair { equipmentLabel: string; equipmentValue: string; materialLabel: string; materialValue: string; both: CauseCount; equipmentOnly: CauseCount; materialOnly: CauseCount; neither: CauseCount; inseparable: boolean }
export interface CauseCompare {
  cell: string; opCode: string | null; judgedAt: number | null; windowFrom: number | null; windowTo: number | null; windowHalfSeconds: number; checked: number; ng: number
  minChecked: number; minNg: number; minRatio: number; samePercent: number; factors: CauseFactor[]; pairs: CausePair[]; summary: string; asOf: number; sql: string
}
export interface NgCellList { cells: { cell: string; opCode: string; nameKo: string; measuredAt: number; value: number | null; reasonCode: string | null }[]; asOf: number; sql: string }

/** One stored summary (qual.run_measurements) on the SPC chart: its run, lot, equipment, factory time, value and MES result. */
export interface SpcPoint { runId: number; lotCode: string; equipmentCode: string; measuredAt: number; value: number; result: string }
/** centerLine/ucl/lcl: mean ± 3σ of the first 25 points ever stored (null below 25); lsl/usl: the spec row valid at the newest point. */
export interface SpcAnswer { characteristic: string; op: number; uom: string | null; points: SpcPoint[]; centerLine: number | null; ucl: number | null; lcl: number | null; lsl: number | null; usl: number | null; baselinePoints: number; asOf: number; sql: string }
export interface InvariantRow { invariantId: string; nameKo: string; enforcedBy: string; cadence: string; violations: number | null; elapsedMs: number | null; checkedWall: string | null }
export interface InvariantBoard { rows: InvariantRow[]; watch: { intervalSeconds: number; lastSuccessWall: string | null; lastAttemptWall: string | null; lastError: string | null }; now: string; factoryAsOf: number }
export interface RowsAnswer { title: string; sql: string; columns: string[]; rows: unknown[][]; truncated: boolean; asOf: number }
export interface DictionaryRow { schema: string; table: string; columnNo: number; column: string; dataType: string; notNull: boolean; why: string | null; tableWhy: string | null; ownerModule: string | null; writers: string | null; retention: string | null }
export interface DictionaryAnswer { rows: DictionaryRow[]; truncated: boolean; sql: string }
export interface AsOfAnswer { t: number; recordedUpTo: number; wip: { opCode: string; runs: number; qty: number }[]; specs: { opCode: string; characteristic: string; lsl: number | null; usl: number | null }[]; wipSql: string; specSql: string }

export interface EquipmentLive { code: string; status: string; commStatus: string; sinceAt: number; lastSeq: number }
export interface LiveSnapshot { equipment: EquipmentLive[]; at: string }

export interface Health { service: string; buildHash: string; status: string }

/** A failure the screen explains in words. Status 0 means the API did not answer at all. */
export class ApiError extends Error {
  readonly status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

/** The sentence of a failed answer: text/plain as it is, a JSON-encoded string (Results.NotFound("…")) unwrapped, anything else replaced. */
async function failure(res: Response): Promise<ApiError> {
  let text = (await res.text()).trim()
  if (text.startsWith('"')) {
    try { text = String(JSON.parse(text)) } catch { /* not JSON after all: keep the text */ }
  }
  const usable = text && !text.startsWith('{') && !text.startsWith('<')
  return new ApiError(res.status, usable ? text : `요청이 실패했습니다 (${res.status}).`)
}

async function request(path: string, init: RequestInit): Promise<Response> {
  let res: Response
  try {
    res = await fetch(path, { ...init, headers: { accept: 'application/json', ...init.headers } })
  } catch (e) {
    if ((e as Error).name === 'AbortError' || (e as Error).name === 'TimeoutError') throw e // the caller's own cancel or time limit
    throw new ApiError(0, '서버가 응답하지 않습니다.')
  }
  if (!res.ok) throw await failure(res)
  return res
}

async function get<T>(path: string, signal?: AbortSignal): Promise<T> {
  return (await request(path, { signal })).json() as Promise<T>
}

/** A write to OnCall. A JSON body is sent as JSON, FormData as multipart; an empty answer gives undefined. */
async function post<T = void>(path: string, body?: object | FormData, signal?: AbortSignal): Promise<T> {
  const init: RequestInit = { method: 'POST', signal }
  if (body instanceof FormData) init.body = body
  else if (body !== undefined) { init.body = JSON.stringify(body); init.headers = { 'content-type': 'application/json' } }
  const res = await request(path, init)
  const text = await res.text()
  return (text ? JSON.parse(text) : undefined) as T
}

const LIVE = 5_000

export const useHealth = () =>
  useQuery({ queryKey: ['health'], queryFn: ({ signal }) => get<Health>('/api/v1/health', signal), refetchInterval: 3_000, retry: false })

export const useOverview = () =>
  useQuery({ queryKey: ['floor', 'overview'], queryFn: ({ signal }) => get<FloorOverview>('/api/v1/floor/overview', signal), refetchInterval: LIVE, placeholderData: keepPreviousData })

export const useOpDetail = (op: number | null) =>
  useQuery({ queryKey: ['floor', 'op', op], queryFn: ({ signal }) => get<FloorOpDetail>(`/api/v1/floor/ops/${op}`, signal), enabled: op !== null, refetchInterval: LIVE })

export const useEquipment = (code: string | null) =>
  useQuery({ queryKey: ['floor', 'equipment', code], queryFn: ({ signal }) => get<FloorEquipmentDetail>(`/api/v1/floor/equipment/${encodeURIComponent(code!)}`, signal), enabled: !!code, refetchInterval: LIVE, retry: false })

export const useLot = (code: string | undefined) =>
  useQuery({ queryKey: ['floor', 'lot', code], queryFn: ({ signal }) => get<FloorLotDetail>(`/api/v1/floor/lots/${encodeURIComponent(code!)}`, signal), enabled: !!code, retry: false })

/** GET /api/v1/warehouse/summary (Contracts Warehouse.cs). coverDays = (available + in inspection) / (plan cells per hour x 24 x use per cell), rounded down to 0.1; null without a supply plan. */
export interface WhNotice { noticeCode: string; lotCount: number; qtyPerLot: number; eta: number }
export interface WhMaterial {
  code: string; uom: string; availableLots: number; availableQty: number; qualityLots: number; qualityQty: number; blockedLots: number; blockedQty: number
  issuedLots: number; issuedQty: number; dailyNeed: number | null; coverDays: number | null; readyDays: number | null; nextNotice: WhNotice | null
}
export interface WhTruck { eta: number; clock: string; dayOffset: number; materials: number; lots: number }
export interface WhReceipt { lotCode: string; material: string; qty: number; receivedAt: number; iqc: 'pass' | 'fail' | 'pending'; inspectedAt: number | null }
export interface WhShipment { code: string; customer: string; shippedAt: number; cells: number }
export interface WhFinished { availableUnits: number; availableCells: number; blockedUnits: number; blockedCells: number; slotsTotal: number; slotsUsed: number; activeAllocations: number; shipments: WhShipment[] }
export interface WhRun { runId: number; at: number; trigger: string; checked: number; diffs: number }
export interface WhDiff { kind: string; unit: string; wmsLocation: string | null; mesLocation: string | null; note: string }
export interface WhReconciliation { last: WhRun | null; recent: WhRun[]; diffs: WhDiff[]; runs: number }
export interface WarehouseSummary { asOf: number; planCellsPerHour: number | null; materials: WhMaterial[]; nextTruck: WhTruck | null; receipts: WhReceipt[]; finished: WhFinished; reconciliation: WhReconciliation; truckInfoMissing: boolean }

export const useWarehouse = () =>
  useQuery({ queryKey: ['warehouse', 'summary'], queryFn: ({ signal }) => get<WarehouseSummary>('/api/v1/warehouse/summary', signal), refetchInterval: LIVE, placeholderData: keepPreviousData })

export const useTrace = (cell: string | undefined) =>
  useQuery({ queryKey: ['trace', cell], queryFn: ({ signal }) => get<TraceAnswer>(`/api/v1/ops/trace?cell=${encodeURIComponent(cell!)}`, signal), enabled: !!cell, retry: false })

export const useCauseCompare = (cell: string | undefined) =>
  useQuery({ queryKey: ['trace-compare', cell], queryFn: ({ signal }) => get<CauseCompare>(`/api/v1/ops/trace/compare?cell=${encodeURIComponent(cell!)}`, signal), enabled: !!cell, retry: false })

/** GET /api/v1/ops/rejects (Contracts Explain.cs RejectSummary): Track-in refusals per machine and reason, with the machine's PM and mounted die now. */
export interface RejectRow {
  rank: number; equipment: string; opCode: string; reason: string; reasonKo: string; count: number; recent: number; lots: number; firstAt: number; lastAt: number
  status: string; statusSince: number | null; nextPmDueAt: number | null; hoursToPm: number | null; lastPmDoneAt: number | null; tool: string | null; toolStrokes: number | null
  toolLimit: number | null; toolRemaining: number | null; toolUsedPercent: number | null; cleared: boolean; attention: 'blocked' | 'soon' | 'cleared'
}
export interface RejectSummary {
  asOf: number; recentSeconds: number; total: number; recent: number; equipment: number; soonHours: number; toolPercent: number
  reasons: { code: string; labelKo: string; count: number; recent: number }[]; rows: RejectRow[]; summary: string; sql: string
}

export const useRejects = () =>
  useQuery({ queryKey: ['ops', 'rejects'], queryFn: ({ signal }) => get<RejectSummary>('/api/v1/ops/rejects', signal), refetchInterval: 30_000, placeholderData: keepPreviousData })

/** GET /api/v1/floor/equipment/{code}/check (Contracts Explain.cs EquipmentCheck): one machine's state stretches, alarms, refusals, Holds and PM, counted by MES. */
export interface EquipmentCheck {
  asOf: number; code: string; opCode: string; pole: string | null; status: string; commStatus: string; since: number; stateSeconds: number; stateReason: string | null
  currentLot: string | null; windowSeconds: number; downCount: number; downSeconds: number
  states: { status: string; reason: string | null; from: number; to: number | null; seconds: number }[]
  openAlarms: number; alarmsInWindow: number
  alarms: { code: string; labelKo: string; priority: number; raisedAt: number; ackedAt: number | null; clearedAt: number | null; withStop: boolean }[]
  rejectsInWindow: number; rejects: { reason: string; reasonKo: string; at: number; lotCode: string | null }[]
  activeHolds: number; holds: { kind: string; scope: string; target: string; reason: string; reasonKo: string; placedAt: number }[]
  nextPmDueAt: number | null; lastPmDoneAt: number | null; pmOverdue: boolean; sameOpEquipment: number; sameOpAvailable: number; opWaitingLots: number; summary: string; sql: string
}

export const useEquipmentCheck = (code: string | null) =>
  useQuery({ queryKey: ['floor', 'equipment-check', code], queryFn: ({ signal }) => get<EquipmentCheck>(`/api/v1/floor/equipment/${encodeURIComponent(code!)}/check`, signal), enabled: !!code, refetchInterval: 30_000, retry: false })

/** A charge curve file, fetched only when asked for (the trace page's "곡선 보기"). */
export const useCurve = (uri: string | null) =>
  useQuery({ queryKey: ['curve', uri], queryFn: ({ signal }) => get<CurveAnswer>(`/api/v1/ops/curves?uri=${encodeURIComponent(uri!)}`, signal), enabled: !!uri, retry: false, staleTime: Infinity })

export const useNgCells = () =>
  useQuery({ queryKey: ['ng-cells'], queryFn: ({ signal }) => get<NgCellList>('/api/v1/ops/ng-cells', signal), refetchInterval: 30_000 })

export const useSpc = (op: number, characteristic: string) =>
  useQuery({ queryKey: ['spc', op, characteristic], queryFn: ({ signal }) => get<SpcAnswer>(`/api/v1/ops/spc?op=${op}&characteristic=${encodeURIComponent(characteristic)}`, signal), refetchInterval: 30_000, placeholderData: keepPreviousData })

export const useInvariants = () =>
  useQuery({ queryKey: ['invariants'], queryFn: ({ signal }) => get<InvariantBoard>('/api/v1/ops/invariants', signal), refetchInterval: LIVE })

export const useInvariantRows = (id: string | null) =>
  useQuery({ queryKey: ['invariant-rows', id], queryFn: ({ signal }) => get<RowsAnswer>(`/api/v1/ops/invariants/${encodeURIComponent(id!)}/rows`, signal), enabled: !!id })

export const useDictionary = (q: string) =>
  useQuery({ queryKey: ['dictionary', q], queryFn: ({ signal }) => get<DictionaryAnswer>(`/api/v1/ops/dictionary?q=${encodeURIComponent(q)}`, signal), placeholderData: keepPreviousData })

export const useAsOf = (t: number | null) =>
  useQuery({ queryKey: ['as-of', t], queryFn: ({ signal }) => get<AsOfAnswer>(`/api/v1/ops/as-of?t=${t}`, signal), enabled: t !== null, placeholderData: keepPreviousData })

export const useLiveEquipment = () =>
  useQuery({ queryKey: ['live', 'snapshot'], queryFn: ({ signal }) => get<LiveSnapshot>('/api/v1/live/snapshot', signal), refetchInterval: LIVE })

// AI on-call (src/OnCall under /api/oncall, ProvingLine.Contracts/OnCall.cs). Times here are wall-clock ISO strings, not factory seconds.

export type PageStatus = 'notifying' | 'calling' | 'acknowledged' | 'en_route' | 'unanswered' | 'resolved'
export interface PageSummary { pageId: number; equipmentCode: string; opCode: string; status: PageStatus; currentRank: number; currentPerson: string | null; startedWall: string; closedWall: string | null }
export interface PageEvent { at: string; kind: 'messenger_sent' | 'ack' | 'call_started' | 'call_ended' | 'escalated' | 'resolved'; person: string | null; detail: string | null }
/** One logged turn, Korean only. textKo is null when the translation failed. Tools are "tool target", e.g. "get_equipment_status NOTCH-C2". */
/** translating: textKo is null because its translation is still running, not because it failed. */
export interface CallTurnView { turnNo: number; speaker: 'ai' | 'person'; textKo: string | null; tools: string[]; guardReplaced: boolean; translating: boolean }
/** reviewedWall: when someone marked the call's summary read; null while nobody has. */
export interface CallSummary { callId: number; person: string; language: string; startedWall: string; endedWall: string | null; outcome: string | null; turns: CallTurnView[]; reviewedWall: string | null }
/**
 * One ended call at a glance, built from the log only (no LLM): etaMinutes is what the AI recorded, tools what MES data it read ("tool target"),
 * aiSaidKo what it told the person in Korean (greeting left out), guardReplaced how many answers the grounding check turned into 확인 불가.
 */
export interface CallReview {
  callId: number; pageId: number; equipmentCode: string; opCode: string; person: string; language: string; startedWall: string; endedWall: string
  outcome: string; etaMinutes: number | null; tools: string[]; aiSaidKo: string[]; guardReplaced: number; reviewedWall: string | null
}
export interface PageDetail { page: PageSummary; events: PageEvent[]; calls: CallSummary[] }
export interface InboxItem { pageId: number; text: string; at: string; pageStatus: PageStatus }
export interface OnCallPerson { personId: number; name: string; role: string; language: string; messengerHandle: string }
/** Who takes a page first now. substitute: the owner is off and someone on shift in the same zone stands in (forPersonId is the owner). Phone is a made-up demo number. */
export interface Duty { personId: number; name: string; language: string; phone: string; messenger: string; substitute: boolean; forPersonId: number | null }
/** Rank 1 by op code and by equipment code; a scope with nobody on shift is missing. rosterSyncedWall is null before the first roster sync. */
export interface DutyBoard { nowWall: string; rosterSyncedWall: string | null; byOp: Record<string, Duty>; byEquipment: Record<string, Duty>; manager: Duty | null }
/** The greeting audio is /api/oncall/calls/{callId}/audio/0. */
export interface CallStarted { callId: number; language: string; greetingText: string }
/** turnNo is the AI turn: its audio is /api/oncall/calls/{callId}/audio/{turnNo}. */
export interface CallTurnResult { turnNo: number; replyText: string; ended: boolean; outcome: string | null }

const ONCALL = '/api/oncall'

/** The demo button: pages the machine's current breakdown (the same page again when it is already paged). */
export const startPage = (equipmentCode: string) => post<{ pageId: number }>(`${ONCALL}/pages`, { equipmentCode })
export const pages = (signal?: AbortSignal) => get<PageSummary[]>(`${ONCALL}/pages`, signal)
export const page = (id: number, signal?: AbortSignal) => get<PageDetail>(`${ONCALL}/pages/${id}`, signal)
/** Ended calls nobody has marked read, newest first. */
export const reviews = (signal?: AbortSignal) => get<CallReview[]>(`${ONCALL}/reviews`, signal)
/** Someone has read the call's summary; the first time is kept. */
export const markReviewed = (callId: number) => post(`${ONCALL}/calls/${callId}/review`)
export const people = (signal?: AbortSignal) => get<OnCallPerson[]>(`${ONCALL}/people`, signal)
export const duty = (signal?: AbortSignal) => get<DutyBoard>(`${ONCALL}/duty`, signal)
export const inbox = (personId: number, signal?: AbortSignal) => get<InboxItem[]>(`${ONCALL}/inbox/${personId}`, signal)
export const ack = (pageId: number, personId: number) => post(`${ONCALL}/pages/${pageId}/ack`, { personId })
export const startCall = (pageId: number) => post<CallStarted>(`${ONCALL}/pages/${pageId}/calls`)
/** signal: the caller's time limit (AbortSignal.timeout), so a stalled turn does not leave the call waiting forever. */
export const sendTurn = (callId: number, blob: Blob, signal?: AbortSignal) => {
  const form = new FormData()
  form.append('audio', blob, blob.type.includes('ogg') ? 'turn.ogg' : 'turn.webm')
  return post<CallTurnResult>(`${ONCALL}/calls/${callId}/turns`, form, signal)
}
export const endCall = (callId: number) => post(`${ONCALL}/calls/${callId}/end`)
export const retranslate = (callId: number, turnNo: number) => post<{ textKo: string }>(`${ONCALL}/calls/${callId}/turns/${turnNo}/translate`)
export const callAudioUrl = (callId: number, turnNo: number) => `${ONCALL}/calls/${callId}/audio/${turnNo}`
/** Hold line n (1..3) in the call's own voice, said while the answer is being made. */
export const callFillerUrl = (callId: number, n: number) => `${ONCALL}/calls/${callId}/filler/${n}`

export const usePages = () =>
  useQuery({ queryKey: ['oncall', 'pages'], queryFn: ({ signal }) => pages(signal), refetchInterval: LIVE, retry: false })

export const usePage = (id: number | null) =>
  useQuery({ queryKey: ['oncall', 'page', id], queryFn: ({ signal }) => page(id!, signal), enabled: id !== null, refetchInterval: 3_000, retry: false })

/** Gemini requests OnCall sent today (host's local day) by purpose, failures among them, and the total over every day kept. */
export interface LlmUsage { day: string; model: string; answerRequests: number; translationRequests: number; failures: number; allDaysRequests: number; lastWall: string | null }
export const useLlmUsage = () =>
  useQuery({ queryKey: ['oncall', 'llm-usage'], queryFn: ({ signal }) => get<LlmUsage>(`${ONCALL}/llm-usage`, signal), refetchInterval: 15_000, retry: false })

export const useReviews = () =>
  useQuery({ queryKey: ['oncall', 'reviews'], queryFn: ({ signal }) => reviews(signal), refetchInterval: 10_000, retry: false })

export const usePeople = () =>
  useQuery({ queryKey: ['oncall', 'people'], queryFn: ({ signal }) => people(signal), staleTime: 60_000, retry: false })

export const useInbox = (personId: number | null) =>
  useQuery({ queryKey: ['oncall', 'inbox', personId], queryFn: ({ signal }) => inbox(personId!, signal), enabled: personId !== null, refetchInterval: LIVE, retry: false })

/** The roster changes by the shift, so once a minute is enough. */
export const useDuty = () =>
  useQuery({ queryKey: ['oncall', 'duty'], queryFn: ({ signal }) => duty(signal), refetchInterval: 60_000, retry: false })

/** The machine's own rule first, then its operation's (spec D11); undefined when nobody is on shift for it. */
export const dutyFor = (board: DutyBoard | undefined, equipmentCode: string, opCode: string | undefined): Duty | undefined =>
  board?.byEquipment[equipmentCode] ?? (opCode ? board?.byOp[opCode] : undefined)
