import type { ReadinessItem, ReadinessStatus } from '../../api/types'
import { splitKey } from '../../domain/readiness'
import i18n from '../../i18n'
import { readiness as enReadiness } from '../../i18n/locales/en/readiness'

type KeyLabel = keyof typeof enReadiness.keys
type Code = keyof typeof enReadiness.codes

/** The mark of an item's status on the check list and next to a gate. */
export const READINESS_MARK: Record<ReadinessStatus, string> = { ok: '✓', warning: '⚠', failed: '✗', off: '–' }

/** What was checked: `gate.unit` → "Unit"; an unknown key is shown as it is. */
export function readinessLabel(key: string): { label: string; subject?: string } {
  const { kind, subject } = splitKey(key)
  const name = kind.replaceAll('.', '_')
  return { label: name in enReadiness.keys ? i18n.t(`readiness.keys.${name as KeyLabel}`) : kind, subject }
}

/** How it came out, worded from the code and its parameters; an unknown code is shown as it is. */
export function readinessText(item: ReadinessItem): string {
  if (item.status === 'off') return i18n.t('readiness.status.off')
  // The parameters differ per code: the typed overloads cannot follow a key picked at run time.
  const translate = i18n.t as unknown as (key: string, params: Record<string, string>) => string
  return item.code in enReadiness.codes ? translate(`readiness.codes.${item.code as Code}`, { ...item.params }) : item.code
}
