import { CircleCheck, Info, TriangleAlert } from 'lucide-react'
import type { ReactNode, Ref } from 'react'
import { cn } from 'cn'
import { DismissButton } from '@/components/DismissButton'
import type { MessageTone } from '@/lib/integration-copy'

const toneClasses: Record<MessageTone, string> = {
  success: 'border-success bg-success/10',
  neutral: 'border-border bg-surface-raised',
  warning: 'border-warning bg-warning/10',
}

const toneIcons = {
  success: (
    <CircleCheck aria-hidden="true" className="text-success size-5 shrink-0" />
  ),
  neutral: (
    <Info
      aria-hidden="true"
      className="text-muted-foreground size-5 shrink-0"
    />
  ),
  warning: (
    <TriangleAlert
      aria-hidden="true"
      className="text-warning size-5 shrink-0"
    />
  ),
} satisfies Record<MessageTone, ReactNode>

/**
 * What just happened to a card, such as how a wait ended. It takes focus
 * when it appears, since the button the owner was on may be gone, and
 * stays until dismissed or the next action.
 */
function CardMessage({
  tone,
  children,
  onDismiss,
  ref,
}: {
  tone: MessageTone
  children: ReactNode
  onDismiss: () => void
  ref?: Ref<HTMLParagraphElement>
}) {
  return (
    <p
      ref={ref}
      tabIndex={-1}
      className={cn(
        'flex items-center gap-3 rounded-md border px-4 py-3',
        toneClasses[tone],
      )}
    >
      {toneIcons[tone]}
      <span className="min-w-0 flex-1">{children}</span>
      <DismissButton label="Dismiss message" onClick={onDismiss} />
    </p>
  )
}

export { CardMessage }
