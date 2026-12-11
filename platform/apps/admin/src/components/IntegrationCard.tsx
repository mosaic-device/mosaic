import { useRouter } from '@tanstack/react-router'
import { ExternalLink } from '@/components/ExternalLink'
import { StatusIndicator } from '@/components/StatusIndicator'
import { WaitingSteps } from '@/components/WaitingSteps'
import { Button } from '@/components/ui/button'
import { Card, CardContent } from '@/components/ui/card'
import { copyFor, STATUS_DISPLAY } from '@/lib/integration-copy'
import { useIntegration, type LoadedIntegration } from '@/lib/use-integration'

/**
 * One integration on the Integrations page: its name and status, what that
 * status means, and that status's buttons (Admin API Contract, section 6).
 * The card keeps itself current and changes in place as the status does.
 */
function IntegrationCard({ loaded }: { loaded: LoadedIntegration }) {
  const router = useRouter()
  const { integration } = useIntegration(
    loaded,
    // The route guard asks again and opens login with a way back here.
    () => void router.invalidate(),
  )
  const copy = copyFor(integration)
  const { name } = integration
  const account = integration.account?.name ?? ''
  const status = STATUS_DISPLAY[integration.status]

  return (
    <Card className="gap-0 py-5">
      <CardContent className="grid gap-4 px-5">
        <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1">
          {/* Sized like Home's card titles, below the page title. */}
          <h2 className="text-base font-medium">{name}</h2>
          <StatusIndicator tone={status.tone}>{status.label}</StatusIndicator>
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
        {integration.status === 'connected' && <p>{copy.connected(account)}</p>}
        {integration.status === 'needs_attention' && (
          <p>{copy.needsAttention(account)}</p>
        )}
        <div className="flex flex-wrap items-center gap-x-4 gap-y-3">
          {integration.status === 'not_connected' && (
            <Button>Connect {name}</Button>
          )}
          {integration.status === 'waiting' && (
            <Button variant="secondary">Cancel</Button>
          )}
          {integration.status === 'needs_attention' && (
            <Button>Reconnect</Button>
          )}
          {(integration.status === 'connected' ||
            integration.status === 'needs_attention') && (
            <Button variant="secondary">Disconnect</Button>
          )}
          {copy.help && (
            <ExternalLink href={copy.help.href} className="text-sm">
              {copy.help.label}
            </ExternalLink>
          )}
        </div>
      </CardContent>
    </Card>
  )
}

export { IntegrationCard }
