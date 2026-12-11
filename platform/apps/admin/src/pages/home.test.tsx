import { act, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { REFRESH_MS } from '@/lib/use-device-list'
import {
  jsonResponse,
  problemResponse,
  sessionResponse,
  stubFetch,
  unauthenticatedResponse,
} from '@/test/fetch-stub'
import { github, integrationsResponse } from '@/test/integrations'
import { renderAppAt } from '@/test/render-app'

// Examples from the Admin API Contract, section 5.
const online = { id: 3, pairedAt: '2026-11-06T18:30:00Z', connected: true }
const offline = { id: 5, pairedAt: '2026-11-14T20:12:00Z', connected: false }
const list = (...devices: object[]) => jsonResponse({ devices })

/** Opens Home signed in, then answers the given requests in order. */
async function openHome(...answers: Parameters<typeof stubFetch>) {
  const stub = stubFetch(sessionResponse(), ...answers)
  const router = await renderAppAt('/')
  await screen.findByRole('heading', { level: 1, name: 'Welcome' })
  return { ...stub, router }
}

/** Home's card whose heading is `name`. */
function homeCard(name: string): HTMLElement {
  return screen
    .getByRole('heading', { level: 2, name })
    .closest('[data-slot="card"]') as HTMLElement
}

/** Home's Device card. */
function deviceCard(): HTMLElement {
  return homeCard('Device')
}

describe("Home's Device card", () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it('says nothing is paired yet, with a way to pair', async () => {
    const { calls } = await openHome(list(), integrationsResponse())

    expect(calls[1]?.url).toBe('/api/devices')
    const card = within(deviceCard())
    expect(card.getByText('Not paired')).toBeTruthy()
    expect(card.getByText('No device is paired with this server.')).toBeTruthy()
    expect(
      card.getByRole('link', { name: 'Pair a device' }).getAttribute('href'),
    ).toBe('/devices/pair')
  })

  it('shows one paired device as online, with a way to the list', async () => {
    await openHome(list(online), integrationsResponse())

    const card = within(deviceCard())
    expect(card.getByText('Online')).toBeTruthy()
    expect(deviceCard().textContent).toMatch(/Mosaic 3, paired \w.*\./)
    expect(deviceCard().querySelector('time')?.getAttribute('dateTime')).toBe(
      online.pairedAt,
    )
    expect(
      card.getByRole('link', { name: 'View devices' }).getAttribute('href'),
    ).toBe('/devices')
  })

  it('shows one paired device as offline', async () => {
    await openHome(list(offline), integrationsResponse())

    expect(within(deviceCard()).getByText('Offline')).toBeTruthy()
    expect(deviceCard().textContent).toContain('Mosaic 5, paired')
  })

  it('counts several devices and how many are online', async () => {
    await openHome(list(online, offline), integrationsResponse())

    const card = within(deviceCard())
    expect(card.getByText('1 of 2 online')).toBeTruthy()
    expect(
      card.getByText('2 devices are paired with this server.'),
    ).toBeTruthy()
    expect(card.getByRole('link', { name: 'View devices' })).toBeTruthy()
  })

  it('keeps Online and Offline current', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    await openHome(
      list(offline),
      integrationsResponse(),
      list({ ...offline, connected: true }),
    )

    expect(within(deviceCard()).getByText('Offline')).toBeTruthy()

    await act(() => vi.advanceTimersByTimeAsync(REFRESH_MS))

    await waitFor(() =>
      expect(within(deviceCard()).getByText('Online')).toBeTruthy(),
    )
  })

  it("says when it can't reach the server, until a check works again", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    await openHome(
      list(online),
      integrationsResponse(),
      new TypeError('Failed to fetch'),
      list({ ...online, connected: false }),
    )

    await act(() => vi.advanceTimersByTimeAsync(REFRESH_MS))

    await waitFor(() =>
      expect(deviceCard().textContent).toMatch(
        /Can't reach the server\. This is what it last reported, at \S/,
      ),
    )
    // Still the last report, but no longer shown as live.
    expect(within(deviceCard()).getByText('Online')).toBeTruthy()
    expect(deviceCard().querySelector('.bg-success')).toBeNull()

    await act(() => vi.advanceTimersByTimeAsync(REFRESH_MS))

    await waitFor(() =>
      expect(within(deviceCard()).getByText('Offline')).toBeTruthy(),
    )
    expect(deviceCard().textContent).not.toContain("Can't reach the server")
  })

  it('sends an ended session to login, which returns to Home', async () => {
    stubFetch(
      sessionResponse(),
      unauthenticatedResponse(),
      jsonResponse({ setupRequired: false }),
      unauthenticatedResponse(),
    )
    const router = await renderAppAt('/')

    await screen.findByRole('heading', { level: 1, name: 'Log in' })
    await waitFor(() =>
      expect(router.state.location.search).toEqual({ session: 'ended' }),
    )
  })
})

describe("Home's GitHub card", () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it.each([
    [
      github.notConnected,
      'Not connected',
      "GitHub isn't connected to this server.",
      'Connect GitHub',
    ],
    [
      github.waiting,
      'Waiting for you',
      'Waiting for the code to be entered on GitHub.',
      'Finish connecting',
    ],
    [
      {
        ...github.waiting,
        waiting: { type: 'link', expiresAt: '2026-12-11T18:15:00Z' },
      },
      'Waiting for you',
      'Waiting for you to finish on GitHub.',
      'Finish connecting',
    ],
    [
      github.connected,
      'Connected',
      'Connected as octocat.',
      'View integrations',
    ],
    [
      github.needsAttention,
      'Needs attention',
      "GitHub stopped accepting Mosaic's access.",
      'Reconnect',
    ],
  ])("shows GitHub's status %#", async (integration, status, detail, link) => {
    const { calls } = await openHome(list(), integrationsResponse(integration))

    expect(calls[2]?.url).toBe('/api/integrations')
    const card = within(homeCard('GitHub'))
    expect(card.getByText(status)).toBeTruthy()
    expect(card.getByText(detail)).toBeTruthy()
    expect(card.getByRole('link', { name: link }).getAttribute('href')).toBe(
      '/integrations',
    )
    expect(homeCard('GitHub').querySelector('.bg-success') !== null).toBe(
      integration.status === 'connected',
    )
  })

  it('keeps the second integration as a placeholder', async () => {
    await openHome(list(), integrationsResponse(github.connected))

    const headings = within(screen.getByRole('main'))
      .getAllByRole('heading', { level: 2 })
      .map((heading) => heading.textContent)
    expect(headings.slice(0, 3)).toEqual([
      'Device',
      'GitHub',
      'Second integration',
    ])
  })

  it('stops looking connected when a check fails', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    // Device checks keep working; only GitHub's fails.
    const answer = (call: { url: string }) => {
      if (call.url === '/api/devices') return list()
      throw new TypeError('Failed to fetch')
    }
    await openHome(
      list(),
      integrationsResponse(github.connected),
      answer,
      answer,
      answer,
      answer,
      answer,
    )

    await act(() => vi.advanceTimersByTimeAsync(30_000))

    await waitFor(() =>
      expect(homeCard('GitHub').textContent).toMatch(
        /Can't reach the server\. This is what it last reported, at \S/,
      ),
    )
    expect(within(homeCard('GitHub')).getByText('Connected')).toBeTruthy()
    expect(homeCard('GitHub').querySelector('.bg-success')).toBeNull()
    expect(deviceCard().textContent).not.toContain("Can't reach the server")
  })

  it('shows the error page when integrations do not load', async () => {
    stubFetch(
      sessionResponse(),
      list(),
      problemResponse({
        status: 500,
        code: 'internal_error',
        title: 'Something went wrong.',
      }),
    )
    await renderAppAt('/')

    expect(
      await screen.findByRole('heading', {
        level: 1,
        name: "This page didn't load",
      }),
    ).toBeTruthy()
  })

  it('sends a 401 from the integrations list to login', async () => {
    stubFetch(
      sessionResponse(),
      list(),
      unauthenticatedResponse(),
      jsonResponse({ setupRequired: false }),
      unauthenticatedResponse(),
    )
    const router = await renderAppAt('/')

    await screen.findByRole('heading', { level: 1, name: 'Log in' })
    await waitFor(() =>
      expect(router.state.location.search).toEqual({ session: 'ended' }),
    )
  })
})
