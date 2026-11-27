import { Link } from 'react-router'
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip'
import { GLOSSARY } from '@/help/articles'
import { cn } from '@/lib/utils'

/** The first sentence of a glossary entry: the one line a tooltip shows. */
const firstSentence = (body: string) => body.split(/(?<=\.)\s/)[0] ?? body

/**
 * A word of the factory with its one-line explanation (the help glossary entry `id`, src/help/articles.ts, or a `tip` written at the place of use). Hover or focus shows the line;
 * the line ends with a way to the full help article when the entry has one.
 */
export function Term({ id, tip, children, className }: { id?: string; tip?: string; children: React.ReactNode; className?: string }) {
  const g = id ? GLOSSARY.find(x => x.id === id) : undefined
  const line = tip ?? (g ? firstSentence(g.body) : null)
  if (!line) return <>{children}</>
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <span tabIndex={0} data-term={id ?? 'tip'} className={cn('cursor-help underline decoration-muted-foreground/50 decoration-dotted underline-offset-4 focus-visible:ring-3 focus-visible:ring-ring/40 focus-visible:outline-none', className)}>{children}</span>
      </TooltipTrigger>
      <TooltipContent side="top" className="block max-w-72 text-[12.5px] leading-snug">
        {line}
        {g?.see && <Link to={`/help/${g.see}`} className="mt-1 block text-[11.5px] underline opacity-80">도움말에서 더 보기</Link>}
      </TooltipContent>
    </Tooltip>
  )
}
