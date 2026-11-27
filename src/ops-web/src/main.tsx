import { StrictMode, lazy, Suspense } from 'react'
import { createRoot } from 'react-dom/client'
import { BrowserRouter, Route, Routes } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { TooltipProvider } from '@/components/ui/tooltip'
import { AppShell } from '@/components/app-shell'
import { DevModeProvider } from '@/lib/dev-mode'
import OverviewPage from '@/pages/overview'
import './index.css'

const LotPage = lazy(() => import('@/pages/lot'))
const LotSearchPage = lazy(() => import('@/pages/lot-search'))
const TracePage = lazy(() => import('@/pages/trace'))
const QualityPage = lazy(() => import('@/pages/quality'))
const SpcPage = lazy(() => import('@/pages/spc'))
const AsOfPage = lazy(() => import('@/pages/as-of'))
const DictionaryPage = lazy(() => import('@/pages/dictionary'))
const Factory3DPage = lazy(() => import('@/pages/factory-3d'))
const WarehousePage = lazy(() => import('@/pages/warehouse'))
const PagesListPage = lazy(() => import('@/pages/pages-list'))
const PageDetailPage = lazy(() => import('@/pages/page-detail'))
const InboxPage = lazy(() => import('@/pages/inbox'))
const CallDemoPage = lazy(() => import('@/pages/call-demo'))
const OnCallTourPage = lazy(() => import('@/pages/oncall-tour'))
const GeminiSetup = lazy(() => import('@/pages/gemini-setup'))
const HelpPage = lazy(() => import('@/pages/help'))
const NotFound = lazy(() => import('@/pages/not-found'))

const queryClient = new QueryClient({ defaultOptions: { queries: { staleTime: 2_000, refetchOnWindowFocus: false } } })

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <DevModeProvider>
        <TooltipProvider delayDuration={300}>
          <BrowserRouter>
            <Suspense>
              <Routes>
                <Route element={<AppShell />}>
                  <Route index element={<OverviewPage />} />
                  <Route path="factory-3d" element={<Factory3DPage />} />
                  <Route path="warehouse" element={<WarehousePage />} />
                  <Route path="lots" element={<LotSearchPage />} />
                  <Route path="lots/:code" element={<LotPage />} />
                  <Route path="trace" element={<TracePage />} />
                  <Route path="quality" element={<QualityPage />} />
                  <Route path="spc" element={<SpcPage />} />
                  <Route path="as-of" element={<AsOfPage />} />
                  <Route path="dictionary" element={<DictionaryPage />} />
                  <Route path="oncall" element={<PagesListPage />} />
                  <Route path="oncall/inbox" element={<InboxPage />} />
                  <Route path="oncall/call" element={<CallDemoPage />} />
                  <Route path="oncall/tour" element={<OnCallTourPage />} />
                  <Route path="oncall/:id" element={<PageDetailPage />} />
                  <Route path="settings/gemini" element={<GeminiSetup />} />
                  <Route path="help" element={<HelpPage />} />
                  <Route path="help/:slug" element={<HelpPage />} />
                  <Route path="*" element={<NotFound />} />
                </Route>
              </Routes>
            </Suspense>
          </BrowserRouter>
        </TooltipProvider>
      </DevModeProvider>
    </QueryClientProvider>
  </StrictMode>,
)
