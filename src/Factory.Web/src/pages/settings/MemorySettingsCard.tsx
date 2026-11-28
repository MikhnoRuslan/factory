import { useId } from 'react'
import { useTranslation } from 'react-i18next'
import { Link } from 'react-router-dom'
import type { MemorySettings, Profile } from '../../api/types'

const LINT = ['daily', 'weekly', 'manual'] as const satisfies readonly MemorySettings['lint'][]

/** The `memory` section of the profile (ADR-0018): context budget and lint schedule. Facts apply by rule, not by setting. */
export function MemorySettingsCard({ projectId, settings, budgetError, update }: {
  projectId: string
  settings: MemorySettings
  budgetError?: string
  update: (fn: (p: Profile) => void) => void
}) {
  const { t } = useTranslation()
  const ids = { budget: useId(), lint: useId() }
  return (
    <div className="card">
      <div className="card-head">{t('memory.settings.title')} <Link className="spacer" to={`/projects/${projectId}/memory`}>{t('memory.settings.openMemory')}</Link></div>
      <div className="card-body stack">
        <p className="muted" style={{ margin: 0, fontSize: 12 }}>{t('memory.settings.rules')}</p>
        <div className="field">
          <label htmlFor={ids.budget}>{t('memory.settings.budget')}</label>
          <input id={ids.budget} className="input" type="number" step={500} value={Number.isFinite(settings.budgetTokens) ? settings.budgetTokens : ''} aria-invalid={!!budgetError}
            onChange={(e) => update((p) => { p.memory.budgetTokens = e.target.value === '' ? Number.NaN : Number(e.target.value) })} />
          {budgetError && <span className="field-error">{budgetError}</span>}
        </div>
        <div className="field">
          <label htmlFor={ids.lint}>{t('memory.settings.lint')}</label>
          <select id={ids.lint} className="select" value={settings.lint} onChange={(e) => update((p) => { p.memory.lint = e.target.value as MemorySettings['lint'] })}>
            {LINT.map((l) => <option key={l} value={l}>{t(`memory.settings.lintOptions.${l}`)}</option>)}
          </select>
        </div>
      </div>
    </div>
  )
}
