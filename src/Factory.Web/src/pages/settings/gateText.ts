import type { ProjectCheck, ReadinessStatus } from '../../api/types'
import { formatAgoPhrase } from '../../domain/format'
import i18n from '../../i18n'
import { settings as en } from '../../i18n/locales/en/settings'
import { readinessText } from './readinessText'

/** The texts of a gate the settings screen shows: its name, its tooltip, what it looks for, when it blocks. */
export type GatePart = 'kind' | 'info' | 'checks' | 'blocks'

/**
 * A gate's text by its id, so a new gate needs only its strings: without its own string a gate is named by its id and
 * described with a generic text.
 */
export function gateText(kind: string, part: GatePart): string {
  const own: Record<string, string> = en.gates[part]
  if (Object.hasOwn(own, kind)) {
    // The key is picked at run time: the typed overloads cannot follow it.
    return (i18n.t as unknown as (key: string) => string)(`settings.gates.${part}.${kind}`)
  }
  switch (part) {
    case 'kind': return kind
    case 'blocks': return i18n.t('settings.gates.fallback.blocks')
    default: return i18n.t('settings.gates.fallback.checks')
  }
}

const statusRank: Record<ReadinessStatus, number> = { off: 0, ok: 1, warning: 2, failed: 3 }

/**
 * The gate's item of the latest finished readiness check (`gate.<id>`), worded as the check list words it; while a
 * check runs, before the first one, or when the check itself failed, that instead.
 */
export function lastCheck(kind: string, check: ProjectCheck | undefined, now: number): { status?: ReadinessStatus; text: string } {
  if (!check || check.status === 'none') return { text: i18n.t('settings.gates.lastCheck.none') }
  if (check.status === 'requested' || check.status === 'running') return { text: i18n.t('settings.gates.lastCheck.running') }
  if (check.status === 'failed') return { text: i18n.t('settings.gates.lastCheck.failed') }
  // A gate can have several items (SCA: `gate.sca` for OSV-Scanner, `gate.sca.dotnet` for .NET, T-042): the worst one.
  const item = check.items
    .filter((i) => i.key === `gate.${kind}` || i.key.startsWith(`gate.${kind}.`))
    .sort((a, b) => statusRank[b.status] - statusRank[a.status])[0]
  if (!item) return { text: i18n.t('settings.gates.lastCheck.absent') }
  const parts = [readinessText(item)]
  if (check.finishedAt != null) parts.push(i18n.t('settings.gates.lastCheck.ago', { ago: formatAgoPhrase(check.finishedAt, now) }))
  if (check.stale) parts.push(i18n.t('settings.gates.lastCheck.stale'))
  return { status: item.status, text: parts.join(' · ') }
}
