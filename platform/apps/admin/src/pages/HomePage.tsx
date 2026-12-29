import { getRouteApi, Link, useRouter } from '@tanstack/react-router'
import { Bell, Monitor, Plug } from 'lucide-react'
import type { ReactNode } from 'react'
import type { Device } from '@/api/devices'
import { isCodeWaiting, type Integration } from '@/api/integrations'
import { EmptyState } from '@/components/EmptyState'
import { PageHeader } from '@/components/PageHeader'
import { StatusIndicator, type StatusTone } from '@/components/StatusIndicator'
import {
  Card,
  CardContent,
  CardDescription,
  CardHeader,
} from '@/components/ui/card'
import { useDeviceList } from '@/lib/use-device-list'
import { copyFor, STATUS_DISPLAY } from '@/lib/integration-copy'
import { useIntegration, type LoadedIntegration } from '@/lib/use-integration'

const route = getRouteApi('/app/')

const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' })
const reportedAtFormat = new Intl.DateTimeFormat(undefined, {
  timeStyle: 'short',
})

function HomePage() {
  const { integrations, loadedAt } = route.useLoaderData()

  return (
    <>
      <PageHeader title="Welcome" documentTitle="Home" />
      <div className="flex flex-wrap gap-4">
        <DeviceCard />
        {integrations.map((integration) => (
          <IntegrationSummary
            key={integration.id}
            loaded={{ integration, loadedAt }}
          />
        ))}
        {/* A placeholder until the second integration (M5) exists. */}
        <ConnectionCard
          label="Second integration"
          icon={Plug}
          tone="neutral"
          status="Not connected"
          detail="No second service is connected."
        />
      </div>
      <Card>
        <CardHeader>
          <h2 className="text-heading">Recent notifications</h2>
          <CardDescription>Sent to your device</CardDescription>
        </CardHeader>
        <CardContent>
          <EmptyState
            icon={Bell}
            title="No notifications yet"
            description="Notifications sent to your device will show up here."
            headingLevel={3}
          />
        </CardContent>
      </Card>
    </>
  )
}

/**
 * The paired devices at a glance, kept current like the Devices page: every
 * 10 seconds while the tab is visible, and when the owner comes back to it.
 * While checks fail it keeps the last report but stops showing it as live.
 */
function DeviceCard() {
  const router = useRouter()
  const { devices, reportedAt, refreshError } = useDeviceList(
    route.useLoaderData(),
    () => {
      // The route guard asks again and opens login with a way back here.
      void router.invalidate()
    },
  )
  const online = devices.filter((device) => device.connected).length
  const stale = refreshError !== null && refreshError !== undefined
  const staleNote = stale && <StaleNote reportedAt={reportedAt} />

  if (devices.length === 0) {
    return (
      <ConnectionCard
        label="Device"
        icon={Monitor}
        tone="neutral"
        status="Not paired"
        detail="No device is paired with this server."
        note={staleNote}
        link={<CardLink to="/devices/pair">Pair a device</CardLink>}
      />
    )
  }
  const [only] = devices
  return (
    <ConnectionCard
      label="Device"
      icon={Monitor}
      tone={online > 0 && !stale ? 'success' : 'neutral'}
      status={
        devices.length === 1
          ? online > 0
            ? 'Online'
            : 'Offline'
          : `${online} of ${devices.length} online`
      }
      detail={
        devices.length === 1 && only ? (
          <PairedDevice device={only} />
        ) : (
          `${devices.length} devices are paired with this server.`
        )
      }
      note={staleNote}
      link={<CardLink to="/devices">View devices</CardLink>}
    />
  )
}

/**
 * One integration at a glance, kept current like its card on Integrations:
 * every 5 seconds while waiting, every 30 otherwise. Everything it offers
 * happens on the Integrations page, so it only links there. While checks
 * fail it keeps the last report but stops showing it as live.
 */
function IntegrationSummary({ loaded }: { loaded: LoadedIntegration }) {
  const router = useRouter()
  const { integration, reportedAt, checkError } = useIntegration(
    loaded,
    // The route guard asks again and opens login with a way back here.
    () => void router.invalidate(),
  )
  const display = STATUS_DISPLAY[integration.status]
  const stale = checkError !== null && checkError !== undefined
  const { detail, link } = summarize(integration)

  return (
    <ConnectionCard
      label={integration.name}
      icon={copyFor(integration).icon}
      tone={stale ? 'neutral' : display.tone}
      status={display.label}
      detail={detail}
      note={stale && <StaleNote reportedAt={reportedAt} />}
      link={<CardLink to="/integrations">{link}</CardLink>}
    />
  )
}

function summarize(integration: Integration): {
  detail: string
  link: string
} {
  const { name } = integration
  switch (integration.status) {
    case 'not_connected':
      return {
        detail: `${name} isn't connected to this server.`,
        link: `Connect ${name}`,
      }
    case 'waiting':
      return {
        detail:
          integration.waiting && isCodeWaiting(integration.waiting)
            ? `Waiting for the code to be entered on ${name}.`
            : `Waiting for you to finish on ${name}.`,
        link: 'Finish connecting',
      }
    case 'connected':
      return {
        detail: `Connected as ${integration.account?.name ?? ''}.`,
        link: 'View integrations',
      }
    case 'needs_attention':
      return {
        detail: `${name} stopped accepting Mosaic's access.`,
        link: 'Reconnect',
      }
  }
}

/** A card's report while checks fail: kept, but no longer live. */
function StaleNote({ reportedAt }: { reportedAt: number }) {
  return (
    <p className="text-warning text-sm">
      Can't reach the server. This is what it last reported, at{' '}
      {reportedAtFormat.format(reportedAt)}.
    </p>
  )
}

/** Devices have no names yet, so "Mosaic" plus the ID, as on Devices. */
function PairedDevice({ device }: { device: Device }) {
  return (
    <>
      Mosaic {device.id}, paired{' '}
      <time dateTime={device.pairedAt}>
        {dateFormat.format(new Date(device.pairedAt))}
      </time>
      .
    </>
  )
}

function ConnectionCard({
  label,
  icon: Icon,
  tone,
  status,
  detail,
  note,
  link,
}: {
  label: string
  icon: typeof Monitor
  tone: StatusTone
  status: string
  detail: ReactNode
  note?: ReactNode
  link?: ReactNode
}) {
  return (
    <Card className="min-w-0 flex-[1_1_240px] py-5">
      <CardContent className="grid gap-3 px-5">
        <h2 className="flex items-center gap-2 text-base font-medium">
          <Icon aria-hidden="true" className="text-muted-foreground size-5" />
          {label}
        </h2>
        <StatusIndicator tone={tone}>{status}</StatusIndicator>
        <p className="text-muted-foreground text-sm">{detail}</p>
        {note}
        {link}
      </CardContent>
    </Card>
  )
}

function CardLink({
  to,
  children,
}: {
  to: '/devices' | '/devices/pair' | '/integrations'
  children: ReactNode
}) {
  return (
    <Link
      to={to}
      // The padding makes a 44px target without adding height.
      className="-my-3 justify-self-start py-3 text-sm font-medium underline underline-offset-4"
    >
      {children}
    </Link>
  )
}

export { HomePage }
