import { useRef, useState } from 'react'
import { useNavigate } from 'react-router'
import { Popover } from 'radix-ui'
import { MessageSquare, Phone, PhoneCall, UserRound } from 'lucide-react'
import { LANGUAGE } from '@/components/oncall'
import { dutyFor, startPage, useDuty, type Duty, type DutyBoard } from '@/lib/api'
import { cn } from '@/lib/utils'

// The person who takes a page first for one machine right now (spec D11), beside the machine so an operator can reach them at once.

/** "근무표 동기화 N분 전": how old the roster OnCall works from is. */
function syncedText(board: DutyBoard) {
  if (!board.rosterSyncedWall) return '근무표를 아직 읽지 못했습니다'
  const minutes = Math.max(0, Math.floor((Date.now() - Date.parse(board.rosterSyncedWall)) / 60_000))
  return minutes === 0 ? '근무표 동기화 방금 전' : `근무표 동기화 ${minutes}분 전`
}

function LanguageBadge({ language }: { language: string }) {
  return <span title={LANGUAGE[language] ?? language} className="rounded bg-muted px-1 font-mono text-[10px] leading-4 font-semibold text-muted-foreground">{language.toUpperCase()}</span>
}

function SubstituteBadge() {
  return <span title="담당자가 쉬는 날이라 같은 구역 근무자가 대신 받습니다" className="rounded bg-warn-soft px-1 text-[10px] leading-4 font-semibold text-[oklch(0.45_0.1_65)]">대체</span>
}

/** Pages the machine's breakdown and opens the page, as the overview's demo button does. OnCall's refusal is shown under it. */
function StartPage({ code }: { code: string }) {
  const navigate = useNavigate()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const go = async () => {
    setBusy(true)
    setError(null)
    try { navigate(`/oncall/${(await startPage(code)).pageId}`) } catch (e) { setError((e as Error).message || '호출을 시작하지 못했습니다.') } finally { setBusy(false) }
  }
  return (
    <div className="mt-3 border-t pt-3">
      <button type="button" data-testid="duty-start-page" onClick={go} disabled={busy} title="이 근무자에게 메신저와 전화로 알립니다"
        className="inline-flex h-8 w-full items-center justify-center gap-1.5 rounded-lg bg-primary px-3 text-sm font-medium text-primary-foreground hover:bg-primary/90 disabled:opacity-50">
        <PhoneCall className="size-3.5" />호출 시작
      </button>
      {error && <p role="alert" className="mt-1.5 text-xs leading-snug text-crit">{error}</p>}
    </div>
  )
}

/** The contact card: who, how to reach them, how fresh the roster is, and "호출 시작" for a machine in breakdown stop. */
export function DutyCard({ equipmentCode, duty, board, breakdown, className }: {
  equipmentCode: string; duty: Duty | undefined; board: DutyBoard; breakdown: boolean; className?: string
}) {
  return (
    <div data-testid="duty-card" data-equipment={equipmentCode} className={cn('text-sm', className)}>
      <div className="text-xs text-muted-foreground"><span className="font-mono">{equipmentCode}</span> · 지금 근무자</div>
      {duty ? (
        <>
          <div className="mt-1 flex items-center gap-1.5">
            <span className="text-base font-semibold">{duty.name}</span>
            <LanguageBadge language={duty.language} />
            {duty.substitute && <SubstituteBadge />}
          </div>
          {duty.substitute && <p className="mt-1 text-xs text-muted-foreground">담당자가 쉬는 날이라 같은 구역 근무자가 대신 받습니다.</p>}
          <dl className="mt-2.5 grid grid-cols-[auto_1fr] items-center gap-x-2 gap-y-1.5 text-[13px]">
            <dt className="inline-flex items-center gap-1 text-muted-foreground"><MessageSquare className="size-3.5" />메신저</dt>
            <dd className="font-mono">{duty.messenger}</dd>
            <dt className="inline-flex items-center gap-1 text-muted-foreground"><Phone className="size-3.5" />전화</dt>
            <dd className="font-mono">{duty.phone}</dd>
          </dl>
        </>
      ) : (
        <p className="mt-1 font-medium text-muted-foreground">근무자 없음</p>
      )}
      <p className="mt-2.5 text-xs text-muted-foreground">{syncedText(board)}</p>
      {breakdown && <StartPage code={equipmentCode} />}
    </div>
  )
}

/**
 * The name beside a machine, with its language and "대체" when a substitute stands in. Hovering or clicking opens the contact card.
 * breakdown: the machine is in breakdown stop, so the card offers "호출 시작".
 */
export function DutyTag({ equipmentCode, opCode, breakdown = false }: { equipmentCode: string; opCode: string | undefined; breakdown?: boolean }) {
  const board = useDuty()
  const [open, setOpen] = useState(false)
  // Pinned: opened by a click or Enter, so it stays until Esc, an outside click or a second click. Unpinned, it is a hover or focus preview
  // that never takes focus (interest alone must not move focus).
  const pinned = useRef(false)
  const closing = useRef<number | undefined>(undefined)
  const content = useRef<HTMLDivElement>(null)
  if (board.isError && !board.data)
    return <span data-testid="duty-tag" data-equipment={equipmentCode} title="OnCall 서버가 응답하지 않습니다" className="text-xs whitespace-nowrap text-muted-foreground">근무자 확인 불가</span>
  if (!board.data) return null

  const duty = dutyFor(board.data, equipmentCode, opCode)
  const show = () => { window.clearTimeout(closing.current); setOpen(true) }
  const hide = () => { window.clearTimeout(closing.current); if (!pinned.current) closing.current = window.setTimeout(() => setOpen(false), 150) }
  return (
    <Popover.Root open={open} onOpenChange={o => { if (!o) { pinned.current = false; setOpen(false) } }}>
      <Popover.Trigger asChild>
        <button type="button" data-testid="duty-tag" data-equipment={equipmentCode}
          onPointerEnter={show} onPointerLeave={hide} onFocus={show} onBlur={hide}
          onClick={e => {
            e.preventDefault()
            if (open && pinned.current) { pinned.current = false; setOpen(false); return }
            pinned.current = true
            show()
            // Already showing as a preview: move into it now, so "호출 시작" can be reached by keyboard.
            if (open) requestAnimationFrame(() => content.current?.focus())
          }}
          className={cn('inline-flex h-6 max-w-40 shrink-0 items-center gap-1 rounded-md border bg-surface px-1.5 text-xs whitespace-nowrap hover:bg-muted',
            !duty && 'text-muted-foreground')}>
          <UserRound className="size-3 shrink-0 text-muted-foreground" />
          {duty ? <>
            <span className="truncate font-medium">{duty.name}</span>
            <LanguageBadge language={duty.language} />
            {duty.substitute && <SubstituteBadge />}
          </> : '근무자 없음'}
        </button>
      </Popover.Trigger>
      <Popover.Portal>
        <Popover.Content ref={content} side="bottom" align="end" sideOffset={6} collisionPadding={12} onPointerEnter={show} onPointerLeave={hide}
          onOpenAutoFocus={e => { if (!pinned.current) e.preventDefault() }}
          aria-label={`${equipmentCode} 근무자 연락처`} tabIndex={-1}
          className="z-50 w-64 rounded-xl border bg-surface p-3.5 shadow-lg outline-none">
          <DutyCard equipmentCode={equipmentCode} duty={duty} board={board.data} breakdown={breakdown} />
        </Popover.Content>
      </Popover.Portal>
    </Popover.Root>
  )
}
