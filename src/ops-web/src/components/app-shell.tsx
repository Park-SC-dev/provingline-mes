import { Suspense, useState } from 'react'
import { NavLink, Outlet, useLocation, useNavigate } from 'react-router'
import { Activity, BookOpen, Box, Boxes, ChartLine, CircleHelp, Code2, Factory, History, LifeBuoy, PhoneCall, Search, ShieldCheck, Waypoints, Warehouse } from 'lucide-react'
import {
  Sidebar, SidebarContent, SidebarFooter, SidebarGroup, SidebarGroupContent, SidebarGroupLabel, SidebarHeader, SidebarInset,
  SidebarMenu, SidebarMenuButton, SidebarMenuItem, SidebarProvider, SidebarTrigger,
} from '@/components/ui/sidebar'
import { Separator } from '@/components/ui/separator'
import { StatusDot } from '@/components/tone'
import { CallReviews } from '@/components/oncall/call-reviews'
import { articleForPath } from '@/help/articles'
import { useHealth, useOverview } from '@/lib/api'
import { useDevMode } from '@/lib/dev-mode'
import { factoryTime } from '@/lib/format'

type NavItem = { to: string; label: string; icon: typeof Factory; end?: boolean; testId?: string }

const NAV: { group: string; items: NavItem[] }[] = [
  { group: '운영', items: [
    { to: '/', label: '라인 현황', icon: Factory, end: true },
    { to: '/factory-3d', label: '3D 공장', icon: Box },
    { to: '/warehouse', label: '창고', icon: Warehouse, testId: 'nav-warehouse' },
    { to: '/oncall', label: '호출', icon: PhoneCall, testId: 'nav-oncall' },
  ] },
  { group: '추적', items: [{ to: '/lots', label: 'Lot 조회', icon: Boxes }, { to: '/trace', label: '셀 추적', icon: Waypoints }] },
  { group: '품질·시스템', items: [
    { to: '/quality', label: '불변식 점검', icon: ShieldCheck },
    { to: '/spc', label: 'SPC 관리도', icon: ChartLine, testId: 'nav-spc' },
    { to: '/as-of', label: '과거 시점', icon: History },
    { to: '/dictionary', label: '데이터 사전', icon: BookOpen },
  ] },
  { group: '안내', items: [{ to: '/settings/gemini', label: 'Gemini 연결', icon: Code2 }, { to: '/help', label: '도움말', icon: LifeBuoy, testId: 'nav-help' }] },
]

/**
 * The help for the screen in view (/help/<article>). Until help has been opened once in this browser, a dot says it is there,
 * so a person new to the screens finds it.
 */
function HelpLink() {
  const loc = useLocation()
  const [seen, setSeen] = useState(() => { try { return localStorage.getItem('help-seen') === '1' } catch { return true } })
  if (loc.pathname.startsWith('/help')) return null
  const slug = articleForPath(loc.pathname)
  return (
    <NavLink to={`/help/${slug}`} data-testid="help-link" onClick={() => setSeen(true)} aria-label="이 화면 도움말"
      className="relative inline-flex h-8 shrink-0 items-center gap-1.5 rounded-md px-2.5 text-[13px] whitespace-nowrap text-muted-foreground transition-colors hover:bg-muted hover:text-foreground">
      <CircleHelp className="size-4" aria-hidden />
      <span className="max-sm:hidden">도움말</span>
      {!seen && <span aria-hidden className="absolute top-1 right-1 size-2 rounded-full bg-primary motion-safe:animate-pulse" />}
    </NavLink>
  )
}

function Mark() {
  return (
    <svg viewBox="0 0 24 24" className="size-7 shrink-0" aria-hidden>
      <rect width="24" height="24" rx="6" fill="var(--sidebar-primary)" />
      <path d="M6 8h12M6 12h7M6 16h12" stroke="#fff" strokeWidth="2" strokeLinecap="round" />
      <circle cx="17" cy="12" r="1.8" fill="#fff" />
    </svg>
  )
}

function Connection() {
  const health = useHealth()
  const ok = health.isSuccess && health.data.status === 'ok'
  return (
    <div className="rounded-xl border bg-surface px-3 py-2.5 text-xs shadow-[0_1px_2px_oklch(0.3_0.02_255/0.05)]">
      <div className="flex items-center gap-2 font-medium text-foreground">
        <StatusDot tone={ok ? 'ok' : health.isPending ? 'idle' : 'crit'} />
        {ok ? 'MES 서버 연결됨' : health.isPending ? '연결 확인 중' : 'MES 서버 응답 없음'}
      </div>
      <p data-testid="virtual-note" className="mt-1 text-muted-foreground">가상 공장 데이터입니다</p>
    </div>
  )
}

/** Lot and cell codes have different shapes; route each to the screen that answers it. */
function GlobalSearch() {
  const [q, setQ] = useState('')
  const navigate = useNavigate()
  const go = () => {
    const code = q.trim().toUpperCase()
    if (!code) return
    navigate(/^(CELL|STACK)-/.test(code) ? `/trace?cell=${encodeURIComponent(code)}` : `/lots/${encodeURIComponent(code)}`)
    setQ('')
  }
  return (
    <form onSubmit={e => { e.preventDefault(); go() }} className="relative w-full max-w-sm">
      <Search className="pointer-events-none absolute top-1/2 left-2.5 size-4 -translate-y-1/2 text-muted-foreground" />
      <input
        value={q}
        onChange={e => setQ(e.target.value)}
        placeholder="lot 또는 셀 코드로 찾기"
        aria-label="lot 또는 셀 코드로 찾기"
        className="h-9 w-full rounded-lg border bg-surface pr-3 pl-8 font-mono text-[13px] outline-none placeholder:font-sans placeholder:text-muted-foreground focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/30"
      />
    </form>
  )
}

function FactoryClock() {
  const o = useOverview()
  return (
    <div className="flex items-center gap-2 text-sm whitespace-nowrap text-muted-foreground" title="마지막 거래가 기록된 공장 시각">
      <Activity className="size-4 text-primary" />
      공장 시각 <span className="font-mono font-medium text-foreground">{o.data ? factoryTime(o.data.asOf) : '–'}</span>
    </div>
  )
}

export function AppShell() {
  const dev = useDevMode()
  const loc = useLocation()
  return (
    <SidebarProvider>
      <Sidebar collapsible="icon" className="border-r">
        <SidebarHeader className="px-3 pt-4 pb-2">
          <div className="flex items-center gap-2.5">
            <Mark />
            <div className="leading-tight group-data-[collapsible=icon]:hidden">
              <div className="text-[15px] font-semibold tracking-tight text-foreground">ProvingLine</div>
              <div className="text-[11px] text-muted-foreground">파우치 셀 1라인 MES</div>
            </div>
          </div>
        </SidebarHeader>
        <SidebarContent>
          {NAV.map(g => (
            <SidebarGroup key={g.group}>
              <SidebarGroupLabel className="text-[11px] font-medium text-muted-foreground/80">{g.group}</SidebarGroupLabel>
              <SidebarGroupContent>
                <SidebarMenu data-testid="nav">
                  {g.items.map(item => {
                    const active = item.end ? loc.pathname === item.to : loc.pathname.startsWith(item.to)
                    return (
                      <SidebarMenuItem key={item.to}>
                        <SidebarMenuButton asChild isActive={active} tooltip={item.label} className="h-9 rounded-lg font-medium text-sidebar-foreground hover:bg-white/70 data-[active=true]:bg-sidebar-accent data-[active=true]:text-sidebar-accent-foreground data-[active=true]:shadow-[0_1px_2px_oklch(0.3_0.02_255/0.08),0_0_0_1px_oklch(0.92_0.005_250)]">
                          <NavLink to={item.to} end={item.end} data-testid={item.testId}>
                            <item.icon />
                            <span>{item.label}</span>
                          </NavLink>
                        </SidebarMenuButton>
                      </SidebarMenuItem>
                    )
                  })}
                </SidebarMenu>
              </SidebarGroupContent>
            </SidebarGroup>
          ))}
        </SidebarContent>
        <SidebarFooter className="gap-2 p-3 group-data-[collapsible=icon]:hidden">
          <button type="button" onClick={dev.toggle} aria-pressed={dev.on} className="flex items-center gap-2 rounded-md px-2 py-1.5 text-xs text-muted-foreground hover:bg-white/70 hover:text-foreground">
            <Code2 className="size-3.5" />
            개발자 보기 {dev.on ? '켜짐' : '꺼짐'}
          </button>
          <Connection />
        </SidebarFooter>
      </Sidebar>
      <SidebarInset className="min-w-0 bg-background">
        <header className="sticky top-0 z-20 flex h-14 items-center gap-3 border-b bg-surface/90 px-4 backdrop-blur supports-[backdrop-filter]:bg-surface/75">
          <SidebarTrigger className="-ml-1" />
          <Separator orientation="vertical" className="h-5" />
          <GlobalSearch />
          <div className="ml-auto flex items-center gap-2"><HelpLink /><CallReviews /><FactoryClock /></div>
        </header>
        <main className="mx-auto w-full max-w-[1600px] min-w-0 px-6 py-6">
          {/* A screen's code is loaded the first time it opens: meanwhile the frame stays and only this area waits. */}
          <Suspense fallback={<ScreenLoading />}>
            <Outlet />
          </Suspense>
        </main>
      </SidebarInset>
    </SidebarProvider>
  )
}

function ScreenLoading() {
  return (
    <div role="status" aria-label="화면을 불러오는 중" className="space-y-4">
      <div className="h-7 w-48 animate-pulse rounded-md bg-muted" />
      <div className="h-4 w-80 animate-pulse rounded-md bg-muted/70" />
      <div className="grid gap-4 pt-2 md:grid-cols-2">
        <div className="h-40 animate-pulse rounded-2xl bg-muted/60" />
        <div className="h-40 animate-pulse rounded-2xl bg-muted/60" />
      </div>
    </div>
  )
}

export function PageHeader({ title, description, actions }: { title: string; description?: React.ReactNode; actions?: React.ReactNode }) {
  return (
    <div className="mb-6 flex flex-wrap items-end justify-between gap-4">
      <div>
        <h1 className="text-[22px] font-semibold tracking-tight">{title}</h1>
        {description && <p className="mt-1 text-sm text-muted-foreground">{description}</p>}
      </div>
      {actions}
    </div>
  )
}
