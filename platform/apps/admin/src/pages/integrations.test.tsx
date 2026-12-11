import { act, fireEvent, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  jsonResponse,
  problemResponse,
  sessionResponse,
  stubFetch,
  unauthenticatedResponse,
} from '@/test/fetch-stub'
import { github, integrationsResponse, WAIT_STARTED } from '@/test/integrations'
import { renderAppAt } from '@/test/render-app'

const HELP_URL =
  'https://github.com/mosaic-device/mosaic/wiki/GitHub-Integration#3-connecting'
const other = { id: 'other', name: 'Other', status: 'not_connected' }

/** Opens Integrations signed in, then answers the given requests in order. */
async function openIntegrations(...answers: Parameters<typeof stubFetch>) {
  const stub = stubFetch(sessionResponse(), ...answers)
  const router = await renderAppAt('/integrations')
  await screen.findByRole('heading', { level: 1, name: 'Integrations' })
  return { ...stub, router }
}

/** The card whose heading is `name`. */
function card(name = 'GitHub'): HTMLElement {
  return screen
    .getByRole('heading', { level: 2, name })
    .closest('[data-slot="card"]') as HTMLElement
}

function helpLink(name = 'GitHub'): HTMLElement | null {
  return within(card(name)).queryByRole('link', {
    name: /What you may need to do on GitHub/,
  })
}

async function wait(ms: number) {
  await act(() => vi.advanceTimersByTimeAsync(ms))
}

describe('Integrations page', () => {
  beforeEach(() => {
    vi.useFakeTimers({ now: WAIT_STARTED, shouldAdvanceTime: true })
  })
  afterEach(() => {
    vi.useRealTimers()
  })

  it('lists each integration in the server order', async () => {
    await openIntegrations(integrationsResponse(github.connected, other))

    const main = within(screen.getByRole('main'))
    expect(
      main
        .getAllByRole('heading', { level: 2 })
        .map((heading) => heading.textContent),
    ).toEqual(['GitHub', 'Other'])
    expect(
      screen.getByText(
        'Services Mosaic watches for you, so their activity shows up on your Mosaic.',
      ),
    ).toBeTruthy()
  })

  it('gives an integration it does not know a plain card', async () => {
    await openIntegrations(integrationsResponse(github.notConnected, other))

    const otherCard = within(card('Other'))
    expect(otherCard.getByText('Not connected')).toBeTruthy()
    expect(
      otherCard.getByRole('button', { name: 'Connect Other' }),
    ).toBeTruthy()
    expect(otherCard.queryByRole('link')).toBeNull()
    expect(card('Other').textContent).not.toMatch(/repositories/)
  })

  it('shows what connecting GitHub gives and asks', async () => {
    await openIntegrations(integrationsResponse(github.notConnected))

    const github_ = within(card())
    expect(github_.getByText('Not connected')).toBeTruthy()
    expect(
      github_.getByText(
        'Review requests and failed workflow runs show up on your Mosaic.',
      ),
    ).toBeTruthy()
    expect(
      github_.getByText(
        'Connecting lets Mosaic read and write your repositories and read your notifications. Its access stays on this server.',
      ),
    ).toBeTruthy()
    expect(github_.getByRole('button', { name: 'Connect GitHub' })).toBeTruthy()
    const help = helpLink()
    expect(help?.getAttribute('href')).toBe(HELP_URL)
    expect(help?.getAttribute('target')).toBe('_blank')
    expect(help?.getAttribute('rel')).toBe('noopener noreferrer')
  })

  it('shows the code, where to enter it and the time left', async () => {
    await openIntegrations(integrationsResponse(github.waiting))

    const github_ = within(card())
    expect(github_.getByText('Waiting for you')).toBeTruthy()
    expect(github_.getByText('WDJB-MJHT')).toBeTruthy()
    const enter = github_.getByRole('link', {
      name: /github\.com\/login\/device/,
    })
    expect(enter.getAttribute('href')).toBe('https://github.com/login/device')
    expect(enter.getAttribute('target')).toBe('_blank')
    expect(enter.getAttribute('rel')).toBe('noopener noreferrer')
    expect(
      github_.getByText('Approve Mosaic. This page updates by itself.'),
    ).toBeTruthy()
    expect(
      github_.getByText(
        'GitHub asks you to let Mosaic read and write your repositories and read your notifications. Its access stays on this server.',
      ),
    ).toBeTruthy()
    expect(github_.getByText('The code expires in 15:00.')).toBeTruthy()
    await wait(1000)
    expect(github_.getByText('The code expires in 14:59.')).toBeTruthy()
    expect(github_.getByRole('button', { name: 'Cancel' })).toBeTruthy()
    expect(helpLink()).toBeTruthy()
  })

  it('keeps the code after the browser clock passes expiresAt', async () => {
    vi.setSystemTime(Date.parse(github.waiting.waiting.expiresAt) + 10_000)
    await openIntegrations(integrationsResponse(github.waiting))

    const github_ = within(card())
    expect(github_.getByText('WDJB-MJHT')).toBeTruthy()
    expect(
      github_.getByText('The code has expired. Checking with the server…'),
    ).toBeTruthy()
    expect(github_.getByText('Waiting for you')).toBeTruthy()
  })

  it('asks to finish on the service for a wait type it does not know', async () => {
    await openIntegrations(
      integrationsResponse({
        ...github.waiting,
        waiting: { type: 'link', expiresAt: '2026-12-11T18:15:00Z' },
      }),
    )

    const github_ = within(card())
    expect(
      github_.getByText(
        'Finish connecting on GitHub, then come back here. This page updates by itself.',
      ),
    ).toBeTruthy()
    expect(github_.getByText('This ends in 15:00.')).toBeTruthy()
    expect(github_.getByRole('button', { name: 'Cancel' })).toBeTruthy()
    expect(github_.queryByText('WDJB-MJHT')).toBeNull()
  })

  it('copies the code', async () => {
    const writeText = vi.fn(() => Promise.resolve())
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
    })
    try {
      await openIntegrations(integrationsResponse(github.waiting))

      fireEvent.click(within(card()).getByRole('button', { name: 'Copy code' }))

      expect(writeText).toHaveBeenCalledWith('WDJB-MJHT')
      await waitFor(() =>
        expect(
          within(card()).getByRole('button', { name: 'Copied' }),
        ).toBeTruthy(),
      )
      expect(within(card()).getByRole('status').textContent).toBe('Code copied')
      await wait(2000)
      expect(
        within(card()).getByRole('button', { name: 'Copy code' }),
      ).toBeTruthy()
    } finally {
      Reflect.deleteProperty(navigator, 'clipboard')
    }
  })

  it('shows who GitHub is connected as', async () => {
    await openIntegrations(integrationsResponse(github.connected))

    const github_ = within(card())
    expect(github_.getByText('Connected')).toBeTruthy()
    expect(
      github_.getByText(
        'Connected as octocat. Mosaic is watching for review requests and failed workflow runs.',
      ),
    ).toBeTruthy()
    expect(github_.getByRole('button', { name: 'Disconnect' })).toBeTruthy()
    expect(card().querySelector('.bg-success')).toBeTruthy()
    expect(helpLink()).toBeTruthy()
  })

  it('says when GitHub needs attention', async () => {
    await openIntegrations(integrationsResponse(github.needsAttention))

    const github_ = within(card())
    expect(github_.getByText('Needs attention')).toBeTruthy()
    expect(
      github_.getByText(
        "GitHub stopped accepting Mosaic's access for octocat, so Mosaic isn't checking for activity. Reconnect to fix it.",
      ),
    ).toBeTruthy()
    expect(github_.getByRole('button', { name: 'Reconnect' })).toBeTruthy()
    expect(github_.getByRole('button', { name: 'Disconnect' })).toBeTruthy()
    expect(helpLink()).toBeTruthy()
  })

  it('shows the error page when the list does not load', async () => {
    stubFetch(
      sessionResponse(),
      problemResponse({
        status: 500,
        code: 'internal_error',
        title: 'Something went wrong.',
      }),
    )
    await renderAppAt('/integrations')

    expect(
      await screen.findByRole('heading', {
        level: 1,
        name: "This page didn't load",
      }),
    ).toBeTruthy()
    expect(screen.queryByText('Connected')).toBeNull()
  })

  it('opens login with a way back without a session', async () => {
    stubFetch(
      sessionResponse(),
      unauthenticatedResponse(),
      jsonResponse({ setupRequired: false }),
      unauthenticatedResponse(),
    )
    const router = await renderAppAt('/integrations')

    await screen.findByRole('heading', { level: 1, name: 'Log in' })
    await waitFor(() =>
      expect(router.state.location.search).toEqual({
        redirect: '/integrations',
        session: 'ended',
      }),
    )
  })
})
