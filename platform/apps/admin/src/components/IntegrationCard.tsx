import { useRouter } from '@tanstack/react-router'
import { useEffect, useRef, useState } from 'react'
import {
  isUnauthenticated,
  mayHaveGoneThrough,
  type ApiError,
} from '@/api/errors'
import {
  cancelIntegration,
  connectIntegration,
  type Integration,
  type IntegrationStatus,
} from '@/api/integrations'
import { useApiAction } from '@/api/use-api-action'
import { ApiErrorNotice } from '@/components/ApiErrorNotice'
import { CardMessage } from '@/components/CardMessage'
import { DisconnectIntegrationDialog } from '@/components/DisconnectIntegrationDialog'
import { DismissButton } from '@/components/DismissButton'
import { ExternalLink } from '@/components/ExternalLink'
import { StatusIndicator } from '@/components/StatusIndicator'
import { WaitingSteps } from '@/components/WaitingSteps'
import { Button } from '@/components/ui/button'
import { Card, CardContent } from '@/components/ui/card'
import { copyFor, endingMessage, STATUS_DISPLAY } from '@/lib/integration-copy'
import { useIntegration, type LoadedIntegration } from '@/lib/use-integration'

const reportedAtFormat = new Intl.DateTimeFormat(undefined, {
  timeStyle: 'short',
})

type Action = 'connect' | 'reconnect' | 'cancel'

const PENDING_LABELS: Record<Action, string> = {
  connect: 'Connecting…',
  reconnect: 'Reconnecting…',
  cancel: 'Cancelling…',
}

/**
 * An action that failed, and the status it's about. It goes away when the
 * status changes to another one, since it no longer applies.
 */
type Failure = { error: ApiError; action: Action; status: IntegrationStatus }

/** A disconnect's result, which goes away the same way. */
type Disconnected = { revoked: boolean; status: IntegrationStatus }

/**
 * One integration on the Integrations page: its name and status, what that
 * status means, and that status's buttons (Admin API Contract, section 6).
 * The card keeps itself current and changes in place as the status does.
 *
 * Every action's answer is the integration as it is now, which may not be
 * what the action asked for: Connect and Cancel race the owner on the
 * service. The card shows whatever the server answered, and says how a wait
 * ended when it watched one end.
 */
function IntegrationCard({ loaded }: { loaded: LoadedIntegration }) {
  const router = useRouter()
  const {
    integration,
    reportedAt,
    checkError,
    ending,
    clearEnding,
    markUnverified,
    replace,
    refresh,
  } = useIntegration(
    loaded,
    // The route guard asks again and opens login with a way back here.
    () => void router.invalidate(),
  )
  const { id, name } = integration
  const action = useApiAction((which: Action, signal: AbortSignal) =>
    which === 'cancel'
      ? cancelIntegration(id, signal)
      : connectIntegration(id, signal),
  )
  const [running, setRunning] = useState<Action | null>(null)
  const [failure, setFailure] = useState<Failure | null>(null)
  const [disconnecting, setDisconnecting] = useState<Integration | null>(null)
  const [disconnected, setDisconnected] = useState<Disconnected | null>(null)
  const [shownStatus, setShownStatus] = useState(integration.status)
  // Counts requests to move focus once the card has rendered.
  const [focusRequest, setFocusRequest] = useState(0)
  const cardRef = useRef<HTMLDivElement>(null)
  const messageRef = useRef<HTMLParagraphElement>(null)
  // The button an action came from, to go back to if it's still there.
  const focusTarget = useRef<HTMLElement | null>(null)
  // The Disconnect button that opened the dialog, for Cancel to go back to.
  const opener = useRef<HTMLElement | null>(null)
  const justDisconnected = useRef(false)
  const status = useRef(integration.status)

  // The buttons change with the status, so the one the owner was on may be
  // gone. An error or a result about the old status no longer applies.
  if (integration.status !== shownStatus) {
    setShownStatus(integration.status)
    setFocusRequest((count) => count + 1)
    if (failure && failure.status !== integration.status) setFailure(null)
    if (disconnected && disconnected.status !== integration.status) {
      setDisconnected(null)
    }
  }

  useEffect(() => {
    status.current = integration.status
  }, [integration.status])

  // Focus goes back to the button that acted if it's still there, else to
  // what just happened, else to the card's first button. Only from inside
  // the card or from a button that went away: never from elsewhere on the
  // page.
  useEffect(() => {
    const card = cardRef.current
    const acted = focusTarget.current
    focusTarget.current = null
    if (focusRequest === 0 || !card) return
    const active = document.activeElement
    if (active && active !== document.body && !card.contains(active)) return
    const target =
      (acted?.isConnected ? acted : null) ??
      messageRef.current ??
      card.querySelector<HTMLElement>('button:not(:disabled)')
    target?.focus()
  }, [focusRequest])

  function requestFocus(target: HTMLElement | null = null) {
    focusTarget.current = target
    setFocusRequest((count) => count + 1)
  }

  async function act(which: Action, button: HTMLElement) {
    if (action.pending) return
    setRunning(which)
    setFailure(null)
    setDisconnected(null)
    clearEnding()
    const result = await action.run(which)
    if (result.status === 'cancelled') return
    // A disabled button loses focus; it gets it back if it's still there.
    requestFocus(button)
    if (result.status === 'success') {
      replace(result.data.integration)
      return
    }
    const { error } = result
    // The guard asks again: a session that ended opens login, and a session
    // that's fine stays here to show the error.
    if (isUnauthenticated(error)) await router.invalidate()
    if (error.code === 'integration_connected') {
      // Connected elsewhere meanwhile: the error explains the change the
      // check is about to show.
      setFailure({ error, action: which, status: 'connected' })
      refresh()
      return
    }
    setFailure({ error, action: which, status: status.current })
  }

  function dismiss(clear: () => void) {
    clear()
    requestFocus()
  }

  function openDisconnect(button: HTMLElement) {
    opener.current = button
    setDisconnecting(integration)
  }

  const copy = copyFor(integration)
  const account = integration.account?.name ?? ''
  const display = STATUS_DISPLAY[integration.status]
  const stale = checkError !== null && checkError !== undefined
  const asOf = reportedAtFormat.format(reportedAt)
  const message = ending ? endingMessage(ending, name) : null
  const label = (which: Action, idle: string) =>
    action.pending && running === which ? PENDING_LABELS[which] : idle
  const busy = (which: Action) => action.pending && running === which

  return (
    <>
      <Card ref={cardRef} className="gap-0 py-5">
        <CardContent className="grid gap-4 px-5">
          <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1">
            {/* Sized like Home's card titles, below the page title. */}
            <h2 className="text-base font-medium">{name}</h2>
            {/* A failed check can't vouch for the status, so it isn't green. */}
            {stale && integration.status !== 'waiting' ? (
              <StatusIndicator tone="neutral">
                {display.label} as of {asOf}
              </StatusIndicator>
            ) : (
              <StatusIndicator tone={display.tone}>
                {display.label}
              </StatusIndicator>
            )}
          </div>
          {integration.status === 'not_connected' &&
            (copy.about || copy.access) && (
              <div className="grid gap-2">
                {copy.about && <p>{copy.about}</p>}
                {copy.access && (
                  <p className="text-muted-foreground text-sm">{copy.access}</p>
                )}
              </div>
            )}
          {integration.status === 'waiting' && integration.waiting && (
            <>
              <WaitingSteps name={name} waiting={integration.waiting} />
              {copy.waitingAccess && (
                <p className="text-muted-foreground text-sm">
                  {copy.waitingAccess}
                </p>
              )}
            </>
          )}
          {integration.status === 'connected' && (
            <p>{copy.connected(account)}</p>
          )}
          {integration.status === 'needs_attention' && (
            <p>{copy.needsAttention(account)}</p>
          )}
          <div className="flex flex-wrap items-center gap-x-4 gap-y-3">
            {integration.status === 'not_connected' && (
              <Button
                disabled={action.pending}
                pending={busy('connect')}
                onClick={(event) => void act('connect', event.currentTarget)}
              >
                {label('connect', `Connect ${name}`)}
              </Button>
            )}
            {integration.status === 'waiting' && (
              <Button
                variant="secondary"
                disabled={action.pending}
                pending={busy('cancel')}
                onClick={(event) => void act('cancel', event.currentTarget)}
              >
                {label('cancel', 'Cancel')}
              </Button>
            )}
            {integration.status === 'needs_attention' && (
              <Button
                disabled={action.pending}
                pending={busy('reconnect')}
                onClick={(event) => void act('reconnect', event.currentTarget)}
              >
                {label('reconnect', 'Reconnect')}
              </Button>
            )}
            {(integration.status === 'connected' ||
              integration.status === 'needs_attention') && (
              <Button
                variant="secondary"
                disabled={action.pending}
                onClick={(event) => openDisconnect(event.currentTarget)}
              >
                Disconnect
              </Button>
            )}
            {copy.help && (
              <ExternalLink href={copy.help.href} className="text-sm">
                {copy.help.label}
              </ExternalLink>
            )}
          </div>
          {disconnected ? (
            <CardMessage
              ref={messageRef}
              tone={disconnected.revoked ? 'success' : 'warning'}
              onDismiss={() => dismiss(() => setDisconnected(null))}
            >
              {disconnected.revoked ? (
                `${name} disconnected.`
              ) : (
                <>
                  Mosaic deleted its access, but {name} didn't confirm the
                  revoke.{' '}
                  {copy.revokeByHand ? (
                    <>
                      Remove Mosaic in{' '}
                      <ExternalLink href={copy.revokeByHand.href}>
                        {copy.revokeByHand.label}
                      </ExternalLink>{' '}
                      to be sure.
                    </>
                  ) : (
                    `Remove Mosaic on ${name} to be sure.`
                  )}
                </>
              )}
            </CardMessage>
          ) : (
            message && (
              <CardMessage
                ref={messageRef}
                tone={message.tone}
                onDismiss={() => dismiss(clearEnding)}
              >
                {message.text}
              </CardMessage>
            )
          )}
          {failure && (
            <ApiErrorNotice
              error={failure.error}
              action={
                <DismissButton
                  label="Dismiss error"
                  onClick={() => dismiss(() => setFailure(null))}
                />
              }
            >
              {mayHaveGoneThrough(failure.error) && (
                <p>
                  {failure.action === 'cancel'
                    ? "The server didn't confirm the cancel. Try again."
                    : "The server didn't confirm. Connecting again is safe and reuses the same code."}
                </p>
              )}
            </ApiErrorNotice>
          )}
          <ApiErrorNotice error={checkError}>
            {integration.status === 'waiting' && (
              <p>Still waiting as of {asOf}. This page keeps trying.</p>
            )}
          </ApiErrorNotice>
        </CardContent>
      </Card>
      <DisconnectIntegrationDialog
        integration={disconnecting}
        onClose={(failure) => {
          setDisconnecting(null)
          // It may have gone through, so the card can't vouch for the
          // status until the next check answers.
          if (failure && mayHaveGoneThrough(failure)) markUnverified(failure)
        }}
        onDisconnected={(result) => {
          justDisconnected.current = true
          setFailure(null)
          clearEnding()
          setDisconnected({
            revoked: result.revoked,
            status: result.integration.status,
          })
          replace(result.integration)
          setDisconnecting(null)
        }}
        onCloseAutoFocus={(event) => {
          // After a disconnect, the result; after Cancel, the button that
          // opened it. A check may have replaced that button meanwhile; then
          // Radix decides.
          const target = justDisconnected.current
            ? messageRef.current
            : opener.current
          justDisconnected.current = false
          opener.current = null
          if (!target?.isConnected) return
          event.preventDefault()
          target.focus()
        }}
      />
    </>
  )
}

export { IntegrationCard }
