import { Link } from 'react-router'
import { ArrowLeft } from 'lucide-react'
import { PageHeader } from '@/components/app-shell'
import OnCallTour from '@/stageshow/oncall-tour'

const STEPS = [
  { title: '설비 정지', body: '고장 정지가 확인 필요에 뜹니다.' },
  { title: '메신저 알림', body: '그 구역 지금 근무자에게 먼저 보냅니다.' },
  { title: 'AI 전화', body: '확인이 없으면 근무자의 언어로 전화를 겁니다. 답은 MES 데이터에서만 찾습니다.' },
  { title: '한국어 기록', body: '통화 내용과 결과가 한국어로 남습니다.' },
]

/** A short animated tour of the on-call flow. It shows made-up data and calls no API. */
export default function OnCallTourPage() {
  return (
    <>
      <PageHeader
        title="AI 당번 호출 둘러보기"
        description="아래 화면은 예시 데이터입니다."
        actions={<Link to="/oncall" className="inline-flex h-9 items-center gap-1.5 rounded-lg border bg-surface px-3 text-sm hover:bg-muted"><ArrowLeft className="size-4" />호출 목록</Link>}
      />
      <div className="grid items-start gap-8 xl:grid-cols-[minmax(0,760px)_minmax(0,1fr)]">
        <div data-testid="oncall-tour" aria-label="AI 당번 호출 예시 화면" role="img">
          <OnCallTour />
        </div>
        <ol className="grid gap-4 text-sm">
          {STEPS.map((s, i) => (
            <li key={s.title} className="grid grid-cols-[24px_minmax(0,1fr)] gap-x-3">
              <span className="grid size-6 place-items-center rounded-full bg-muted text-xs font-semibold text-muted-foreground tabular-nums">{i + 1}</span>
              <span>
                <span className="block font-semibold">{s.title}</span>
                <span className="block text-muted-foreground">{s.body}</span>
              </span>
            </li>
          ))}
        </ol>
      </div>
    </>
  )
}
