import { ExternalLink as ExternalLinkIcon } from 'lucide-react'
import type { ReactNode } from 'react'
import { cn } from 'cn'

/**
 * A link to another site, opened in a new tab so this page keeps running.
 * Screen readers hear that it opens a new tab; sighted users see the icon.
 */
function ExternalLink({
  href,
  children,
  className,
}: {
  href: string
  children: ReactNode
  className?: string
}) {
  return (
    <a
      href={href}
      target="_blank"
      rel="noopener noreferrer"
      className={cn(
        'inline-flex items-center gap-1 font-medium underline underline-offset-4',
        className,
      )}
    >
      {children}
      <ExternalLinkIcon aria-hidden="true" className="size-3.5 shrink-0" />{' '}
      <span className="sr-only">(opens in a new tab)</span>
    </a>
  )
}

export { ExternalLink }
