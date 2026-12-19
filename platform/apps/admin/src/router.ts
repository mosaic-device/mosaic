import {
  createRootRouteWithContext,
  createRoute,
  createRouter,
  Outlet,
  redirect,
  type RouterHistory,
} from '@tanstack/react-router'
import { getSession, getSetupStatus } from '@/api/auth'
import { listDevices } from '@/api/devices'
import { isUnauthenticated } from '@/api/errors'
import { listIntegrations, type Integration } from '@/api/integrations'
import { PageError } from '@/components/PageError'
import { PageLoading } from '@/components/PageLoading'
import { PublicPageLoading } from '@/components/PublicPageLoading'
import { AppShell } from '@/components/shell/AppShell'
import { PublicLayout } from '@/components/shell/PublicLayout'
import {
  SessionCheckError,
  SessionCheckLoading,
} from '@/components/shell/SessionCheck'
import { DevPreview } from '@/DevPreview'
import type { LoadedDevices } from '@/lib/use-device-list'
import { returnPathFor, safeReturnPath } from '@/lib/return-path'
import { DevicesPage } from '@/pages/DevicesPage'
import { HomePage } from '@/pages/HomePage'
import { IntegrationsPage } from '@/pages/IntegrationsPage'
import { LoginPage } from '@/pages/LoginPage'
import { NotFoundPage } from '@/pages/NotFoundPage'
import { PairDevicePage } from '@/pages/PairDevicePage'
import { SettingsPage } from '@/pages/SettingsPage'
import { SetupPage } from '@/pages/SetupPage'

/**
 * Whether this tab has been signed in, so login can say the session ended
 * instead of looking like a first visit. Logout clears it.
 */
class SignInMemory {
  #wasSignedIn = false

  get wasSignedIn() {
    return this.#wasSignedIn
  }

  signedIn() {
    this.#wasSignedIn = true
  }

  signedOut() {
    this.#wasSignedIn = false
  }
}

type RouterContext = { auth: SignInMemory }

/**
 * - `setup: 'complete'`: setup was tried after it was already done.
 * - `redirect`: the page to open after login, always a path inside the app.
 * - `session: 'ended'`: this tab was signed in and the session is gone.
 */
type LoginSearch = { setup?: 'complete'; redirect?: string; session?: 'ended' }

/**
 * Sends a visitor without a session to login, with a way back to `href`.
 * Login says the session ended when this tab had been signed in.
 */
function loginRedirect(auth: SignInMemory, href: string) {
  const search: LoginSearch = {}
  const returnPath = returnPathFor(href)
  if (returnPath) search.redirect = returnPath
  if (auth.wasSignedIn) search.session = 'ended'
  auth.signedOut()
  return redirect({ to: '/login', search })
}

const rootRoute = createRootRouteWithContext<RouterContext>()({
  component: Outlet,
})

// Setup and login render here, outside the signed-in shell. Each asks the
// server whether an admin exists and sends the visitor to the right one.
const publicRoute = createRoute({
  getParentRoute: () => rootRoute,
  id: 'public',
  component: PublicLayout,
})
const setupRoute = createRoute({
  getParentRoute: () => publicRoute,
  path: 'setup',
  loader: async ({ abortController }) => {
    const { setupRequired } = await getSetupStatus(abortController.signal)
    if (!setupRequired) {
      throw redirect({
        to: '/login',
        search: { setup: 'complete' },
        replace: true,
      })
    }
  },
  pendingComponent: PublicPageLoading,
  component: SetupPage,
})
const loginRoute = createRoute({
  getParentRoute: () => publicRoute,
  path: 'login',
  // Every key is set, even to undefined: the root route passes the raw search
  // through, so a key left out would keep its unchecked value.
  validateSearch: (search: Record<string, unknown>): LoginSearch => ({
    setup: search.setup === 'complete' ? 'complete' : undefined,
    redirect: safeReturnPath(search.redirect),
    session: search.session === 'ended' ? 'ended' : undefined,
  }),
  loaderDeps: ({ search }) => ({ returnPath: search.redirect }),
  loader: async ({ abortController, deps }) => {
    const { setupRequired } = await getSetupStatus(abortController.signal)
    if (setupRequired) throw redirect({ to: '/setup', replace: true })
    // Someone already signed in skips the form.
    try {
      await getSession(abortController.signal)
    } catch (error) {
      if (isUnauthenticated(error)) return
      throw error
    }
    throw redirect({ href: deps.returnPath ?? '/', replace: true })
  },
  pendingComponent: PublicPageLoading,
  component: LoginPage,
})

const appRoute = createRoute({
  getParentRoute: () => rootRoute,
  id: 'app',
  // Asks on every navigation: the session cookie is HttpOnly, so the server
  // is the only one who knows whether it still works.
  beforeLoad: async ({ context, location, abortController }) => {
    try {
      const session = await getSession(abortController.signal)
      context.auth.signedIn()
      return { session }
    } catch (error) {
      if (!isUnauthenticated(error)) throw error
      throw loginRedirect(context.auth, location.href)
    }
  },
  pendingComponent: SessionCheckLoading,
  errorComponent: SessionCheckError,
  component: AppShell,
})
/**
 * The paired devices for Home and Devices. A `401` goes to login with a way
 * back, like the guard; any other failure shows the error page.
 */
async function loadDevices({
  abortController,
  context,
  location,
}: {
  abortController: AbortController
  context: RouterContext
  location: { href: string }
}): Promise<LoadedDevices> {
  try {
    const { devices } = await listDevices(abortController.signal)
    return { devices, loadedAt: Date.now() }
  } catch (error) {
    if (isUnauthenticated(error)) {
      throw loginRedirect(context.auth, location.href)
    }
    throw error
  }
}

export type LoadedHome = LoadedDevices & { integrations: Integration[] }

/**
 * Home's devices, then its integrations, one after the other so each card
 * starts from a fresh answer. Either failing fails the page, as on Devices.
 */
async function loadHome(
  args: Parameters<typeof loadDevices>[0],
): Promise<LoadedHome> {
  const devices = await loadDevices(args)
  const { integrations } = await loadIntegrations(args)
  return { ...devices, integrations }
}

const homeRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/',
  loader: loadHome,
  gcTime: 0,
  component: HomePage,
})
const devicesRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'devices',
  loader: loadDevices,
  // Each visit loads a fresh list, so a device removed on an earlier visit
  // can't flash back from the cache.
  gcTime: 0,
  component: DevicesPage,
})
export type LoadedIntegrations = {
  integrations: Integration[]
  loadedAt: number
}

/**
 * Every integration, for Home and Integrations. A `401` goes to login with a
 * way back, like the guard; any other failure shows the error page.
 */
async function loadIntegrations({
  abortController,
  context,
  location,
}: {
  abortController: AbortController
  context: RouterContext
  location: { href: string }
}): Promise<LoadedIntegrations> {
  try {
    const { integrations } = await listIntegrations(abortController.signal)
    return { integrations, loadedAt: Date.now() }
  } catch (error) {
    if (isUnauthenticated(error)) {
      throw loginRedirect(context.auth, location.href)
    }
    throw error
  }
}

const integrationsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'integrations',
  loader: loadIntegrations,
  // Each visit loads afresh, so an old status can't flash from the cache.
  gcTime: 0,
  component: IntegrationsPage,
})
const pairDeviceRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'devices/pair',
  component: PairDevicePage,
})
const settingsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: 'settings',
  component: SettingsPage,
})
const notFoundRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '$',
  component: NotFoundPage,
})

const previewRoutes = import.meta.env.DEV
  ? [
      createRoute({
        getParentRoute: () => rootRoute,
        path: '/dev/components',
        component: DevPreview,
      }),
    ]
  : []

const routeTree = rootRoute.addChildren([
  publicRoute.addChildren([setupRoute, loginRoute]),
  appRoute.addChildren([
    homeRoute,
    devicesRoute,
    pairDeviceRoute,
    integrationsRoute,
    settingsRoute,
    notFoundRoute,
  ]),
  ...previewRoutes,
])

function createAppRouter(options: { history?: RouterHistory } = {}) {
  return createRouter({
    routeTree,
    history: options.history,
    context: { auth: new SignInMemory() },
    defaultPendingComponent: PageLoading,
    defaultErrorComponent: PageError,
  })
}

type AppRouter = ReturnType<typeof createAppRouter>

declare module '@tanstack/react-router' {
  interface Register {
    router: AppRouter
  }
}

export { createAppRouter, type AppRouter }
