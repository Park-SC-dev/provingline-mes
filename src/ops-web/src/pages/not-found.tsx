import { Link } from 'react-router'

export default function NotFound() {
  return (
    <div className="mx-auto max-w-md py-24 text-center">
      <p className="font-mono text-sm text-muted-foreground">404</p>
      <h1 className="mt-2 text-xl font-semibold">이 주소의 화면이 없습니다</h1>
      <p className="mt-2 text-sm text-muted-foreground">주소를 확인하거나 라인 현황으로 돌아가세요.</p>
      <Link to="/" className="mt-6 inline-flex h-9 items-center rounded-lg bg-primary px-4 text-sm font-medium text-primary-foreground">라인 현황으로</Link>
    </div>
  )
}
