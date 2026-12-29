import { getRouteApi } from '@tanstack/react-router'
import { IntegrationCard } from '@/components/IntegrationCard'
import { PageHeader } from '@/components/PageHeader'

const route = getRouteApi('/app/integrations')

/** Every integration the server supports, in its order, GitHub first. */
function IntegrationsPage() {
  const { integrations, loadedAt } = route.useLoaderData()

  return (
    <>
      <PageHeader
        title="Integrations"
        description="Services Mosaic watches for you, so their activity shows up on your Mosaic."
      />
      <div className="grid gap-4">
        {integrations.map((integration) => (
          <IntegrationCard
            key={integration.id}
            loaded={{ integration, loadedAt }}
          />
        ))}
      </div>
    </>
  )
}

export { IntegrationsPage }
