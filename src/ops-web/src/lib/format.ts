import type { Zone } from './api'

/** "공장 479:59": hours and minutes since the factory's second 0. */
export const factoryTime = (s: number) => `${Math.floor(s / 3600)}:${String(Math.floor((s % 3600) / 60)).padStart(2, '0')}`

/** "공장 20일차 15:10": the day (day 1 starts at second 0) and the clock in it, as the AI briefs write it (Contracts FactoryDay). */
export const factoryDay = (s: number) => `공장 ${Math.floor(Math.max(0, s) / 86_400) + 1}일차 ${String(Math.floor((Math.max(0, s) % 86_400) / 3600)).padStart(2, '0')}:${String(Math.floor((Math.max(0, s) % 3600) / 60)).padStart(2, '0')}`

/** How long since a factory second, in the unit a person reads: "45분", "3시간 20분", "2일 4시간". */
export function duration(seconds: number) {
  const s = Math.max(0, Math.round(seconds))
  if (s < 60) return `${s}초`
  if (s < 3600) return `${Math.floor(s / 60)}분`
  if (s < 86_400) { const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60); return m ? `${h}시간 ${m}분` : `${h}시간` }
  const d = Math.floor(s / 86_400), h = Math.floor((s % 86_400) / 3600)
  return h ? `${d}일 ${h}시간` : `${d}일`
}

export const num = (n: number) => n.toLocaleString('ko-KR')
export const pct = (part: number, whole: number, digits = 2) => (whole ? ((part / whole) * 100).toFixed(digits) : '0.00') + '%'

/** Korean names a Korean battery line uses for the 25 operations. */
export const OP_NAME: Record<string, string> = {
  P01: '믹싱', P02: '탱크 이송', P03: '코팅·건조', P04: '압연', P05: '슬리팅', P06: '진공 건조', P07: '노칭',
  P08: '스태킹', P09: '절연 검사', P10: '탭 용접', P11: '파우치 실링', P12: '주액',
  P13: '사전 숙성', P14: '예비 충전', P15: '화성', P16: '고온 숙성', P17: '가스 제거', P18: '용량 측정', P19: '출하 충전', P20: 'OCV1', P21: '상온 숙성',
  P22: 'OCV2', P23: '최종 검사·포장', P24: '창고 보관', P25: '출하',
}
export const opName = (code: string) => OP_NAME[code] ?? code

export const ZONES: { id: Zone; name: string; hint: string }[] = [
  { id: 'electrode', name: '전극', hint: '반죽을 바르고 자르기' },
  { id: 'assembly', name: '조립', hint: '쌓고 담고 채우기' },
  { id: 'formation', name: '화성', hint: '처음 충전하고 숙성' },
  { id: 'shipping', name: '검사·출하', hint: '고르고 내보내기' },
]

export type Tone = 'ok' | 'warn' | 'crit' | 'idle' | 'info'

export const EQUIPMENT_STATUS: Record<string, { label: string; tone: Tone }> = {
  productive: { label: '가동', tone: 'ok' },
  standby: { label: '대기', tone: 'idle' },
  engineering: { label: '엔지니어링', tone: 'info' },
  scheduled_down: { label: '계획 정지', tone: 'warn' },
  unscheduled_down: { label: '고장 정지', tone: 'crit' },
  nonscheduled: { label: '비가동', tone: 'idle' },
}
export const equipmentStatus = (s: string) => EQUIPMENT_STATUS[s] ?? { label: s, tone: 'idle' as Tone }

export const LOT_STATUS: Record<string, { label: string; tone: Tone }> = {
  running: { label: '작업 중', tone: 'ok' },
  waiting: { label: '대기', tone: 'idle' },
  held: { label: 'Hold', tone: 'warn' },
  wait: { label: '대기', tone: 'idle' },
  closed: { label: '완료', tone: 'idle' },
}

export const RUN_STATE: Record<string, { label: string; tone: Tone }> = {
  A: { label: '투입 허가', tone: 'info' }, R: { label: '작업 중', tone: 'ok' }, D: { label: '완료', tone: 'idle' }, X: { label: '중단', tone: 'crit' },
}

export const LOCATION_KIND: Record<string, string> = {
  equipment_port: '설비 투입구', aging_position: '숙성 랙', rack_position: '랙', warehouse_slot: '창고 칸',
}
export const locationText = (code: string | null, kind: string | null) =>
  code ? `${kind ? (LOCATION_KIND[kind] ?? kind) + ' ' : ''}${code}` : '라인 버퍼 (칸 기록 없음)'

export const ZONE_TONE: Record<Zone, string> = {
  electrode: 'oklch(0.62 0.08 250)', assembly: 'oklch(0.6 0.09 200)', formation: 'oklch(0.62 0.1 70)', shipping: 'oklch(0.58 0.08 155)',
}

/** Korean names of the 12 raw materials (mdm.materials codes), with what each is for, so a new person can tell NMP from PVDF. */
export const MATERIAL_NAME: Record<string, string> = {
  NCM: '양극 활물질(NCM)', GRAPHITE: '음극 활물질(흑연)', CB: '도전재(CB)', PVDF: '바인더(PVDF)', CMC: '음극 바인더(CMC)', NMP: '용매(NMP)',
  'AL-FOIL': '알루미늄 박', 'CU-FOIL': '구리 박', SEPARATOR: '분리막', TAB: '탭', 'POUCH-FILM': '파우치 필름', ELECTROLYTE: '전해액',
}
export const materialName = (code: string) => MATERIAL_NAME[code] ?? code
