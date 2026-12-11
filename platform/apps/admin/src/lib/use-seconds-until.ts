import { useEffect, useState } from 'react'

/**
 * Whole seconds from now until `isoTime` on the browser's clock, counting
 * down each second and stopping at 0. The browser's clock can differ from
 * the server's, so this is for showing, never for deciding.
 */
export function useSecondsUntil(isoTime: string): number {
  const endsAt = Date.parse(isoTime)
  const [now, setNow] = useState(() => Date.now())

  useEffect(() => {
    const timer = setInterval(() => {
      const current = Date.now()
      setNow(current)
      if (current >= endsAt) clearInterval(timer)
    }, 1000)
    return () => clearInterval(timer)
  }, [endsAt])

  return Math.max(0, Math.ceil((endsAt - now) / 1000))
}

/** Minutes and seconds, such as `15:00` or `0:05`. */
export function formatClock(seconds: number): string {
  const minutes = Math.floor(seconds / 60)
  const rest = seconds % 60
  return `${minutes}:${String(rest).padStart(2, '0')}`
}
