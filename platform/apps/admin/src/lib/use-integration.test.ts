import { act, renderHook } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ApiError } from '@/api/errors'
import type { Integration } from '@/api/integrations'
import { CHECK_TIMEOUT_MS } from '@/lib/use-device-list'
import {
  IDLE_CHECK_MS,
  useIntegration,
  WAITING_CHECK_MS,
} from '@/lib/use-integration'
import { stubFetch, unauthenticatedResponse } from '@/test/fetch-stub'
import { github, integrationResponse, WAIT_STARTED } from '@/test/integrations'

// Headers arrive, then the body never ends.
const stalled = () =>
  new Response(new ReadableStream({ start() {} }), {
    headers: { 'Content-Type': 'application/json' },
  })

function setVisibility(state: DocumentVisibilityState) {
  vi.spyOn(document, 'visibilityState', 'get').mockReturnValue(state)
  document.dispatchEvent(new Event('visibilitychange'))
}

function renderIntegration(
  integration: Integration,
  onUnauthenticated = vi.fn(),
) {
  const view = renderHook(
    ({ loaded }) => useIntegration(loaded, onUnauthenticated),
    { initialProps: { loaded: { integration, loadedAt: WAIT_STARTED } } },
  )
  return { ...view, onUnauthenticated }
}

async function wait(ms: number) {
  await act(() => vi.advanceTimersByTimeAsync(ms))
}

describe('useIntegration', () => {
  beforeEach(() => {
    vi.useFakeTimers({ now: WAIT_STARTED })
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.restoreAllMocks()
  })

  it('starts with the loaded integration and asks nothing', async () => {
    const { calls } = stubFetch()
    const { result } = renderIntegration(github.waiting)

    expect(result.current.integration).toEqual(github.waiting)
    expect(result.current.reportedAt).toBe(WAIT_STARTED)
    expect(result.current.checkError).toBeNull()
    expect(result.current.ending).toBeNull()
    await wait(0)
    expect(calls).toHaveLength(0)
  })

  it('checks every 5 seconds while waiting', async () => {
    const { calls } = stubFetch(
      integrationResponse(github.waiting),
      integrationResponse(github.waiting),
    )
    const { result } = renderIntegration(github.waiting)

    await wait(WAITING_CHECK_MS - 1)
    expect(calls).toHaveLength(0)
    await wait(1)
    expect(calls.map((call) => call.url)).toEqual(['/api/integrations/github'])
    expect(result.current.reportedAt).toBe(WAIT_STARTED + WAITING_CHECK_MS)

    await wait(WAITING_CHECK_MS)
    expect(calls).toHaveLength(2)
  })

  it('checks every 30 seconds when not waiting', async () => {
    const { calls } = stubFetch(
      integrationResponse(github.connected),
      integrationResponse(github.connected),
    )
    renderIntegration(github.connected)

    await wait(IDLE_CHECK_MS - 1)
    expect(calls).toHaveLength(0)
    await wait(1)
    expect(calls).toHaveLength(1)
    await wait(IDLE_CHECK_MS)
    expect(calls).toHaveLength(2)
  })

  it('moves to the 30-second pace once a check ends the wait', async () => {
    const { calls } = stubFetch(
      integrationResponse(github.connected),
      integrationResponse(github.connected),
    )
    const { result } = renderIntegration(github.waiting)

    await wait(WAITING_CHECK_MS)
    expect(result.current.integration).toEqual(github.connected)
    await wait(IDLE_CHECK_MS - 1)
    expect(calls).toHaveLength(1)
    await wait(1)
    expect(calls).toHaveLength(2)
  })

  it('reports a watched wait that ended connected', async () => {
    stubFetch(integrationResponse(github.connected))
    const { result } = renderIntegration(github.waiting)

    await wait(WAITING_CHECK_MS)

    expect(result.current.ending).toEqual({
      kind: 'connected',
      account: 'octocat',
    })
  })

  it.each(['expired', 'denied', 'failed'])(
    'reports a watched wait that ended %s',
    async (lastAttempt) => {
      stubFetch(integrationResponse({ ...github.notConnected, lastAttempt }))
      const { result } = renderIntegration(github.waiting)

      await wait(WAITING_CHECK_MS)

      expect(result.current.ending).toEqual({ kind: 'ended', lastAttempt })
      expect(result.current.integration.status).toBe('not_connected')
    },
  )

  it('reports nothing for an integration that was not waiting', async () => {
    stubFetch(
      integrationResponse({ ...github.notConnected, lastAttempt: 'expired' }),
    )
    const { result } = renderIntegration(github.notConnected)

    await wait(IDLE_CHECK_MS)

    expect(result.current.integration.lastAttempt).toBe('expired')
    expect(result.current.ending).toBeNull()
  })

  it('reports nothing for a cancel that won', () => {
    stubFetch()
    const { result } = renderIntegration(github.waiting)

    act(() => result.current.replace(github.notConnected))

    expect(result.current.integration).toEqual(github.notConnected)
    expect(result.current.ending).toBeNull()
  })

  it('reports an ending that arrives through replace', () => {
    stubFetch()
    const { result } = renderIntegration(github.waiting)

    act(() =>
      result.current.replace({
        ...github.notConnected,
        lastAttempt: 'expired',
      }),
    )

    expect(result.current.ending).toEqual({
      kind: 'ended',
      lastAttempt: 'expired',
    })
  })

  it('keeps an ending until cleared or a new wait starts', async () => {
    stubFetch(
      integrationResponse({ ...github.notConnected, lastAttempt: 'denied' }),
    )
    const { result } = renderIntegration(github.waiting)
    act(() => result.current.replace(github.connected))
    expect(result.current.ending).toEqual({
      kind: 'connected',
      account: 'octocat',
    })

    act(() => result.current.clearEnding())
    expect(result.current.ending).toBeNull()

    act(() => result.current.replace(github.waiting))
    await wait(WAITING_CHECK_MS)
    expect(result.current.ending).toEqual({
      kind: 'ended',
      lastAttempt: 'denied',
    })

    act(() => result.current.replace(github.waiting))
    expect(result.current.ending).toBeNull()
  })

  it('keeps an ending through answers with the same status', async () => {
    stubFetch(integrationResponse(github.connected))
    const { result } = renderIntegration(github.waiting)
    act(() => result.current.replace(github.connected))

    await wait(IDLE_CHECK_MS)

    expect(result.current.ending).toEqual({
      kind: 'connected',
      account: 'octocat',
    })
  })

  it('treats the last answer as unconfirmed after an unconfirmed action', async () => {
    stubFetch(integrationResponse(github.connected))
    const { result } = renderIntegration(github.connected)
    const failure = new ApiError({ kind: 'unavailable' })

    act(() => result.current.markUnverified(failure))

    expect(result.current.integration).toEqual(github.connected)
    expect(result.current.checkError).toBe(failure)
    expect(result.current.reportedAt).toBe(WAIT_STARTED)
    await wait(IDLE_CHECK_MS)
    expect(result.current.checkError).toBeNull()
  })

  it('drops an ending once the status moves on', async () => {
    stubFetch(integrationResponse(github.needsAttention))
    const { result } = renderIntegration(github.waiting)
    act(() => result.current.replace(github.connected))

    await wait(IDLE_CHECK_MS)

    expect(result.current.integration).toEqual(github.needsAttention)
    expect(result.current.ending).toBeNull()
  })

  it('drops a check that was in flight when an action answered', async () => {
    let answer: (response: Response) => void = () => {}
    stubFetch(
      () =>
        new Promise<Response>((resolve) => {
          answer = resolve
        }),
    )
    const { result } = renderIntegration(github.waiting)
    await wait(WAITING_CHECK_MS)

    act(() => result.current.replace(github.notConnected))
    await act(async () => answer(integrationResponse(github.waiting)))

    expect(result.current.integration).toEqual(github.notConnected)
    expect(result.current.checkError).toBeNull()
  })

  it('checks 5 seconds after an action starts a wait', async () => {
    const { calls } = stubFetch(integrationResponse(github.waiting))
    const { result } = renderIntegration(github.notConnected)
    await wait(10_000)

    act(() => result.current.replace(github.waiting))
    await wait(WAITING_CHECK_MS - 1)
    expect(calls).toHaveLength(0)
    await wait(1)
    expect(calls).toHaveLength(1)
  })

  it('keeps the last integration when a check fails, until one works', async () => {
    stubFetch(
      new TypeError('Failed to fetch'),
      integrationResponse(github.waiting),
    )
    const { result } = renderIntegration(github.waiting)

    await wait(WAITING_CHECK_MS)
    expect(result.current.checkError).toBeInstanceOf(ApiError)
    expect((result.current.checkError as ApiError).kind).toBe('unavailable')
    expect(result.current.integration).toEqual(github.waiting)
    expect(result.current.reportedAt).toBe(WAIT_STARTED)

    await wait(WAITING_CHECK_MS)
    expect(result.current.checkError).toBeNull()
    expect(result.current.reportedAt).toBe(WAIT_STARTED + 2 * WAITING_CHECK_MS)
  })

  it('keeps the 30-second pace after a failed check', async () => {
    const { calls } = stubFetch(
      new TypeError('Failed to fetch'),
      integrationResponse(github.connected),
    )
    renderIntegration(github.connected)

    await wait(IDLE_CHECK_MS)
    expect(calls).toHaveLength(1)
    await wait(IDLE_CHECK_MS - 1)
    expect(calls).toHaveLength(1)
    await wait(1)
    expect(calls).toHaveLength(2)
  })

  it('counts a check with no answer in 8 seconds as failed', async () => {
    const { calls } = stubFetch(stalled, integrationResponse(github.waiting))
    const { result } = renderIntegration(github.waiting)

    await wait(WAITING_CHECK_MS + CHECK_TIMEOUT_MS - 1)
    expect(result.current.checkError).toBeNull()
    await wait(1)
    expect(result.current.checkError).toBeInstanceOf(ApiError)
    expect(calls[0]?.init.signal?.aborted).toBe(true)

    await wait(WAITING_CHECK_MS)
    expect(calls).toHaveLength(2)
    expect(result.current.checkError).toBeNull()
  })

  it('hands a 401 to onUnauthenticated', async () => {
    stubFetch(unauthenticatedResponse())
    const { result, onUnauthenticated } = renderIntegration(github.waiting)

    await wait(WAITING_CHECK_MS)

    expect(onUnauthenticated).toHaveBeenCalledOnce()
    expect(result.current.checkError).toBeNull()
    expect(result.current.integration).toEqual(github.waiting)
  })

  it('stops checking while the tab is hidden', async () => {
    const { calls } = stubFetch()
    renderIntegration(github.waiting)

    act(() => setVisibility('hidden'))
    await wait(IDLE_CHECK_MS * 3)

    expect(calls).toHaveLength(0)
  })

  it('on return checks at once when 5 seconds have passed', async () => {
    const { calls } = stubFetch(integrationResponse(github.needsAttention))
    const { result } = renderIntegration(github.connected)

    await wait(1000)
    act(() => setVisibility('hidden'))
    await wait(9000)
    act(() => setVisibility('visible'))
    await wait(0)

    expect(calls).toHaveLength(1)
    expect(result.current.integration).toEqual(github.needsAttention)
  })

  it('on return within 5 seconds waits until 5 seconds have passed', async () => {
    const { calls } = stubFetch(integrationResponse(github.connected))
    renderIntegration(github.connected)

    await wait(1000)
    act(() => setVisibility('hidden'))
    await wait(2000)
    act(() => setVisibility('visible'))
    await wait(WAITING_CHECK_MS - 3000 - 1)
    expect(calls).toHaveLength(0)
    await wait(1)
    expect(calls).toHaveLength(1)
  })

  it('replaces its state when the route loads again', async () => {
    stubFetch(new TypeError('Failed to fetch'))
    const { result, rerender } = renderIntegration(github.connected)
    await wait(IDLE_CHECK_MS)
    expect(result.current.checkError).not.toBeNull()

    const later = WAIT_STARTED + 60_000
    rerender({
      loaded: { integration: github.needsAttention, loadedAt: later },
    })

    expect(result.current.integration).toEqual(github.needsAttention)
    expect(result.current.reportedAt).toBe(later)
    expect(result.current.checkError).toBeNull()
  })

  it('refresh checks now', async () => {
    const { calls } = stubFetch(integrationResponse(github.connected))
    const { result } = renderIntegration(github.notConnected)

    act(() => result.current.refresh())
    await wait(0)

    expect(calls).toHaveLength(1)
    expect(result.current.integration).toEqual(github.connected)
  })

  it('stops asking once the page is gone', async () => {
    const { calls } = stubFetch(stalled)
    const { unmount } = renderIntegration(github.waiting)

    await wait(WAITING_CHECK_MS)
    unmount()
    await wait(CHECK_TIMEOUT_MS + IDLE_CHECK_MS)

    expect(calls).toHaveLength(1)
  })
})
