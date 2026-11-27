import { useState } from 'react'
import { ChevronRight, Code2 } from 'lucide-react'
import { useDevMode } from '@/lib/dev-mode'

/** The query behind a table. Rendered only in developer view. */
export function SqlNote({ sql, title = '이 표를 만든 SQL', testId }: { sql: string; title?: string; testId?: string }) {
  const { on } = useDevMode()
  const [open, setOpen] = useState(false)
  if (!on) return null
  return (
    <div className="border-t bg-muted/40">
      <button type="button" data-testid={testId ? `${testId}-toggle` : undefined} onClick={() => setOpen(o => !o)} className="flex w-full items-center gap-2 px-4 py-2 text-xs text-muted-foreground hover:text-foreground">
        <Code2 className="size-3.5" />
        {title}
        <ChevronRight className={`ml-auto size-3.5 transition-transform ${open ? 'rotate-90' : ''}`} />
      </button>
      {open && <pre data-testid={testId} className="max-h-72 overflow-auto px-4 pb-3 font-mono text-[11.5px] leading-relaxed text-muted-foreground whitespace-pre-wrap">{sql}</pre>}
    </div>
  )
}
