import { useEffect, useState } from 'react'
import { isCodeWaiting, type IntegrationWaiting } from '@/api/integrations'
import { ExternalLink } from '@/components/ExternalLink'
import { Button } from '@/components/ui/button'
import { formatClock, useSecondsUntil } from '@/lib/use-seconds-until'

/** How long "Copied" stays on the button. */
const COPIED_MS = 2000

/**
 * What the owner does to finish connecting. For a code: where to go, the
 * code and the time left. For a way this app doesn't know: finish on the
 * service. The countdown runs on the browser's clock and isn't read out
 * each second; the server's status decides when the wait is over.
 */
function WaitingSteps({
  name,
  waiting,
}: {
  name: string
  waiting: IntegrationWaiting
}) {
  const secondsLeft = useSecondsUntil(waiting.expiresAt)

  if (!isCodeWaiting(waiting)) {
    return (
      <div className="grid gap-2">
        <p>
          Finish connecting on {name}, then come back here. This page updates by
          itself.
        </p>
        <p className="text-muted-foreground text-sm">
          {secondsLeft > 0
            ? `This ends in ${formatClock(secondsLeft)}.`
            : 'The wait has ended. Checking with the server…'}
        </p>
      </div>
    )
  }

  return (
    <div className="grid gap-3">
      <ol className="grid list-decimal gap-3 pl-5">
        <li>
          Open{' '}
          <ExternalLink href={waiting.url}>
            {waiting.url.replace(/^https:\/\//, '')}
          </ExternalLink>
        </li>
        <li>
          <div className="flex flex-wrap items-center gap-x-3 gap-y-2">
            Enter this code:
            <span className="text-heading font-mono tracking-wider">
              {waiting.code}
            </span>
            <CopyButton text={waiting.code} />
          </div>
        </li>
        <li>Approve Mosaic. This page updates by itself.</li>
      </ol>
      <p className="text-muted-foreground text-sm">
        {secondsLeft > 0
          ? `The code expires in ${formatClock(secondsLeft)}.`
          : 'The code has expired. Checking with the server…'}
      </p>
    </div>
  )
}

/**
 * Copies the code, then says "Copied" for a moment. Left out where the
 * browser has no clipboard; the code is on screen to type either way.
 */
function CopyButton({ text }: { text: string }) {
  const [copied, setCopied] = useState(false)

  useEffect(() => {
    if (!copied) return
    const timer = setTimeout(() => setCopied(false), COPIED_MS)
    return () => clearTimeout(timer)
  }, [copied])

  if (typeof navigator.clipboard?.writeText !== 'function') return null

  return (
    <>
      <Button
        variant="secondary"
        size="sm"
        onClick={() => {
          navigator.clipboard.writeText(text).then(
            () => setCopied(true),
            // Refused: nothing to undo, and the code is still on screen.
            () => {},
          )
        }}
      >
        {copied ? (
          'Copied'
        ) : (
          <>
            Copy <span className="sr-only">code</span>
          </>
        )}
      </Button>
      <span role="status" className="sr-only">
        {copied ? 'Code copied' : ''}
      </span>
    </>
  )
}

export { WaitingSteps }
