#!/usr/bin/env node
// Screenshots for the in-app help (/help): one picture per screen, and where each numbered part sits on it.
//  - src/ops-web/public/help/<shot>.jpg   the screen as a person sees it (1440 wide; long pages are cut at MAX_H, or at the shot's own maxH)
//  - src/ops-web/src/help/shots.json      { <shot>: { w, h, marks: { <key>: [x, y, w, h] } } } in image pixels
// The help articles (src/ops-web/src/help/articles.ts) put numbered markers on these boxes, so a marker always lands on the real element.
// Needs the demo running with data (./demo start or scripts/demo-busy.sh) and Chrome. Run again whenever a screen changes:
//   PLAYWRIGHT_CORE=<path to playwright-core> node scripts/help-shots.mjs [base=http://localhost:5181]
// A mark is found by: testid (data-testid), heading (the panel or card around a heading with that text), text (the smallest element with
// that text), css, or label (aria-label). nth picks one of several matches. A mark that is not found stops the run with its name.
import fs from 'node:fs'
import path from 'node:path'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'

const require = createRequire(import.meta.url)
const { chromium } = require(process.env.PLAYWRIGHT_CORE ?? 'playwright-core')
const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const base = process.argv[2] ?? 'http://localhost:5181'
const OUT_IMG = path.join(ROOT, 'src/ops-web/public/help')
const OUT_JSON = path.join(ROOT, 'src/ops-web/src/help/shots.json')
const W = 1440, H = 900, MAX_H = 1800

// What the newest data offers: a page, a lot, a cell, a person with messages. Read from the APIs so the shots work on any fill.
async function pick(page) {
  const j = async p => (await page.request.get(base + p)).json()
  const pages = await j('/api/oncall/pages')
  const pageId = pages[0]?.pageId
  const detail = pageId ? await j(`/api/oncall/pages/${pageId}`) : null
  const person = detail?.calls?.[0] ? (await j('/api/oncall/people')).find(p => p.name === detail.calls[0].person)?.personId : 1
  // The 3D shot needs a machine in breakdown stop, or the card has no "호출 시작" button to mark. Which one is down depends on the fill.
  const down = (await j('/api/v1/floor/overview')).alerts?.find(a => a.kind === 'equipment_down' && a.severity === 'critical')?.subject
  return { pageId, person: person ?? 1, down: down ?? 'COAT-A1' }
}

const SHOTS = ({ pageId, person, down }) => [
  { shot: 'overview', route: '/', marks: {
    search: { label: 'lot 또는 셀 코드로 찾기' }, bell: { testid: 'reviews-button' }, clock: { text: '공장 시각' },
    kpis: { heading: '공장 안 재공' }, flow: { heading: '라인 흐름' }, step: { testid: 'stop', nth: 2 },
    attention: { heading: '확인 필요' }, demo: { testid: 'demo-page' }, duty: { testid: 'duty-tag' },
    hourly: { heading: '시간대별 공정 완료' }, equipment: { heading: '설비 상태' }, waiting: { heading: '오래 기다린 lot' },
    nav: { css: '[data-sidebar=sidebar]' }, dev: { text: '개발자 보기' },
  } },
  { shot: 'factory-3d', route: `/factory-3d?eq=${encodeURIComponent(down)}`, settle: 7000, marks: {
    scene: { css: 'main iframe, main canvas' }, counts: { text: '경광등이 MES 설비 상태를 따릅니다', up: 1 }, duty: { testid: 'duty-card' }, start: { testid: 'duty-start-page' },
  } },
  { shot: 'oncall', route: '/oncall', marks: {
    band: { testid: 'demo-band' }, usage: { testid: 'llm-usage' }, table: { testid: 'pages-table' }, row: { testid: 'page-row' }, tour: { testid: 'tour-link' },
    inbox: { css: 'main a[href="/oncall/inbox"]' }, call: { css: 'main a[href="/oncall/call"]' },
  } },
  pageId && { shot: 'page-detail', route: `/oncall/${pageId}`, marks: {
    timeline: { testid: 'timeline' }, card: { testid: 'call-card' }, turn: { testid: 'turn', nth: 2 }, tools: { testid: 'turn-tools' },
    status: { css: 'main h1', up: 2 }, review: { css: '[data-testid=review-call], [data-testid=reviewed]' },
  } },
  { shot: 'inbox', route: `/oncall/inbox?person=${person}`, marks: {
    who: { testid: 'person-select' }, item: { testid: 'inbox-item' },
  } },
  { shot: 'call-demo', route: '/oncall/call', marks: { who: { testid: 'person-select' }, band: { testid: 'demo-band' } } },
  { shot: 'call-reviews', route: '/', keepNotice: true, viewportOnly: true, marks: {
    bell: { testid: 'reviews-button' }, sheet: { testid: 'reviews-sheet' }, card: { testid: 'review' }, done: { testid: 'review-done' },
    log: { css: '[data-testid=review] a' },
  } },
  { shot: 'lots', route: '/lots', marks: { input: { css: 'main main input' }, hint: { text: '대기 lot이 많은 공정' } } },
  { shot: 'lot', route: '/lots/LOT-T-01199-001199', marks: {
    title: { css: 'main h1' }, where: { text: '지금 위치', up: 1 }, qty: { text: '수량', up: 1 }, hold: { text: 'Hold', up: 1 },
    route: { heading: '경로', sibling: true }, runs: { heading: '공정 실행 기록', prefix: true, sibling: true }, jump: { testid: 'jump-3d' },
  } },
  // A cell MES made NG at P22 (OCV drop 6.15 mV, tray median 3.25) in a 20-day fill; its measurements run long, so the picture goes down to the die and
  // tray panels below them.
  { shot: 'trace', route: '/trace?cell=CELL-00053114', maxH: 4800, marks: {
    title: { testid: 'trace-title' }, cause: { testid: 'cause-section' }, measures: { testid: 'trace-measures' }, chain: { testid: 'trace-chain' },
    die: { heading: '노칭 금형' }, tray: { heading: '같은 트레이의 OCV 강하' },
  } },
  { shot: 'quality', route: '/quality', marks: {
    status: { text: '모두 지켜지고 있습니다', up: 2 }, table: { css: 'main table' }, how: { text: '지키는 방법' }, result: { text: '결과', exact: true },
  } },
  { shot: 'as-of', route: '/as-of', prepare: async p => { await p.getByRole('button', { name: '하루 전' }).click(); await p.waitForTimeout(2500) }, marks: {
    input: { css: 'main main input' }, jump: { text: '하루 전', exact: true }, wip: { text: '진행 중이던 일', up: 1 }, spec: { text: '그때 유효했던 규격', up: 1 },
  } },
  { shot: 'dev-view', route: '/as-of', prepare: async p => {
      await p.getByRole('button', { name: '하루 전' }).click(); await p.waitForTimeout(2000)
      await p.getByRole('button', { name: /개발자 보기/ }).click(); await p.waitForTimeout(500)
      await p.getByRole('button', { name: /SQL/ }).first().click(); await p.waitForTimeout(500)
      await p.locator('pre').first().evaluate(el => { (el.closest('main') || document.body).style.paddingBottom = '420px'; el.scrollIntoView({ block: 'center' }) })
    }, viewportOnly: true, after: async p => { await p.getByRole('button', { name: /개발자 보기/ }).click() }, marks: {
    toggle: { text: '개발자 보기', exact: false }, sql: { css: 'pre' },
  } },
  { shot: 'warehouse', route: '/warehouse', maxH: 3000, marks: {
    answer: { testid: 'wh-answer' }, truck: { testid: 'wh-next-truck' }, materials: { testid: 'wh-section-materials' },
    receipts: { testid: 'wh-section-receipts' }, finished: { testid: 'wh-section-finished' }, recon: { testid: 'wh-section-recon' },
  } },
  { shot: 'dictionary', route: '/dictionary', marks: { input: { css: 'main main input' }, table: { css: 'main table' }, why: { text: '왜 있나', exact: true } } },
].filter(Boolean)

const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH ?? '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome' })
const context = await browser.newContext({ viewport: { width: W, height: H }, locale: 'ko-KR', deviceScaleFactor: 1 })
const page = await context.newPage()
const choice = await pick(page)
fs.mkdirSync(OUT_IMG, { recursive: true })
// ONLY=overview,trace retakes just those shots and keeps the other pictures and their marks (for a fill with no pages, say).
const only = process.env.ONLY?.split(',').map(s => s.trim()).filter(Boolean)
const result = only ? JSON.parse(fs.readFileSync(OUT_JSON, 'utf8')) : {}
for (const s of SHOTS(choice).filter(s => !only || only.includes(s.shot))) {
  // Every shot but the notice's own starts with the notice already seen, so it does not cover the screen.
  await page.goto(base + '/help-shots-blank')
  await page.evaluate(keep => { try { sessionStorage.setItem('oncall-reviews-auto-opened', keep ? '0' : '999999999') } catch {} }, !!s.keepNotice)
  await page.goto(base + s.route)
  await page.waitForTimeout(s.settle ?? 3000)
  if (s.prepare) await s.prepare(page)
  await page.mouse.move(0, H - 1)
  const fullH = s.viewportOnly ? H : Math.min(s.maxH ?? MAX_H, await page.evaluate(() => document.documentElement.scrollHeight))
  const scrollY = s.viewportOnly ? await page.evaluate(() => window.scrollY) : 0
  if (!s.viewportOnly) await page.evaluate(() => window.scrollTo(0, 0))
  const marks = {}
  for (const [key, m] of Object.entries(s.marks)) {
    const box = await page.evaluate(({ m, scrollY }) => {
      const all = (sel) => [...document.querySelectorAll(sel)]
      const own = e => [...e.childNodes].filter(n => n.nodeType === 3).map(n => n.textContent).join('').trim()
      const find = (m) => {
        let list = []
        if (m.testid) list = all(`[data-testid="${m.testid}"]`)
        else if (m.css) list = all(m.css)
        else if (m.label) list = all(`[aria-label="${m.label}"]`)
        else if (m.heading) list = all('h1,h2,h3,[data-slot=card-title]').filter(e => m.prefix ? e.textContent.trim().startsWith(m.heading) : e.textContent.trim() === m.heading)
          .map(e => m.sibling ? e.nextElementSibling : e.closest('section, [data-slot=card]') || e.parentElement)
        else if (m.text) list = all('body *').filter(e => m.exact ? own(e) === m.text : own(e).includes(m.text))
        list = list.filter(e => { const b = e.getBoundingClientRect(); return b.width > 0 && b.height > 0 })
        let el = list[m.nth ?? 0]
        for (let i = 0; el && i < (m.up ?? 0); i++) el = el.parentElement
        return el
      }
      let el = find(m)
      if (!el && m.fallback) el = find(m.fallback)
      if (!el) return null
      const b = el.getBoundingClientRect()
      return [Math.round(b.x), Math.round(b.y + window.scrollY - scrollY), Math.round(b.width), Math.round(b.height)]
    }, { m, scrollY })
    if (!box) throw new Error(`${s.shot}: mark "${key}" not found`)
    // a mark that starts below the cut would put its number outside the picture: give the shot a taller maxH
    if (box[1] >= fullH) throw new Error(`${s.shot}: mark "${key}" starts at y ${box[1]}, below the picture (${fullH})`)
    box[3] = Math.max(8, Math.min(box[3], fullH - box[1])) // a long table is cut with the picture
    marks[key] = box
  }
  const file = path.join(OUT_IMG, `${s.shot}.jpg`)
  if (s.viewportOnly) await page.screenshot({ path: file, type: 'jpeg', quality: 82 })
  else await page.screenshot({ path: file, type: 'jpeg', quality: 82, fullPage: true, clip: { x: 0, y: 0, width: W, height: fullH } })
  result[s.shot] = { w: W, h: fullH, marks }
  if (s.after) await s.after(page)
  console.log(`${s.shot}: ${Object.keys(marks).length} marks, ${W}x${fullH}`)
}
fs.writeFileSync(OUT_JSON, JSON.stringify(result, null, 1) + '\n')
await browser.close()
console.log(OUT_JSON)
