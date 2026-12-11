import { requestJson } from '@/api/client'

// The integration endpoints in the Admin API Contract, section 6.

/** The four statuses every integration shares. */
export const INTEGRATION_STATUSES = [
  'not_connected',
  'waiting',
  'connected',
  'needs_attention',
] as const
export type IntegrationStatus = (typeof INTEGRATION_STATUSES)[number]

/** The owner opens `url` and enters `code` there, before `expiresAt`. */
export type CodeWaiting = {
  type: 'code'
  expiresAt: string
  code: string
  url: string
}

/**
 * A way of finishing this app doesn't know yet. The contract says to tell
 * the owner to finish on the service, and to offer Cancel.
 */
export type OtherWaiting = { type: string; expiresAt: string }

export type IntegrationWaiting = CodeWaiting | OtherWaiting

export function isCodeWaiting(
  waiting: IntegrationWaiting,
): waiting is CodeWaiting {
  return waiting.type === 'code'
}

/**
 * - `account` comes with `connected` and `needs_attention` only.
 * - `waiting` comes with `waiting` only.
 * - `lastAttempt` says why the latest wait ended without connecting:
 *   `expired`, `denied` or `failed`. Any other value counts as `failed`.
 */
export type Integration = {
  id: string
  name: string
  status: IntegrationStatus
  account?: { name: string }
  waiting?: IntegrationWaiting
  lastAttempt?: string
}
export type IntegrationList = { integrations: Integration[] }
export type IntegrationResult = { integration: Integration }
export type DisconnectResult = { integration: Integration; revoked: boolean }

/** Every integration this server supports, in the server's order. */
export function listIntegrations(
  signal?: AbortSignal,
): Promise<IntegrationList> {
  return requestJson('/api/integrations', { signal, check: isIntegrationList })
}

/** One integration as it is now. Poll it every 5 seconds while waiting. */
export function getIntegration(
  id: string,
  signal?: AbortSignal,
): Promise<IntegrationResult> {
  return requestJson(path(id), { signal, check: isIntegrationResult })
}

/**
 * Starts connecting. While a wait is live it returns the same code, so a
 * retry is safe. The answer can carry any status if a cancel or disconnect
 * won a race, so show what it says.
 */
export function connectIntegration(
  id: string,
  signal?: AbortSignal,
): Promise<IntegrationResult> {
  return requestJson(`${path(id)}/connect`, {
    method: 'POST',
    signal,
    check: isIntegrationResult,
  })
}

/**
 * Stops waiting. Safe to retry. The answer can be `connected` if the owner
 * approved first: cancel never disconnects.
 */
export function cancelIntegration(
  id: string,
  signal?: AbortSignal,
): Promise<IntegrationResult> {
  return requestJson(`${path(id)}/cancel`, {
    method: 'POST',
    signal,
    check: isIntegrationResult,
  })
}

/**
 * Removes Mosaic's access from any status, waiting up to 10 seconds for the
 * service. `revoked: false` means the service didn't confirm, so the owner
 * should remove Mosaic there. Safe to retry.
 */
export function disconnectIntegration(
  id: string,
  signal?: AbortSignal,
): Promise<DisconnectResult> {
  return requestJson(`${path(id)}/disconnect`, {
    method: 'POST',
    signal,
    check: isDisconnectResult,
  })
}

function path(id: string) {
  return `/api/integrations/${encodeURIComponent(id)}` as const
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null
}

function isTime(value: unknown): value is string {
  return typeof value === 'string' && !Number.isNaN(Date.parse(value))
}

function isWaiting(value: unknown): value is IntegrationWaiting {
  if (
    !isRecord(value) ||
    typeof value.type !== 'string' ||
    !isTime(value.expiresAt)
  ) {
    return false
  }
  if (value.type !== 'code') return true
  // The link opens in a new tab, so nothing but https gets one.
  return (
    typeof value.code === 'string' &&
    typeof value.url === 'string' &&
    value.url.startsWith('https://')
  )
}

function isIntegration(value: unknown): value is Integration {
  if (
    !isRecord(value) ||
    typeof value.id !== 'string' ||
    typeof value.name !== 'string' ||
    !(INTEGRATION_STATUSES as readonly unknown[]).includes(value.status)
  ) {
    return false
  }
  const hasAccount =
    value.status === 'connected' || value.status === 'needs_attention'
  const accountOk = hasAccount
    ? isRecord(value.account) && typeof value.account.name === 'string'
    : value.account === undefined
  const waitingOk =
    value.status === 'waiting'
      ? isWaiting(value.waiting)
      : value.waiting === undefined
  const lastAttemptOk =
    value.lastAttempt === undefined || typeof value.lastAttempt === 'string'
  return accountOk && waitingOk && lastAttemptOk
}

function isIntegrationList(json: unknown): json is IntegrationList {
  return (
    isRecord(json) &&
    Array.isArray(json.integrations) &&
    json.integrations.every(isIntegration)
  )
}

function isIntegrationResult(json: unknown): json is IntegrationResult {
  return isRecord(json) && isIntegration(json.integration)
}

function isDisconnectResult(json: unknown): json is DisconnectResult {
  return (
    isRecord(json) &&
    isIntegration(json.integration) &&
    typeof json.revoked === 'boolean'
  )
}
