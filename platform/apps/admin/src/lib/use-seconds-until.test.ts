import { act, renderHook } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { formatClock, useSecondsUntil } from '@/lib/use-seconds-until'

const ENDS_AT = '2026-12-11T18:15:00Z'

describe('formatClock', () => {
  it.each([
    [900, '15:00'],
    [59, '0:59'],
    [5, '0:05'],
    [0, '0:00'],
  ])('shows %i seconds as %s', (seconds, text) => {
    expect(formatClock(seconds)).toBe(text)
  })
})

describe('useSecondsUntil', () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it('counts down one per second', async () => {
    vi.useFakeTimers({ now: Date.parse('2026-12-11T18:00:00Z') })
    const { result } = renderHook(() => useSecondsUntil(ENDS_AT))

    expect(result.current).toBe(900)
    await act(() => vi.advanceTimersByTimeAsync(1000))
    expect(result.current).toBe(899)
  })

  it('stops at 0', async () => {
    vi.useFakeTimers({ now: Date.parse(ENDS_AT) - 2000 })
    const { result } = renderHook(() => useSecondsUntil(ENDS_AT))

    expect(result.current).toBe(2)
    await act(() => vi.advanceTimersByTimeAsync(2000))
    expect(result.current).toBe(0)
    await act(() => vi.advanceTimersByTimeAsync(5000))
    expect(result.current).toBe(0)
  })

  it('is 0 for a time already past', () => {
    vi.useFakeTimers({ now: Date.parse(ENDS_AT) + 10_000 })
    const { result } = renderHook(() => useSecondsUntil(ENDS_AT))

    expect(result.current).toBe(0)
  })
})
