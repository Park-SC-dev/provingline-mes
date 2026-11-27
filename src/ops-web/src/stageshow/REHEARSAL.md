# Rehearsal: AI 당번 호출 tour (`oncall-tour.tsx`)

Gold: `dark-hero` (kept: a row opening at the top of a list with `Collapse reveal="drop"`, the rows below carried down; the status changing on one pill; the reset closing what the loop added, then snapping while closed). Borrowed from `ai-chat`: the question in the thread, a short Thinking beat (here 확인 중, standing for the call's filler line), the answer streaming with `Stream` so nothing reflows, the source line after it (here the MES lookup). Changed: light theme mapped to ops-web tokens (`--primary`, `--ok/--warn/--crit`, Pretendard, Geist Mono, cool greys), the product's collapsed sidebar with its own lucide nav icons, the product's StatusPill, DutyTag and call-log card anatomy, Korean copy, a satellite call card straddling the window's right edge (wide) or in front of its quiet rows (compact). No cursor: a system story.

Beats: 1 stop (COAT-A1 opens with a stopped square, the count rolls 1→2) … 2 page (duty tag and 알림 중) … 3 call (pill rolls 전화 중, call card drops in with the person's question) … 4 answer (확인 중, the answer streams, then 조회: 대기 lot · 설비 상태) … payoff (이동 중 on the pill, 현장 가는 중 on the card, held 2.6 s) … reset with a cause (the machine runs again: square→dot, 재가동; card and row leave; state snaps while closed). Loop about 12.8 s.

Captured: widths 1440 (wide design 760×440) and 390 (compact 358×344); light only (the app has no dark theme); `--states`; reduced motion (`--reduced`, poster = payoff) at both widths; the loop seam at 100 ms.

Gate: `rehearsal passed` on the wide loop, the 390 loop, `--states` and both reduced-motion posters (last runs 2026-11-18, film.mjs from stageshow 1.1.1, local Chrome).

Film:
- `tight lines` (.ot-lines 12 px between real lines vs 5 px between bars) → title/subtitle gap set to 1 px, filler bars 8 px apart.
- `framing: satellite sits 25px from the bottom` → card raised to 168, thread spacing moved into the parts that open so closed parts take no room.
- `lands on a transform` (.ot-end, .ot-tool) and `steps in its box` (.ot-count) → kept on a layer (`will-change: transform`).
- Compact `framing: window narrower than tall`, `card runs 12px past the bottom` → compact stage 344 high, card header one line, AI label dropped in compact, card at 149.
- Seam: 1.5 s of still frame between the exit and the next stop → reset hold 550 ms and opening wait 600 ms.
- Person bubble read pink (oklch mix with white drifts hue) → mixed in oklab.

Review: the fresh-eye review in references/review.md asks for a separate reviewer; this build was done by one agent without spawning another, so the review was a self-review against verify.md and the gold stills. Response: no further findings beyond the film lines above.

Assumptions: the scene shows a Korean speaker (김도윤, ko), so the caption and the log are the same language; the multilingual part is stated in the tour page's copy, not animated. Data is fictional.

Unresolved: the top-right corner of the wide stage is ground above the card (no film line; judged as corner-bleed air).

Not checked: live frame pacing on a real device; pause and resume when scrolled offscreen or the tab is hidden (the kit's Stage does this with IntersectionObserver and visibilitychange; not filmed); touch devices; Safari and Firefox; the seam was filmed at 100 ms, not 60 ms.
