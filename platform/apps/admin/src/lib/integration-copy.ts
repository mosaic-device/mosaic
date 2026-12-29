import { GitPullRequest, Plug, type LucideIcon } from 'lucide-react'
import type { Integration, IntegrationStatus } from '@/api/integrations'
import type { StatusTone } from '@/components/StatusIndicator'
import type { WaitEnding } from '@/lib/use-integration'

/**
 * What a card says that's specific to one service. Status, buttons and the
 * waiting steps come from the contract's fields; this table holds the rest.
 * A service the app doesn't know gets the plain words from `plainCopy`, with
 * no access note and no links.
 */
export type IntegrationCopy = {
  /** What the owner gets, while not connected. */
  about?: string
  /** What connecting allows, while not connected. */
  access?: string
  /** What the service is asking for, while waiting. */
  waitingAccess?: string
  connected: (account: string) => string
  needsAttention: (account: string) => string
  /** The disconnect dialog's description, by the status it opened from. */
  disconnect: {
    connected: (account: string) => string
    needsAttention: (account: string) => string
  }
  /** Steps the owner may need on the service; shown in every status. */
  help?: { label: string; href: string }
  /** Where to remove Mosaic by hand when a revoke isn't confirmed. */
  revokeByHand?: { label: string; href: string }
  /** Home's card icon. */
  icon: LucideIcon
}

const GITHUB_ACCESS =
  'read and write your repositories and read your notifications. Its access stays on this server.'

const COPY: Record<string, IntegrationCopy> = {
  github: {
    about: 'Review requests and failed workflow runs show up on your Mosaic.',
    access: `Connecting lets Mosaic ${GITHUB_ACCESS}`,
    waitingAccess: `GitHub asks you to let Mosaic ${GITHUB_ACCESS}`,
    connected: (account) =>
      `Connected as ${account}. Mosaic is watching for review requests and failed workflow runs.`,
    needsAttention: (account) =>
      `GitHub stopped accepting Mosaic's access for ${account}, so Mosaic isn't checking for activity. Reconnect to fix it.`,
    disconnect: {
      connected: (account) =>
        `Mosaic stops watching ${account}'s activity right away and asks GitHub to revoke its access. GitHub will email you that access was revoked. Notifications that haven't reached your Mosaic yet are dropped.`,
      needsAttention: (account) =>
        `Mosaic forgets ${account} and deletes its saved access. GitHub already stopped accepting it, so there's nothing to revoke.`,
    },
    help: {
      label: 'What you may need to do on GitHub',
      href: 'https://github.com/mosaic-device/mosaic/wiki/GitHub-Integration#3-connecting',
    },
    revokeByHand: {
      label: 'your GitHub settings',
      href: 'https://github.com/settings/applications',
    },
    icon: GitPullRequest,
  },
}

function plainCopy(name: string): IntegrationCopy {
  return {
    connected: (account) => `Connected as ${account}.`,
    needsAttention: (account) =>
      `${name} stopped accepting Mosaic's access for ${account}. Reconnect to fix it.`,
    disconnect: {
      connected: (account) =>
        `Mosaic stops using ${account} right away and asks ${name} to revoke its access.`,
      needsAttention: (account) =>
        `Mosaic forgets ${account} and deletes its saved access.`,
    },
    icon: Plug,
  }
}

export function copyFor(
  integration: Pick<Integration, 'id' | 'name'>,
): IntegrationCopy {
  return COPY[integration.id] ?? plainCopy(integration.name)
}

export type MessageTone = 'success' | 'neutral' | 'warning'

/**
 * What the card says when a wait it watched ended without the owner ending
 * it. A `lastAttempt` this app doesn't know reads like `failed`.
 */
export function endingMessage(
  ending: WaitEnding,
  name: string,
): { text: string; tone: MessageTone } {
  if (ending.kind === 'connected') {
    return { text: `Connected as ${ending.account}.`, tone: 'success' }
  }
  switch (ending.lastAttempt) {
    case 'expired':
      return {
        text: 'The code expired before it was entered. Connect again for a new code.',
        tone: 'neutral',
      }
    case 'denied':
      return {
        text: `You declined on ${name}, so Mosaic wasn't connected.`,
        tone: 'neutral',
      }
    default:
      return {
        text: `${name} ended the attempt without connecting. Try again.`,
        tone: 'warning',
      }
  }
}

/** Each status's words and dot. The words carry the meaning. */
export const STATUS_DISPLAY: Record<
  IntegrationStatus,
  { label: string; tone: StatusTone }
> = {
  not_connected: { label: 'Not connected', tone: 'neutral' },
  waiting: { label: 'Waiting for you', tone: 'neutral' },
  connected: { label: 'Connected', tone: 'success' },
  needs_attention: { label: 'Needs attention', tone: 'warning' },
}
