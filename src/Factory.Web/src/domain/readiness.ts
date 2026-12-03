import type { ProjectCheck, ReadinessGroup, ReadinessItem } from '../api/types'

/** The order of the groups on the check list. */
export const READINESS_GROUPS: readonly ReadinessGroup[] = ['profile', 'access', 'agents', 'build', 'gates', 'security']

/** The worst status of the items, what is off aside: what the screen warns with. */
export function readinessVerdict(items: readonly ReadinessItem[]): 'ok' | 'warning' | 'failed' {
  if (items.some((i) => i.status === 'failed')) return 'failed'
  if (items.some((i) => i.status === 'warning')) return 'warning'
  return 'ok'
}

/** The items by group, in the screen's order; groups without items are left out. */
export function groupItems(items: readonly ReadinessItem[]): { group: ReadinessGroup; items: ReadinessItem[] }[] {
  return READINESS_GROUPS.map((group) => ({ group, items: items.filter((i) => i.group === group) })).filter((g) => g.items.length > 0)
}

/**
 * An item's key split into what was checked and its subject: `gate.unit` has no subject, `skill:.factory/skills/x`
 * is a skill with its path, `restore:dotnet restore` a restore command.
 */
export function splitKey(key: string): { kind: string; subject?: string } {
  const at = key.indexOf(':')
  return at < 0 ? { kind: key } : { kind: key.slice(0, at), subject: key.slice(at + 1) }
}

/** Whether pages outside the settings warn about the check: it found a failure, could not run, or is older than the profile. */
export function checkNeedsAttention(check: ProjectCheck | undefined): 'failed' | 'stale' | null {
  if (!check) return null
  if (check.status === 'failed' || (check.status === 'done' && check.verdict === 'failed')) return 'failed'
  if (check.stale) return 'stale'
  return null
}
