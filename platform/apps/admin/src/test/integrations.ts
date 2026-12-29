import type { Integration } from '@/api/integrations'
import { jsonResponse } from '@/test/fetch-stub'

// Examples from the Admin API Contract, section 6.

/** When the example wait started: its code has 15 minutes left. */
export const WAIT_STARTED = Date.parse('2026-12-11T18:00:00Z')

const notConnected = {
  id: 'github',
  name: 'GitHub',
  status: 'not_connected',
} satisfies Integration

export const github = {
  notConnected,
  waiting: {
    ...notConnected,
    status: 'waiting',
    waiting: {
      type: 'code',
      expiresAt: '2026-12-11T18:15:00Z',
      code: 'WDJB-MJHT',
      url: 'https://github.com/login/device',
    },
  },
  connected: {
    ...notConnected,
    status: 'connected',
    account: { name: 'octocat' },
  },
  needsAttention: {
    ...notConnected,
    status: 'needs_attention',
    account: { name: 'octocat' },
  },
} satisfies Record<string, Integration>

/** The integration list; GitHub not connected unless others are given. */
export function integrationsResponse(...integrations: object[]): Response {
  return jsonResponse({
    integrations: integrations.length > 0 ? integrations : [notConnected],
  })
}

export function integrationResponse(integration: object): Response {
  return jsonResponse({ integration })
}

/** A disconnect answer: GitHub not connected, with `revoked` as given. */
export function disconnectedResponse(revoked: boolean): Response {
  return jsonResponse({ integration: notConnected, revoked })
}
