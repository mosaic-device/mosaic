import { useCallback, useEffect, useEffectEvent, useRef, useState } from 'react'
import { ApiError, isUnauthenticated } from '@/api/errors'
import {
  getIntegration,
  type Integration,
  type IntegrationStatus,
} from '@/api/integrations'
import { CHECK_TIMEOUT_MS } from '@/lib/use-device-list'

/**
 * How often to ask while waiting for the owner (Admin API Contract, section
 * 6), and the shortest gap between any two checks of one integration.
 */
export const WAITING_CHECK_MS = 5_000

/**
 * How often to ask otherwise, so needs attention or a dead server shows
 * without a reload. The server checks GitHub about once a minute.
 */
export const IDLE_CHECK_MS = 30_000

export type LoadedIntegration = { integration: Integration; loadedAt: number }

/** How a wait this hook watched ended without the app ending it. */
export type WaitEnding =
  | { kind: 'connected'; account: string }
  | { kind: 'ended'; lastAttempt: string }

type State = {
  integration: Integration
  reportedAt: number
  checkError: unknown
  ending: WaitEnding | null
}

/**
 * The newest answer from the server, with how a watched wait ended: leaving
 * `waiting` for `connected`, or with a `lastAttempt`. A wait that ends with
 * neither (a cancel that won, a restart) reports nothing. An ending lasts
 * while the status it explains does: any later change clears it.
 */
function advance(previous: State, next: Integration, at: number): State {
  const from = previous.integration.status
  let ending: WaitEnding | null = null
  if (next.status === from) {
    ending = previous.ending
  } else if (from === 'waiting' && next.status === 'connected') {
    ending = { kind: 'connected', account: next.account?.name ?? '' }
  } else if (from === 'waiting' && next.lastAttempt !== undefined) {
    ending = { kind: 'ended', lastAttempt: next.lastAttempt }
  }
  return { integration: next, reportedAt: at, checkError: null, ending }
}

function paceFor(status: IntegrationStatus): number {
  return status === 'waiting' ? WAITING_CHECK_MS : IDLE_CHECK_MS
}

type Controls = {
  checkNow: () => void
  /** Drops a check in flight and plans the next one after an answer. */
  answered: (status: IntegrationStatus) => void
}

/**
 * Keeps one integration current. The server never pushes changes, so this
 * asks `GET /api/integrations/{id}` every 5 seconds while waiting and every
 * 30 seconds otherwise, only while the tab is visible.
 *
 * - Coming back to the tab checks at once, or as soon as 5 seconds have
 *   passed since the last check: no two checks are closer than that, apart
 *   from `refresh()`.
 * - A failed check, or one with no complete answer within 8 seconds, keeps
 *   the last integration and sets `checkError` until a later answer.
 *   `reportedAt` says when the server last answered.
 * - A `401` goes to `onUnauthenticated`, which should send the owner to
 *   login.
 * - `replace(next)` takes an action's answer, which is at least as new as
 *   any check in flight, so that check is dropped.
 * - `ending` says how a wait this hook watched ended (see `advance`).
 * - `markUnverified(error)` is for an action that may have gone through
 *   without an answer: the last integration stays, but counts as
 *   unconfirmed (`checkError`) until the next check answers.
 * - A newer `loaded` (the route loaded again) replaces the state in place.
 */
export function useIntegration(
  loaded: LoadedIntegration,
  onUnauthenticated: () => void,
): {
  integration: Integration
  reportedAt: number
  checkError: unknown
  ending: WaitEnding | null
  clearEnding: () => void
  markUnverified: (error: unknown) => void
  replace: (next: Integration) => void
  refresh: () => void
} {
  const [state, setState] = useState<State>({
    integration: loaded.integration,
    reportedAt: loaded.loadedAt,
    checkError: null,
    ending: null,
  })
  const [loadedAt, setLoadedAt] = useState(loaded.loadedAt)
  const sessionEnded = useEffectEvent(onUnauthenticated)
  const status = useRef(loaded.integration.status)
  const lastCheckAt = useRef(loaded.loadedAt)
  const controls = useRef<Controls | null>(null)
  const id = loaded.integration.id

  if (loaded.loadedAt !== loadedAt) {
    setLoadedAt(loaded.loadedAt)
    setState(advance(state, loaded.integration, loaded.loadedAt))
  }

  useEffect(() => {
    status.current = state.integration.status
  }, [state.integration.status])

  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | undefined
    let controller: AbortController | undefined

    function scheduleAt(dueAt: number) {
      clearTimeout(timer)
      if (document.visibilityState !== 'visible') return
      timer = setTimeout(() => void check(), Math.max(0, dueAt - Date.now()))
    }

    function scheduleAfterAnswer(current: IntegrationStatus) {
      scheduleAt(
        Math.max(
          lastCheckAt.current + WAITING_CHECK_MS,
          Date.now() + paceFor(current),
        ),
      )
    }

    async function check() {
      clearTimeout(timer)
      controller?.abort()
      const current = new AbortController()
      controller = current
      lastCheckAt.current = Date.now()
      // As in `useDeviceList`: the request races its deadline and its own
      // cancellation, so it ends even if its body stalls.
      let deadline: ReturnType<typeof setTimeout> | undefined
      let expired = false
      const ended = new Promise<never>((_, reject) => {
        current.signal.addEventListener(
          'abort',
          () => reject(current.signal.reason),
          { once: true },
        )
        deadline = setTimeout(() => {
          expired = true
          reject(new ApiError({ kind: 'unavailable' }))
          current.abort()
        }, CHECK_TIMEOUT_MS)
      })
      let next = status.current
      try {
        const { integration } = await Promise.race([
          getIntegration(id, current.signal),
          ended,
        ])
        // An answer that lands just as the check is cancelled is dropped.
        if (current.signal.aborted) return
        next = integration.status
        status.current = next
        const at = Date.now()
        setState((previous) => advance(previous, integration, at))
      } catch (error) {
        // Cancelled by an action's answer, a hidden tab or leaving the page.
        if (current.signal.aborted && !expired) return
        if (isUnauthenticated(error)) sessionEnded()
        else setState((previous) => ({ ...previous, checkError: error }))
      } finally {
        clearTimeout(deadline)
      }
      scheduleAfterAnswer(next)
    }

    function onVisibilityChange() {
      if (document.visibilityState === 'visible') {
        scheduleAt(lastCheckAt.current + WAITING_CHECK_MS)
      } else {
        clearTimeout(timer)
        controller?.abort()
      }
    }

    scheduleAfterAnswer(status.current)
    controls.current = {
      checkNow: () => void check(),
      answered: (current) => {
        controller?.abort()
        status.current = current
        scheduleAfterAnswer(current)
      },
    }
    document.addEventListener('visibilitychange', onVisibilityChange)
    return () => {
      controls.current = null
      document.removeEventListener('visibilitychange', onVisibilityChange)
      clearTimeout(timer)
      controller?.abort()
    }
  }, [id])

  const replace = useCallback((next: Integration) => {
    const at = Date.now()
    setState((previous) => advance(previous, next, at))
    controls.current?.answered(next.status)
  }, [])

  const refresh = useCallback(() => controls.current?.checkNow(), [])

  const clearEnding = useCallback(() => {
    setState((previous) => ({ ...previous, ending: null }))
  }, [])

  const markUnverified = useCallback((error: unknown) => {
    setState((previous) => ({ ...previous, checkError: error }))
  }, [])

  return {
    integration: state.integration,
    reportedAt: state.reportedAt,
    checkError: state.checkError,
    ending: state.ending,
    clearEnding,
    markUnverified,
    replace,
    refresh,
  }
}
