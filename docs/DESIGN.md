# Operator screens design

The operator screens are `src/ops-web` (React). `src/Ops.Console` hosts their build on port 5181 and forwards the screens' `/api` calls: `/api/oncall/*` goes to the OnCall service with any method and its body (the one place the screens write: pages, acknowledgements, calls, Gemini setup), and every other `/api` path goes to Plant.Api as GET only (anything else is refused with 405). On `/api/oncall/*` a write (anything but GET, HEAD, OPTIONS) that carries a browser `Origin` header is refused unless that origin is a loopback address, so a page on another site cannot drive the local demo. What the screens show reaches Plant.Api through Eap.Gateway, the EAP (Equipment Automation Program) layer between the machines' PLCs and the MES. A real Korean battery line would connect there over MC protocol/SLMP to a MELSEC PLC, or over HSMS or a message bus; this line uses OPC UA because it is easy to test and watch, not because plants do (`docs/plc-map.md`). The transport is one interface: the same handshake also runs over SLMP 3E and over a minimal HSMS (a SEMI E37 session with S1F3/4, S1F13/14, S2F41/42 and S6F11/12 carrying the PLC image), which is not GEM-compliant; both are off by default and bind 127.0.0.1 only, since neither has authentication.

## What the screens are for

An operator opens them to answer "does anything need me, and where is it?". So the first screen leads with the line itself and the few things a person must act on; numbers come as evidence underneath. The normal state is quiet; colour is spent on a stopped machine or a queue. A status is never colour alone: every state also has a word, and a stop is a square where a normal state is a dot.

## Stack

| Part | Choice | Why |
|---|---|---|
| App | React 19, TypeScript, Vite | A widely used React stack; the server stays C# |
| Components | shadcn/ui on Radix, Tailwind CSS v4 | Accessible primitives (sheet, tabs, tooltip) with focus, Esc and outside-click handled |
| Data | TanStack Query with polling: 5 s for live views (overview, operation and machine sheets, warehouse, invariants, pages), 3 s for the server health dot and an open page, 30 s for the Track-in refusal table, the machine check, recent NG cells and SPC | Keeps the last answer when the server drops and says how old it is |
| Charts | Recharts through the shadcn chart wrapper | Same tokens as the rest of the screen |
| Type | Pretendard Variable (Korean UI standard), Geist Mono for codes | Self-hosted from npm; plant networks are often offline |

## Frame

| Part | Rule |
|---|---|
| Sidebar | Light grey, four groups by the question asked: 운영 (라인 현황, 3D 공장, 창고, 호출), 추적 (Lot 조회, 셀 추적), 품질·시스템 (불변식 점검, SPC 관리도, 과거 시점, 데이터 사전), 안내 (Gemini 연결, 도움말). The inbox, call demo and tour are reached from the 호출 screen, not the sidebar. The current screen is a white pill. Collapses to icons. Footer shows the server connection and "가상 공장 데이터입니다" |
| Top bar | One search box that routes a lot code to the lot page and a cell code to cell trace; factory time of the newest transaction; a 도움말 link that opens the help article for the screen in view |
| Page | Title and one line of context, then content. No SQL unless "개발자 보기" is on |

## Line overview

Dashboard of cards, each a quiet title bar around a white body. Text is kept to labels and numbers; detail is one hover or click away.

| Row | Cards |
|---|---|
| 1 | Four KPI cards, each a number, its change against the 24 hours before, and a small chart: 공장 안 재공 (WIP cells), 공정 완료 (Track-outs, 24 h), 셀 NG율 (24 h), 설비 가동 (machines running) |
| 2 | Shift handover explanation (AI, on request; see "AI explanations") |
| 3 | Line flow map (wide) and "확인 필요" feed: stopped machines first, then long queues. A stopped machine's row has a 3D button that opens that machine in the 3D view |
| 4 | Track-outs per factory hour (bars, the hovered or busiest hour highlighted) and machine state donut |
| 5 | Lots that have waited longest, with where they are and the last refusal code |
| 6 | 작업 거부: Track-in refusals counted by MES per machine and reason, each row marked 지금 막힘 / 곧 다시 / 해소됨 with the machine's next PM and die strokes left, then the optional AI explanation |

Clicking a stop on the map opens the operation sheet. Its 설비 tab opens first when a machine there is stopped, and for up to two stopped machines it shows "무엇부터 확인할까요?": that machine's current state and how long, open alarms, refusals, active Holds and next PM, counted by MES and always shown, then the optional AI checking order.

## The line map (signature)

The 25 operations drawn as four zone tracks (전극, 조립, 화성, 검사·출하), each operation a stop. A stop shows its lot count, a bar split into running / waiting / held, and one mark per machine (green = running, grey = idle, red square = stopped). Everything else is in its tooltip. A stopped machine turns the stop red; a queue longer than five rounds of its machines turns it amber. Clicking a stop opens a side sheet with the equipment and every lot there, including where each lot physically is.

## On-call screens

| Screen | Route | Rule |
|---|---|---|
| 호출 (pages list) | `/oncall` | One table of pages, newest first: machine, who was paged, step reached (messenger, call, next person), and result. A row opens the page detail with the full timeline and the Korean call log |
| 알림함 (inbox) | `/oncall/inbox` | Messenger notifications for one person, picked from a list. Marked "시연용, 누구나 아무 사람으로 확인 가능" because there is no login. Confirming does not escalate to the next person |
| 둘러보기 (tour) | `/oncall/tour` | A 13-second looping illustration of one page (stop → messenger → AI call → Korean log) with made-up data; it calls no API, pauses off screen and shows its last frame under reduced motion. Reached from "둘러보기" on the pages list, whose empty state shows the small version. Built with a trimmed copy of the Stageshow kit (`src/ops-web/src/stageshow`, MIT) in its own chunk |
| 통화 시연 (call demo) | `/oncall/call` | Browser stand-in for the phone. With no call ringing it shows the recorded call: two recorded Hungarian turns of the person answering a COAT-A1 stop, each sent to Gemini for a Korean reply, then a four-line Korean log draft (누가, 무엇, 언제, 다음 단계) labelled "초안 · 저장은 담당자가" that nothing stores. A live call shows a ringing-calls card, no talk button: an energy-based turn detector (`lib/turn-detector.ts`) starts the recording before the first word and sends it after 0.9 s of silence, and the conversation shown in Korean whatever language is spoken. Desktop Chrome only. Leaving the screen hangs up, and a small dot says the call state |
| Duty names | overview side sheet, 확인 필요 feed, 3D | Each machine shows who is on shift now, with a "대체" tag for a same-zone substitute, the messenger ID and the fake phone number. A stopped machine has a "호출 시작" button. The 3D view labels only the selected and stopped machines, because labelling all 59 would cover the scene |
| Overview button | 라인 현황 | "시연 호출" starts a page for a stopped machine through Ops.Console, which allows POST only under `/api/oncall/` |

The roster shows its last sync time. The screens never hold a key: ElevenLabs and Gemini are called from the OnCall service.

## Warehouse

`/warehouse` opens with three sentences worked out from the numbers (nothing typed by hand): how many days of each raw material are ready to use, when the next truck arrives (or "트럭 정보 없음" when no ASN came in for over 30 factory hours), and the last stock reconciliation. Below them: 원자재 (days left; under 3 days is also an alert on the overview, 3 to 5 a heads-up), 최근 도착한 lot with incoming inspection result (합격, 불합격 · 공급사 반품, 검사 중), 완제품 · 출하, and 재고 대사 (WMS location against the crane (MCS) record, run every 8 factory hours, after recovery, or by hand). The optional AI explanation says which material to look at first.

## Cell trace

`/trace?cell=` shows one cell: measurements per operation with the spec valid when each was measured, the genealogy (cell, stack, notched coil, slit roll, mother roll, slurry batch, material lot), the notching die and its strokes when it cut, the OCV drop of the same tray against the tray median, and the P15 charge curve when curve files are on. Without a cell it lists recent NG cells.

For an NG cell, "어디부터 확인할까요?" (`GET /api/v1/ops/trace/compare?cell=`) compares the cells judged at the same operation within 36 hours of this one: for each machine, die, coil, slurry batch and material lot the cell went through, the NG rate with and without it. Each candidate is marked 눈에 띔, 앞 후보와 겹침 (once the cells of the better-ranked candidate are taken out, little is left), 차이 작음 or 표본 부족; a table splits the cells four ways (same or other machine × same or other material). The header says it is an MES count and a checking order, not a confirmed cause. The page also offers two AI explanations: the cell's measurements and history, and the ranking.

## SPC

`/spc` draws one control chart per summary value MES judges: coating loading (P03), calendered thickness (P04), drying moisture (P06), slurry solids (P01). Control limits are the mean ± 3σ of the first 25 points (Phase I), dashed; spec limits are separate solid lines in the alarm colour; NG points are red and larger. The page says that a point outside the control limits shows a process change before one outside the spec.

## AI explanations

Six topics, each a button under the MES table it explains: 교대 인계 (overview), 작업 거부 (overview), 창고 (warehouse), 설비 점검 (operation sheet), 셀 조사 and 원인 순위 (cell trace). The button calls `POST /api/oncall/brief/{topic}`; OnCall reads the MES records through Plant.Api GET and sends them to Gemini. Rules every topic follows:

- The MES table and its numbers are always shown and work without Gemini. Without a key the panel says "Gemini 미연결" and links to `/settings/gemini`.
- Under the button: "{what is sent}를 Google에 보냅니다 · Gemini는 계산하지 않고 설명만 합니다".
- An answer is headed "실시간 AI 답변 · {model} · {time} 기준". Every topic but 교대 인계 adds "AI 초안 · 숫자는 MES 기준, 보류·정지·폐기는 사람이 정합니다".
- "설명에 사용한 MES 기록" folds open to the exact records sent.
- The prompts ask for an order of things to check, never for a hold, stop, scrap or restart. The call's grounding check (`GroundingGuard`) applies to calls only, not to these explanations.

## Gemini 연결

`/settings/gemini` checks a key against Google (`GET`/`POST /api/oncall/gemini-setup`). With no key it links to Google AI Studio and takes one pasted key; after Google confirms the model, OnCall writes it once to `~/.config/provingline/gemini.env` (mode 0600). With a key already set it only re-checks the connection. It works only from the machine running the demo (loopback address and host, plus a `X-ProvingLine-Setup: local` header). Read order and the other key files: `docs/configuration.md`, OnCall.

## Help

`/help` is a help center: a contents list, a search over articles and glossary, one article per screen (why it is needed, the screen's picture with numbered parts, steps to follow, questions, terms) and a glossary at `/help/glossary`. The top-bar 도움말 link opens the article for the screen in view; until help is opened once in the browser, a dot marks the link.

## Colour

| Token | Use |
|---|---|
| `--background` light cool grey, `--surface` white | Page and card bodies |
| `--sidebar` light grey | The shell |
| `--ink-bar` deep slate | The highlighted bar in a bar chart |
| `--primary` teal | Links, primary actions, running work |
| `--ok` / `--warn` / `--crit` with `-soft` fills | Running, needs a look, stopped or NG |
| Zone tones (blue, teal, amber, green) | Only the small zone dots and track lines |

## Words

Korean product copy: conclusion first, no exclamation marks, no apology. Errors say what happened and the next step. Raw exception text is never shown.
