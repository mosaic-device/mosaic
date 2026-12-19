import { act, fireEvent, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  jsonResponse,
  problemResponse,
  sessionResponse,
  stubFetch,
  unauthenticatedResponse,
} from '@/test/fetch-stub'
import {
  disconnectedResponse,
  github,
  integrationResponse,
  integrationsResponse,
  WAIT_STARTED,
} from '@/test/integrations'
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

  it('keeps the code and keeps checking after the browser clock passes expiresAt', async () => {
    vi.setSystemTime(Date.parse(github.waiting.waiting.expiresAt) + 10_000)
    const { calls } = await openIntegrations(
      integrationsResponse(github.waiting),
      integrationResponse(github.waiting),
    )

    const github_ = within(card())
    expect(github_.getByText('WDJB-MJHT')).toBeTruthy()
    expect(
      github_.getByText('The code has expired. Checking with the server…'),
    ).toBeTruthy()
    expect(github_.getByText('Waiting for you')).toBeTruthy()
    // The server decides when the wait is over, so checks go on.
    await wait(5000)
    expect(calls.at(-1)?.url).toBe('/api/integrations/github')
    expect(github_.getByText('WDJB-MJHT')).toBeTruthy()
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

const shortTime = new Intl.DateTimeFormat(undefined, { timeStyle: 'short' })

function button(name: string): HTMLElement {
  return within(card()).getByRole('button', { name })
}

/** The card's message (an ended wait, a result), which takes focus. */
function message(): HTMLElement | null {
  return card().querySelector('p[tabindex="-1"]')
}

/** A fetch answer that waits until the test sends it. */
function deferred(): {
  answer: () => Promise<Response>
  send: (response: Response) => void
} {
  let send: (response: Response) => void = () => {}
  const promise = new Promise<Response>((resolve) => {
    send = resolve
  })
  return { answer: () => promise, send }
}

/** Opens Login after a `401`, with a way back to Integrations. */
async function expectLoginWithWayBack(router: {
  state: { location: { search: unknown } }
}) {
  await screen.findByRole('heading', { level: 1, name: 'Log in' })
  await waitFor(() =>
    expect(router.state.location.search).toEqual({
      redirect: '/integrations',
      session: 'ended',
    }),
  )
}

const ENDED = {
  expired:
    'The code expired before it was entered. Connect again for a new code.',
  denied: "You declined on GitHub, so Mosaic wasn't connected.",
  failed: 'GitHub ended the attempt without connecting. Try again.',
}

describe('connecting GitHub', () => {
  beforeEach(() => {
    vi.useFakeTimers({ now: WAIT_STARTED, shouldAdvanceTime: true })
  })
  afterEach(() => {
    vi.useRealTimers()
  })

  it('Connect shows the code from the answer', async () => {
    const { calls } = await openIntegrations(
      integrationsResponse(github.notConnected),
      integrationResponse(github.waiting),
    )

    fireEvent.click(button('Connect GitHub'))

    expect(await within(card()).findByText('WDJB-MJHT')).toBeTruthy()
    expect(calls.at(-1)?.url).toBe('/api/integrations/github/connect')
    expect(calls.at(-1)?.init.method).toBe('POST')
    expect(message()).toBeNull()
    // Nothing to read out, so focus goes to the first thing to do.
    await waitFor(() =>
      expect(document.activeElement).toBe(card().querySelector('button')),
    )
  })

  it('Connect is disabled while it waits for the server', async () => {
    const connect = deferred()
    const { calls } = await openIntegrations(
      integrationsResponse(github.notConnected),
      connect.answer,
    )

    fireEvent.click(button('Connect GitHub'))
    const pending = await within(card()).findByRole('button', {
      name: 'Connecting…',
    })
    expect((pending as HTMLButtonElement).disabled).toBe(true)
    fireEvent.click(pending)
    expect(calls.filter((call) => call.url.endsWith('/connect'))).toHaveLength(
      1,
    )

    connect.send(integrationResponse(github.waiting))
    expect(await within(card()).findByText('WDJB-MJHT')).toBeTruthy()
  })

  it('turns to connected by itself and says so', async () => {
    await openIntegrations(
      integrationsResponse(github.waiting),
      integrationResponse(github.connected),
    )
    button('Cancel').focus()

    await wait(5000)

    await waitFor(() =>
      expect(message()?.textContent).toContain('Connected as octocat.'),
    )
    expect(button('Disconnect')).toBeTruthy()
    await waitFor(() => expect(document.activeElement).toBe(message()))
  })

  it.each(Object.entries(ENDED))(
    'says why a watched wait ended %s',
    async (lastAttempt, text) => {
      await openIntegrations(
        integrationsResponse(github.waiting),
        integrationResponse({ ...github.notConnected, lastAttempt }),
      )
      button('Cancel').focus()

      await wait(5000)

      await waitFor(() => expect(message()?.textContent).toContain(text))
      expect(button('Connect GitHub')).toBeTruthy()
      await waitFor(() => expect(document.activeElement).toBe(message()))
    },
  )

  it('leaves focus alone when it is outside the card', async () => {
    await openIntegrations(
      integrationsResponse(github.waiting),
      integrationResponse(github.connected),
    )
    const [nav] = screen.getAllByRole('link', { name: 'Devices' })
    if (!nav) throw new Error('No Devices link')
    nav.focus()

    await wait(5000)

    await waitFor(() => expect(message()).toBeTruthy())
    expect(document.activeElement).toBe(nav)
  })

  it('dismissing the message puts focus on the first button', async () => {
    await openIntegrations(
      integrationsResponse(github.waiting),
      integrationResponse({ ...github.notConnected, lastAttempt: 'expired' }),
    )
    await wait(5000)
    await waitFor(() => expect(message()).toBeTruthy())

    fireEvent.click(button('Dismiss message'))

    expect(message()).toBeNull()
    await waitFor(() =>
      expect(document.activeElement).toBe(button('Connect GitHub')),
    )
  })

  it('Connect clears the last message as it starts', async () => {
    const connect = deferred()
    await openIntegrations(
      integrationsResponse(github.waiting),
      integrationResponse({ ...github.notConnected, lastAttempt: 'expired' }),
      connect.answer,
    )
    await wait(5000)
    await waitFor(() => expect(message()).toBeTruthy())

    fireEvent.click(button('Connect GitHub'))

    await within(card()).findByRole('button', { name: 'Connecting…' })
    expect(message()).toBeNull()
    connect.send(integrationResponse(github.waiting))
    expect(await within(card()).findByText('WDJB-MJHT')).toBeTruthy()
  })

  it('shows no message on a later visit after a wait ended', async () => {
    await openIntegrations(
      integrationsResponse({ ...github.notConnected, lastAttempt: 'expired' }),
    )

    expect(button('Connect GitHub')).toBeTruthy()
    expect(message()).toBeNull()
  })

  it('shows what Connect answered when it is not waiting', async () => {
    await openIntegrations(
      integrationsResponse(github.notConnected),
      integrationResponse(github.notConnected),
    )

    fireEvent.click(button('Connect GitHub'))

    await waitFor(() =>
      expect(
        within(card()).queryByRole('button', { name: 'Connecting…' }),
      ).toBeNull(),
    )
    expect(button('Connect GitHub')).toBeTruthy()
    expect(within(card()).queryByText('WDJB-MJHT')).toBeNull()
    expect(message()).toBeNull()
  })

  it('Cancel goes back with no message', async () => {
    const { calls } = await openIntegrations(
      integrationsResponse(github.waiting),
      integrationResponse(github.notConnected),
    )

    fireEvent.click(button('Cancel'))

    const connect = await within(card()).findByRole('button', {
      name: 'Connect GitHub',
    })
    expect(calls.at(-1)?.url).toBe('/api/integrations/github/cancel')
    expect(calls.at(-1)?.init.method).toBe('POST')
    expect(message()).toBeNull()
    await waitFor(() => expect(document.activeElement).toBe(connect))
  })

  it('Cancel that lost to approval shows connected', async () => {
    await openIntegrations(
      integrationsResponse(github.waiting),
      integrationResponse(github.connected),
    )

    fireEvent.click(button('Cancel'))

    await waitFor(() =>
      expect(message()?.textContent).toContain('Connected as octocat.'),
    )
    expect(button('Disconnect')).toBeTruthy()
  })

  it('Cancel that arrives after the code expired says so', async () => {
    await openIntegrations(
      integrationsResponse(github.waiting),
      integrationResponse({ ...github.notConnected, lastAttempt: 'expired' }),
    )

    fireEvent.click(button('Cancel'))

    await waitFor(() => expect(message()?.textContent).toContain(ENDED.expired))
  })

  it("Connect 502 shows GitHub's title and keeps Connect", async () => {
    await openIntegrations(
      integrationsResponse(github.notConnected),
      problemResponse({
        status: 502,
        code: 'integration_unavailable',
        title: "Couldn't reach GitHub; try again in a moment.",
      }),
    )

    fireEvent.click(button('Connect GitHub'))

    const alert = await within(card()).findByRole('alert')
    expect(alert.textContent).toContain(
      "Couldn't reach GitHub; try again in a moment.",
    )
    expect(alert.textContent).not.toContain('safe')
    expect(button('Connect GitHub')).toBeTruthy()
  })

  it('Connect 409 shows the title and who is connected', async () => {
    const title =
      'GitHub is already connected; disconnect it first to connect another account.'
    const { calls } = await openIntegrations(
      integrationsResponse(github.notConnected),
      problemResponse({ status: 409, code: 'integration_connected', title }),
      integrationResponse(github.connected),
    )

    fireEvent.click(button('Connect GitHub'))

    expect(
      await within(card()).findByText(
        'Connected as octocat. Mosaic is watching for review requests and failed workflow runs.',
      ),
    ).toBeTruthy()
    expect(within(card()).getByRole('alert').textContent).toContain(title)
    expect(calls.at(-1)?.url).toBe('/api/integrations/github')
  })

  it('Connect without an answer says trying again is safe', async () => {
    await openIntegrations(
      integrationsResponse(github.notConnected),
      new TypeError('Failed to fetch'),
    )

    fireEvent.click(button('Connect GitHub'))

    const alert = await within(card()).findByRole('alert')
    expect(alert.textContent).toContain(
      "The server didn't confirm. Connecting again is safe and reuses the same code.",
    )
    // The button lost focus while disabled; it gets it back to retry.
    await waitFor(() =>
      expect(document.activeElement).toBe(button('Connect GitHub')),
    )
  })

  it('dismissing an error puts focus on the first button', async () => {
    await openIntegrations(
      integrationsResponse(github.notConnected),
      new TypeError('Failed to fetch'),
    )
    fireEvent.click(button('Connect GitHub'))
    await within(card()).findByRole('alert')

    fireEvent.click(button('Dismiss error'))

    expect(within(card()).queryByRole('alert')).toBeNull()
    await waitFor(() =>
      expect(document.activeElement).toBe(button('Connect GitHub')),
    )
  })

  it('a failed Cancel keeps the code and keeps checking', async () => {
    const { calls } = await openIntegrations(
      integrationsResponse(github.waiting),
      new TypeError('Failed to fetch'),
      integrationResponse(github.waiting),
    )

    fireEvent.click(button('Cancel'))

    const alert = await within(card()).findByRole('alert')
    expect(alert.textContent).toContain(
      "The server didn't confirm the cancel. Try again.",
    )
    expect(within(card()).getByText('WDJB-MJHT')).toBeTruthy()
    expect(button('Cancel')).toBeTruthy()
    await wait(5000)
    expect(calls.at(-1)?.url).toBe('/api/integrations/github')
    expect(within(card()).getByRole('alert')).toBe(alert)
  })

  it('a Cancel error goes away once the wait ends', async () => {
    await openIntegrations(
      integrationsResponse(github.waiting),
      new TypeError('Failed to fetch'),
      integrationResponse(github.notConnected),
    )
    fireEvent.click(button('Cancel'))
    await within(card()).findByRole('alert')

    await wait(5000)

    await within(card()).findByRole('button', { name: 'Connect GitHub' })
    expect(within(card()).queryByRole('alert')).toBeNull()
  })

  it('a failed check while waiting keeps the code', async () => {
    await openIntegrations(
      integrationsResponse(github.waiting),
      new TypeError('Failed to fetch'),
    )

    await wait(5000)

    const alert = await within(card()).findByRole('alert')
    expect(alert.textContent).toContain(
      `Still waiting as of ${shortTime.format(WAIT_STARTED)}. This page keeps trying.`,
    )
    expect(within(card()).getByText('WDJB-MJHT')).toBeTruthy()
  })

  it('a failed check while connected stops looking connected', async () => {
    await openIntegrations(
      integrationsResponse(github.connected),
      new TypeError('Failed to fetch'),
      integrationResponse(github.connected),
    )

    await wait(30_000)

    await within(card()).findByRole('alert')
    expect(
      within(card()).getByText(
        `Connected as of ${shortTime.format(WAIT_STARTED)}`,
      ),
    ).toBeTruthy()
    expect(card().querySelector('.bg-success')).toBeNull()

    await wait(30_000)

    await waitFor(() => expect(within(card()).queryByRole('alert')).toBeNull())
    expect(within(card()).getByText('Connected')).toBeTruthy()
    expect(card().querySelector('.bg-success')).toBeTruthy()
  })

  it('a 401 from a check opens login with a way back', async () => {
    const { router } = await openIntegrations(
      integrationsResponse(github.waiting),
      unauthenticatedResponse(),
      unauthenticatedResponse(),
      jsonResponse({ setupRequired: false }),
      unauthenticatedResponse(),
    )

    await wait(5000)

    await expectLoginWithWayBack(router)
  })

  it('a 401 from Connect opens login with a way back', async () => {
    const { router } = await openIntegrations(
      integrationsResponse(github.notConnected),
      unauthenticatedResponse(),
      unauthenticatedResponse(),
      jsonResponse({ setupRequired: false }),
      unauthenticatedResponse(),
    )

    fireEvent.click(button('Connect GitHub'))

    await expectLoginWithWayBack(router)
  })

  it('Reconnect shows a new code', async () => {
    const { calls } = await openIntegrations(
      integrationsResponse(github.needsAttention),
      integrationResponse(github.waiting),
    )

    fireEvent.click(button('Reconnect'))

    expect(await within(card()).findByText('WDJB-MJHT')).toBeTruthy()
    expect(calls.at(-1)?.url).toBe('/api/integrations/github/connect')
  })
})

/** Opens the Disconnect dialog from the card whose heading is `name`. */
async function openDisconnect(name = 'GitHub'): Promise<HTMLElement> {
  fireEvent.click(
    within(card(name)).getByRole('button', { name: 'Disconnect' }),
  )
  return screen.findByRole('alertdialog', { name: `Disconnect ${name}?` })
}

function confirmDisconnect(dialog: HTMLElement) {
  fireEvent.click(within(dialog).getByRole('button', { name: 'Disconnect' }))
}

async function dialogClosed() {
  await waitFor(() => expect(screen.queryByRole('alertdialog')).toBeNull())
}

describe('disconnecting GitHub', () => {
  beforeEach(() => {
    vi.useFakeTimers({ now: WAIT_STARTED, shouldAdvanceTime: true })
  })
  afterEach(() => {
    vi.useRealTimers()
  })

  it('asks first, says GitHub will email, then shows the result', async () => {
    const { calls } = await openIntegrations(
      integrationsResponse(github.connected),
      disconnectedResponse(true),
    )

    const dialog = await openDisconnect()

    expect(dialog.textContent).toContain(
      "Mosaic stops watching octocat's activity right away and asks GitHub to revoke its access. GitHub will email you that access was revoked. Notifications that haven't reached your Mosaic yet are dropped.",
    )
    expect(calls).toHaveLength(2)
    confirmDisconnect(dialog)
    await dialogClosed()
    expect(calls.at(-1)?.url).toBe('/api/integrations/github/disconnect')
    expect(calls.at(-1)?.init.method).toBe('POST')
    expect(message()?.textContent).toContain('GitHub disconnected.')
    expect(within(card()).getByText('Not connected')).toBeTruthy()
    expect(button('Connect GitHub')).toBeTruthy()
    await waitFor(() => expect(document.activeElement).toBe(message()))
  })

  it('does not promise an email from needs attention', async () => {
    await openIntegrations(integrationsResponse(github.needsAttention))

    const dialog = await openDisconnect()

    expect(dialog.textContent).toContain(
      "Mosaic forgets octocat and deletes its saved access. GitHub already stopped accepting it, so there's nothing to revoke.",
    )
    expect(dialog.textContent).not.toMatch(/email/)
  })

  it('points to GitHub settings when GitHub did not confirm', async () => {
    await openIntegrations(
      integrationsResponse(github.connected),
      disconnectedResponse(false),
    )

    confirmDisconnect(await openDisconnect())
    await dialogClosed()

    const result = message()
    expect(result?.textContent).toContain(
      "Mosaic deleted its access, but GitHub didn't confirm the revoke. Remove Mosaic in your GitHub settings",
    )
    expect(result?.textContent).toMatch(/to be sure\.$/)
    const link = within(result as HTMLElement).getByRole('link', {
      name: /your GitHub settings/,
    })
    expect(link.getAttribute('href')).toBe(
      'https://github.com/settings/applications',
    )
  })

  it('asks for removal on the service for one it does not know', async () => {
    const otherConnected = {
      ...other,
      status: 'connected',
      account: { name: 'sam' },
    }
    await openIntegrations(
      integrationsResponse(otherConnected),
      jsonResponse({ integration: other, revoked: false }),
    )

    const dialog = await openDisconnect('Other')

    expect(dialog.textContent).toContain(
      'Mosaic stops using sam right away and asks Other to revoke its access.',
    )
    confirmDisconnect(dialog)
    await dialogClosed()
    const result = card('Other').querySelector('p[tabindex="-1"]')
    expect(result?.textContent).toContain(
      "Mosaic deleted its access, but Other didn't confirm the revoke. Remove Mosaic on Other to be sure.",
    )
  })

  it('stays open while it waits for the server', async () => {
    const disconnect = deferred()
    await openIntegrations(
      integrationsResponse(github.connected),
      disconnect.answer,
    )
    const dialog = await openDisconnect()

    confirmDisconnect(dialog)

    const pending = await within(dialog).findByRole('button', {
      name: 'Disconnecting…',
    })
    expect((pending as HTMLButtonElement).disabled).toBe(true)
    fireEvent.keyDown(dialog, { key: 'Escape' })
    expect(screen.getByRole('alertdialog')).toBe(dialog)
    disconnect.send(disconnectedResponse(true))
    await dialogClosed()
  })

  it('stays open after a failure and can be retried', async () => {
    await openIntegrations(
      integrationsResponse(github.connected),
      new TypeError('Failed to fetch'),
      disconnectedResponse(true),
    )
    const dialog = await openDisconnect()

    confirmDisconnect(dialog)

    const alert = await within(dialog).findByRole('alert')
    expect(alert.textContent).toContain(
      "The server didn't confirm the disconnect. Try again.",
    )
    const again = within(dialog).getByRole('button', { name: 'Disconnect' })
    await waitFor(() => expect(document.activeElement).toBe(again))
    fireEvent.click(again)
    await dialogClosed()
    expect(message()?.textContent).toContain('GitHub disconnected.')
  })

  it.each([
    [
      'Cancel',
      (dialog: HTMLElement) =>
        fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' })),
    ],
    [
      'Escape',
      (dialog: HTMLElement) => fireEvent.keyDown(dialog, { key: 'Escape' }),
    ],
  ])('%s changes nothing and returns focus to Disconnect', async (_, close) => {
    const { calls } = await openIntegrations(
      integrationsResponse(github.connected),
    )
    const dialog = await openDisconnect()

    close(dialog)

    await dialogClosed()
    expect(calls).toHaveLength(2)
    expect(within(card()).getByText('Connected')).toBeTruthy()
    expect(message()).toBeNull()
    await waitFor(() =>
      expect(document.activeElement).toBe(button('Disconnect')),
    )
  })

  it('stops looking connected when a failed disconnect is cancelled', async () => {
    await openIntegrations(
      integrationsResponse(github.connected),
      new TypeError('Failed to fetch'),
    )
    const dialog = await openDisconnect()
    confirmDisconnect(dialog)
    await within(dialog).findByRole('alert')

    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await dialogClosed()

    // It may have gone through, so the card can't vouch for Connected.
    expect(
      within(card()).getByText(
        `Connected as of ${shortTime.format(WAIT_STARTED)}`,
      ),
    ).toBeTruthy()
    expect(card().querySelector('.bg-success')).toBeNull()
    expect(within(card()).getByRole('alert')).toBeTruthy()
  })

  it('opens login on a 401', async () => {
    const { router } = await openIntegrations(
      integrationsResponse(github.connected),
      unauthenticatedResponse(),
      unauthenticatedResponse(),
      jsonResponse({ setupRequired: false }),
      unauthenticatedResponse(),
    )

    confirmDisconnect(await openDisconnect())

    await expectLoginWithWayBack(router)
  })
})
