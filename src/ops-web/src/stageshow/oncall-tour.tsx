import { Box, Boxes, Factory, History, Phone, PhoneCall, ShieldCheck, UserRound, Waypoints } from 'lucide-react'
import { Avatar, Bar, Collapse, Roll, Spinner, Stage, Stream, Window, type Act } from './kit'
import './oncall-tour.css'

// The on-call story as one loop, no cursor (a system story). Built from the
// Stageshow gold examples dark-hero (a row opening at the top of a list, its
// status changing on one pill) and ai-chat (Thinking, then an answer
// streaming in place). Beats:
//   1 stop    COAT-A1 opens at the top of 확인 필요, a stopped square; the count rolls 1 → 2
//   2 page    the on-duty tag and the page pill "알림 중" open on the row's end
//   3 call    the pill rolls to "전화 중"; the call card drops in, the person's question in it
//   4 answer  확인 중 (the filler line), then the AI's answer streams, then the MES lookup it used
//   5 payoff  the pill rolls to "이동 중" and the card's outcome to "현장 가는 중": the Korean call log holds
//   reset     the machine runs again (square → dot, 재가동), so the page closes: card and row leave, state snaps while closed
// Real strings: 확인 필요, COAT-A1, 고장 정지, 김도윤, the status word, the question, the answer, the lookup.
// People and data are fictional.

type Status = 'none' | 'notifying' | 'calling' | 'en_route'
type S = { stop: boolean; running: boolean; page: Status; card: boolean; asked: boolean; thinking: boolean; words: number; tool: boolean; outcome: boolean }

const Q = '지금 갈게요. 대기 lot은 몇 개예요?'
const A = 'P03 코팅 앞에 lot 3개가 대기 중입니다. 현장 가는 중으로 기록했습니다.'
const WORDS = A.split(' ').length

const initial: S = { stop: false, running: false, page: 'none', card: false, asked: false, thinking: false, words: 0, tool: false, outcome: false }
const poster: S = { stop: true, running: false, page: 'en_route', card: true, asked: true, thinking: false, words: WORDS, tool: true, outcome: true }

const STATUS: Record<Exclude<Status, 'none'>, { word: string; tone: 'warn' | 'ok' }> = {
  notifying: { word: '알림 중', tone: 'warn' },
  calling: { word: '전화 중', tone: 'warn' },
  en_route: { word: '이동 중', tone: 'ok' },
}

async function script(a: Act<S>) {
  await a.wait(600)
  a.mark('stop')
  a.put({ stop: true })
  await a.wait(1500)
  a.mark('page')
  a.put({ page: 'notifying' })
  await a.wait(1900)
  a.mark('call')
  a.put({ page: 'calling', card: true, asked: true })
  await a.wait(1300)
  a.put({ thinking: true })
  await a.wait(1100)
  a.mark('answer')
  a.put({ thinking: false })
  await a.wait(150)
  for (let i = 1; i <= WORDS; i++) {
    a.put({ words: i })
    await a.wait(110)
  }
  await a.wait(250)
  a.put({ tool: true })
  await a.wait(700)
  a.mark('payoff')
  a.put({ page: 'en_route', outcome: true })
  await a.wait(2600)
  // The machine runs again, so the page closes: the cause first, then what the loop added leaves as one
  a.mark('reset')
  a.put({ running: true })
  await a.wait(900)
  a.put({ card: false })
  await a.wait(80)
  a.put({ stop: false })
  await a.wait(550)
  await a.snap({ ...initial })
}

export default function OnCallTour() {
  return (
    <Stage<S>
      width={760}
      height={440}
      compact={{ below: 640, width: 358, height: 344 }}
      initial={initial}
      poster={poster}
      script={script}
      greys="cool"
      className="ot"
    >
      {(s, _rect, layout) => {
        const compact = layout === 'compact'
        return (
          <>
            <Window className="ot-win" title="라인 현황" sidebarWidth={56} sidebar={compact ? undefined : <Rail />}>
              <div className="ot-body">
                <div className="ot-head">
                  <span className="ot-title">확인 필요</span>
                  <span className="ot-count"><Roll>{s.stop ? '2' : '1'}</Roll></span>
                </div>
                <div className="ot-list">
                  <Collapse open={s.stop} reveal="drop">
                    <div className="ot-row" data-focus>
                      <span className="ot-mark" data-run={s.running || undefined} aria-hidden />
                      <span className="ot-lines">
                        <span className="ot-code">COAT-A1</span>
                        <span className="ot-sub">P03 코팅 · <Roll>{s.running ? '재가동' : '고장 정지'}</Roll></span>
                      </span>
                      <span className="ot-end" data-on={s.page !== 'none' || undefined}>
                        {!compact && (
                          <span className="ot-tag"><UserRound size={12} strokeWidth={2} />김도윤<i>KO</i></span>
                        )}
                        <Pill status={s.page === 'none' ? 'notifying' : s.page} />
                      </span>
                    </div>
                  </Collapse>
                  <div className="ot-row">
                    <span className="ot-mark ot-mark--queue" aria-hidden />
                    <span className="ot-lines">
                      <Bar w={64} h={7} r={3.5} tone={3} />
                      <Bar w={112} h={6} r={3} tone={2} />
                    </span>
                    <span className="ot-end" data-on><Bar w={58} h={22} r={7} tone={1} /></span>
                  </div>
                  {[0, 1, 2, 3, 4].map(i => (
                    <div key={i} className="ot-row ot-row--filler">
                      <Bar w={8} h={8} r={4} tone={2} />
                      <span className="ot-lines">
                        <Bar w={[72, 56, 80, 60, 68][i]} h={7} r={3.5} tone={2} />
                        <Bar w={[132, 104, 120, 96, 116][i]} h={6} r={3} tone={1} />
                      </span>
                    </div>
                  ))}
                </div>
              </div>
            </Window>

            <section className="ot-card" data-in={s.card || undefined} aria-hidden={!s.card}>
              <header className="ot-card__head">
                <Avatar name="김도윤" size={26} tone="accent" />
                <span className="ot-lines">
                  <span className="ot-name">김도윤</span>
                  {!compact && <span className="ot-sub">통화 기록 · 한국어</span>}
                </span>
                <span className="ot-outcome" data-done={s.outcome || undefined}>
                  <Phone size={12} strokeWidth={2} />
                  <Roll>{s.outcome ? '현장 가는 중' : '통화 중'}</Roll>
                </span>
              </header>
              <div className="ot-thread">
                <Collapse open={s.asked} reveal="drop" from="below">
                  <div className="ot-q"><span>{Q}</span></div>
                </Collapse>
                <Collapse open={s.thinking}>
                  <span className="ot-thinking"><Spinner size={12} />확인 중</span>
                </Collapse>
                <Collapse open={s.words > 0}>
                  <div className="ot-a">
                    {!compact && <span className="ot-who">AI</span>}
                    <Stream className="ot-stream" text={A} count={s.words} />
                    <span className="ot-tool" data-on={s.tool || undefined}>조회: 대기 lot · 설비 상태</span>
                  </div>
                </Collapse>
              </div>
            </section>
          </>
        )
      }}
    </Stage>
  )
}

/** The page status on one pill: the tone eases, the mark morphs, the word rolls. Never colour alone. */
function Pill({ status }: { status: Exclude<Status, 'none'> }) {
  const st = STATUS[status]
  return (
    <span className="ot-pill" data-tone={st.tone}>
      <i />
      <Roll>{st.word}</Roll>
    </span>
  )
}

/** The app's collapsed sidebar: the product's own nav icons, 호출 current. */
function Rail() {
  const icons = [Factory, Box, PhoneCall, Boxes, Waypoints, ShieldCheck, History]
  return (
    <nav className="ot-rail">
      {icons.map((Icon, i) => (
        <span key={i} className="ot-rail__item" data-active={i === 2 || undefined}>
          <Icon size={16} strokeWidth={1.75} />
        </span>
      ))}
    </nav>
  )
}
