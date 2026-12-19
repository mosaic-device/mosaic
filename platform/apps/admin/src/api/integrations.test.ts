import { describe, expect, it } from 'vitest'
import { ApiError } from '@/api/errors'
import {
  cancelIntegration,
  connectIntegration,
  disconnectIntegration,
  getIntegration,
  listIntegrations,
} from '@/api/integrations'
import { jsonResponse, problemResponse, stubFetch } from '@/test/fetch-stub'
import {
  disconnectedResponse,
  github,
  integrationResponse,
  integrationsResponse,
} from '@/test/integrations'

async function apiFailure(promise: Promise<unknown>): Promise<ApiError> {
  const error: unknown = await promise.then(
    () => {
      throw new Error('Expected the request to fail')
    },
    (failure: unknown) => failure,
  )
  expect(error).toBeInstanceOf(ApiError)
  return error as ApiError
}

const other = { id: 'other', name: 'Other', status: 'not_connected' }

describe('listIntegrations', () => {
  it('GETs /api/integrations and returns them in order', async () => {
    const { calls } = stubFetch(integrationsResponse(github.connected, other))

    const result = await listIntegrations()

    expect(calls[0]?.url).toBe('/api/integrations')
    expect(calls[0]?.init.method).toBe('GET')
    expect(result).toEqual({ integrations: [github.connected, other] })
  })
})

describe('getIntegration', () => {
  it('GETs /api/integrations/{id} with the id encoded', async () => {
    const { calls } = stubFetch(integrationResponse(github.waiting))

    const result = await getIntegration('a b')

    expect(calls[0]?.url).toBe('/api/integrations/a%20b')
    expect(calls[0]?.init.method).toBe('GET')
    expect(result).toEqual({ integration: github.waiting })
  })
})

describe.each([
  ['connectIntegration', connectIntegration, 'connect'],
  ['cancelIntegration', cancelIntegration, 'cancel'],
] as const)('%s', (_, call, action) => {
  it('POSTs with no body', async () => {
    const { calls } = stubFetch(integrationResponse(github.notConnected))

    const result = await call('github')

    expect(calls[0]?.url).toBe(`/api/integrations/github/${action}`)
    expect(calls[0]?.init.method).toBe('POST')
    expect(calls[0]?.init.body).toBeUndefined()
    expect(result).toEqual({ integration: github.notConnected })
  })
})

describe('disconnectIntegration', () => {
  it('returns the integration and revoked', async () => {
    const { calls } = stubFetch(disconnectedResponse(false))

    const result = await disconnectIntegration('github')

    expect(calls[0]?.url).toBe('/api/integrations/github/disconnect')
    expect(calls[0]?.init.method).toBe('POST')
    expect(calls[0]?.init.body).toBeUndefined()
    expect(result).toEqual({ integration: github.notConnected, revoked: false })
  })
})

describe('shape checks', () => {
  it.each([
    github.notConnected,
    github.waiting,
    github.connected,
    github.needsAttention,
    { ...github.notConnected, lastAttempt: 'expired' },
    { ...github.needsAttention, lastAttempt: 'denied' },
    {
      ...github.waiting,
      waiting: { type: 'link', expiresAt: '2026-12-11T18:15:00Z' },
    },
    {
      ...github.connected,
      account: { name: 'octocat', avatar: 'x' },
      extra: 1,
    },
  ])('accepts %j', async (integration) => {
    stubFetch(integrationResponse(integration))

    await expect(getIntegration('github')).resolves.toEqual({ integration })
  })

  it.each([
    ['an unknown status', { ...github.notConnected, status: 'paused' }],
    ['waiting without waiting', { ...github.notConnected, status: 'waiting' }],
    [
      'waiting on another status',
      { ...github.connected, waiting: github.waiting.waiting },
    ],
    ['connected without account', { ...github.connected, account: undefined }],
    [
      'needs attention without account',
      { ...github.needsAttention, account: undefined },
    ],
    [
      'an account while not connected',
      { ...github.notConnected, account: { name: 'octocat' } },
    ],
    ['an account without a name', { ...github.connected, account: {} }],
    ['a missing id', { ...github.notConnected, id: undefined }],
    ['a missing name', { ...github.notConnected, name: undefined }],
    [
      'a lastAttempt that is not text',
      { ...github.notConnected, lastAttempt: 1 },
    ],
    [
      'a code wait without code',
      {
        ...github.waiting,
        waiting: { ...github.waiting.waiting, code: undefined },
      },
    ],
    [
      'a code wait without url',
      {
        ...github.waiting,
        waiting: { ...github.waiting.waiting, url: undefined },
      },
    ],
    [
      'a wait without type',
      {
        ...github.waiting,
        waiting: { ...github.waiting.waiting, type: undefined },
      },
    ],
    [
      'an unparseable expiresAt',
      {
        ...github.waiting,
        waiting: { ...github.waiting.waiting, expiresAt: 'soon' },
      },
    ],
    [
      'a url that is not https',
      {
        ...github.waiting,
        waiting: { ...github.waiting.waiting, url: 'javascript:alert(1)' },
      },
    ],
    [
      'a plain http url',
      {
        ...github.waiting,
        waiting: {
          ...github.waiting.waiting,
          url: 'http://github.com/login/device',
        },
      },
    ],
  ])('rejects %s as malformed', async (_, integration) => {
    stubFetch(integrationResponse(integration))

    expect((await apiFailure(getIntegration('github'))).kind).toBe('malformed')
  })

  it('rejects a list with one bad integration as malformed', async () => {
    stubFetch(
      integrationsResponse(github.connected, { ...other, status: 'paused' }),
    )

    expect((await apiFailure(listIntegrations())).kind).toBe('malformed')
  })

  it('rejects a disconnect answer without revoked as malformed', async () => {
    stubFetch(jsonResponse({ integration: github.notConnected }))

    expect((await apiFailure(disconnectIntegration('github'))).kind).toBe(
      'malformed',
    )
  })
})

describe('integration errors', () => {
  it.each([
    [404, 'integration_not_found', "There's no integration with that ID."],
    [
      409,
      'integration_connected',
      'GitHub is already connected; disconnect it first to connect another account.',
    ],
    [
      502,
      'integration_unavailable',
      "Couldn't reach GitHub; try again in a moment.",
    ],
  ])('reads %i %s as a problem', async (status, code, title) => {
    stubFetch(problemResponse({ status, code, title }))

    const error = await apiFailure(connectIntegration('github'))

    expect(error.kind).toBe('problem')
    expect(error.code).toBe(code)
    expect(error.title).toBe(title)
  })
})
