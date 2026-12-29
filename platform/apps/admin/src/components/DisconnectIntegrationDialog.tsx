import { useRouter } from '@tanstack/react-router'
import { useEffect, useRef, useState } from 'react'
import { mayHaveGoneThrough, type ApiError } from '@/api/errors'
import {
  disconnectIntegration,
  type DisconnectResult,
  type Integration,
} from '@/api/integrations'
import { useApiAction } from '@/api/use-api-action'
import { ApiErrorNotice } from '@/components/ApiErrorNotice'
import { Button } from '@/components/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { copyFor } from '@/lib/integration-copy'

/**
 * Confirms a disconnect, which can't be undone from here: connecting again
 * means approving Mosaic on the service again. Built like the dialog that
 * removes a device. What it says depends on the status it opened from: a
 * connected account gets a revoke (and, for GitHub, an email to the owner),
 * while one that needs attention has nothing left to revoke.
 */
function DisconnectIntegrationDialog({
  integration,
  onClose,
  onDisconnected,
  onCloseAutoFocus,
}: {
  integration: Integration | null
  /** Closed without a disconnect; `failure` is the last try's error, if any. */
  onClose: (failure: ApiError | null) => void
  onDisconnected: (result: DisconnectResult) => void
  onCloseAutoFocus: (event: Event) => void
}) {
  const router = useRouter()
  const { run, pending } = useApiAction(disconnectIntegration)
  const [failure, setFailure] = useState<ApiError | null>(null)
  const confirmRef = useRef<HTMLButtonElement>(null)
  // Keeps the words while the dialog closes.
  const [shown, setShown] = useState(integration)
  if (integration && integration !== shown) setShown(integration)

  function close() {
    if (pending) return
    setFailure(null)
    onClose(failure)
  }

  async function disconnect() {
    if (!integration || pending) return
    setFailure(null)
    const result = await run(integration.id)
    if (result.status === 'cancelled') return
    if (result.status === 'success') {
      onDisconnected(result.data)
      return
    }
    if (result.error.code === 'unauthenticated') {
      // Login opens with a way back. If the session turns out fine after
      // all, the dialog stays and says so.
      await router.invalidate()
    }
    setFailure(result.error)
  }

  // The pending button lost focus when it was disabled; give it back so the
  // owner can retry from the keyboard.
  useEffect(() => {
    if (failure) confirmRef.current?.focus()
  }, [failure])

  const name = shown?.name ?? ''
  const account = shown?.account?.name ?? ''
  const words = shown ? copyFor(shown).disconnect : null
  const description =
    shown?.status === 'needs_attention'
      ? words?.needsAttention(account)
      : words?.connected(account)

  return (
    <Dialog
      open={integration !== null}
      onOpenChange={(open) => {
        if (!open) close()
      }}
    >
      <DialogContent
        role="alertdialog"
        showCloseButton={false}
        onCloseAutoFocus={onCloseAutoFocus}
        // A confirmation closes only through its buttons or Escape.
        onInteractOutside={(event) => event.preventDefault()}
      >
        <DialogHeader>
          {/* No close button to make room for, so no right padding. */}
          <DialogTitle className="pr-0">Disconnect {name}?</DialogTitle>
          <DialogDescription>{description}</DialogDescription>
        </DialogHeader>
        <ApiErrorNotice error={failure}>
          {failure && mayHaveGoneThrough(failure) && (
            <p>The server didn't confirm the disconnect. Try again.</p>
          )}
        </ApiErrorNotice>
        <DialogFooter>
          {/* First, so it has focus when the dialog opens. */}
          <Button variant="secondary" disabled={pending} onClick={close}>
            Cancel
          </Button>
          <Button
            ref={confirmRef}
            variant="destructive"
            pending={pending}
            onClick={() => void disconnect()}
          >
            {pending ? 'Disconnecting…' : 'Disconnect'}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

export { DisconnectIntegrationDialog }
