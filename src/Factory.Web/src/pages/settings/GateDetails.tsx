import { useId, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import type { GateSetting, ProjectCheck } from '../../api/types'
import { Hint } from '../../components/Tooltip'
import { gateText, lastCheck } from './gateText'
import { READINESS_MARK } from './readinessText'

type ErrorFor = (path: string) => string | undefined

/**
 * What a security gate looks for, when it blocks and how the latest readiness check (T-035) found it; the policies
 * gate edits its forbidden paths here too (T-039).
 */
export function GateDetails({ gate, check, now, forbiddenPaths, errorFor, onPathsChange }: {
  gate: GateSetting
  check: ProjectCheck | undefined
  now: number
  forbiddenPaths: string[]
  errorFor: ErrorFor
  onPathsChange: (fn: (paths: string[]) => void) => void
}) {
  const { t } = useTranslation()
  const last = lastCheck(gate.kind, check, now)
  return (
    <div className="gate-detail">
      <span className="gate-detail-label">{t('settings.gates.checksLabel')}</span>
      <span>{gateText(gate.kind, 'checks')}</span>
      <span className="gate-detail-label">{t('settings.gates.blocksLabel')}</span>
      <span>{gateText(gate.kind, 'blocks')}</span>
      <span className="gate-detail-label">{t('settings.gates.lastCheck.label')}</span>
      <span className={`gate-check${last.status ? ` ${last.status}` : ' faint'}`}>
        {last.status && <span className="readiness-mark" aria-label={t(`readiness.status.${last.status}`)}>{READINESS_MARK[last.status]}</span>}
        {last.text}
      </span>
      {gate.kind === 'policies' && <ForbiddenPaths paths={forbiddenPaths} errorFor={errorFor} onChange={onPathsChange} />}
    </div>
  )
}

/** The policies gate's forbidden paths, one per line; none at all is warned about, since the gate then passes anything. */
function ForbiddenPaths({ paths, errorFor, onChange }: { paths: string[]; errorFor: ErrorFor; onChange: (fn: (paths: string[]) => void) => void }) {
  const { t } = useTranslation()
  // Only a line the user just added takes the focus, not the ones already there.
  const [added, setAdded] = useState(false)
  // A removed line's button goes away with it: the focus moves to "Add path" rather than getting lost.
  const addRef = useRef<HTMLButtonElement>(null)
  const errorId = useId()
  return (
    <div className="forbidden-paths" role="group" aria-label={t('settings.gates.forbidden.title')}>
      <span className="gate-detail-label">{t('settings.gates.forbidden.title')}</span>
      {paths.length === 0 && (
        <div className="banner warn" role="status">
          <div className="grow">{t('settings.gates.forbidden.empty')}</div>
        </div>
      )}
      {paths.map((path, i) => {
        const error = errorFor(`forbiddenPaths[${i}]`)
        const n = i + 1
        return (
          // Lines have no identity of their own; the values are controlled, so an index key keeps them right.
          <div key={i} className="forbidden-path">
            <input className="input sm mono" value={path} placeholder={t('settings.gates.forbidden.placeholder')}
              aria-label={t('settings.gates.forbidden.label', { n })} aria-invalid={!!error} aria-describedby={error ? `${errorId}-${i}` : undefined}
              autoFocus={added && i === paths.length - 1}
              onChange={(e) => onChange((list) => { list[i] = e.target.value })} />
            <Hint text={t('settings.gates.forbidden.remove', { n })} align="end">
              <button className="icon-btn danger" aria-label={t('settings.gates.forbidden.remove', { n })}
                onClick={() => { setAdded(false); onChange((list) => { list.splice(i, 1) }); addRef.current?.focus() }}>×</button>
            </Hint>
            {error && <span id={`${errorId}-${i}`} className="field-error">{error}</span>}
          </div>
        )
      })}
      <div className="row wrap">
        <button ref={addRef} className="btn sm" onClick={() => { setAdded(true); onChange((list) => { list.push('') }) }}>{t('settings.gates.forbidden.add')}</button>
        <span className="faint">{t('settings.gates.forbidden.hint')}</span>
      </div>
    </div>
  )
}
