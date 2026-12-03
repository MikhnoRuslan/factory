import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useApi, useQuery } from '../../api/context'
import { FactoryApiError } from '../../api/errors'
import type { ProjectVariable, VariableInput } from '../../api/types'
import { useToast } from '../../components/toast-context'
import { ErrorBox, Loading } from '../../components/ui'
import { formatTime } from '../../domain/format'
import { validateVariables } from '../../domain/variables'
import { errorText } from '../../i18n'

/** A row being edited; `saved` is the variable as stored, absent for a new row. */
interface Row {
  key: number
  name: string
  /** For a stored secret, empty keeps its value. */
  value: string
  secret: boolean
  forAgents: boolean
  saved?: ProjectVariable
}

let nextKey = 0
const toRow = (v: ProjectVariable): Row => ({ key: nextKey++, name: v.name, value: v.value ?? '', secret: v.secret, forAgents: v.forAgents, saved: v })

/** What the API gets for a row: a stored secret left empty keeps its value. */
function toInput(row: Row): VariableInput {
  const keep = row.saved?.secret === true && row.value === ''
  return { name: row.name.trim(), value: keep ? null : row.value, secret: row.secret, forAgents: row.forAgents, previous: row.saved?.name }
}

/**
 * The project's environment variables (T-045): the factory sets them for restore, build, the test gates and the test
 * services, and for agents' sessions when allowed. Secrets are never shown again once saved.
 */
export function VariablesTab({ projectId }: { projectId: string }) {
  const { t } = useTranslation()
  const api = useApi()
  const toast = useToast()
  const variablesQ = useQuery((a) => a.getProjectVariables(projectId), [projectId])
  const [rows, setRows] = useState<Row[] | null>(null)
  // What the save answered, shown until the query loads something newer than what it had then.
  const [saved, setSaved] = useState<{ over?: ProjectVariable[]; list: ProjectVariable[] } | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>(null)

  if (variablesQ.error) return <ErrorBox error={variablesQ.error} />
  if (!variablesQ.data) return <Loading />
  const stored = saved && saved.over === variablesQ.data ? saved.list : variablesQ.data
  // `rows` holds unsaved edits; without edits the tab shows what is stored.
  const shown = rows ?? stored.map(toRow)
  const dirty = rows !== null
  const edit = (key: number, change: (row: Row) => Row) => setRows(shown.map((r) => (r.key === key ? change(r) : r)))

  const save = async () => {
    const input = shown.map(toInput)
    const problem = validateVariables(input)
    const hidden = shown.find((r) => r.saved?.secret && !r.secret && r.value === '')
    if (problem || hidden) {
      setError(problem ? new FactoryApiError(problem.code, { name: problem.name }) : new FactoryApiError('variable_value_missing', { name: hidden!.name }))
      return
    }
    setBusy(true)
    setError(null)
    try {
      setSaved({ over: variablesQ.data, list: await api.saveProjectVariables(projectId, input) })
      setRows(null)
      variablesQ.reload()
      toast.success(t('settings.variables.saved'))
    } catch (e) {
      setError(e)
    } finally {
      setBusy(false)
    }
  }

  return (
    <section className="card">
      <div className="card-head">
        <span className="grow">{t('settings.variables.title')}</span>
        <button className="btn" disabled={!dirty || busy} onClick={() => { setRows(null); setError(null) }}>{t('settings.reset')}</button>
        <button className="btn primary" disabled={!dirty || busy} onClick={() => void save()}>{t('settings.save')}</button>
      </div>
      <div className="card-body stack">
        <div className="muted">{t('settings.variables.intro')}</div>
        {error !== null && <div className="error-box" role="alert">{errorText(error)}</div>}
        {/* Nothing changes while a save is on its way: what comes back replaces the rows. */}
        <fieldset className="variables-fields" disabled={busy}>
        {shown.length === 0
          ? <div className="faint">{t('settings.variables.empty')}</div>
          : (
            <table className="list variables-table">
              <thead>
                <tr>
                  <th>{t('settings.variables.name')}</th>
                  <th>{t('settings.variables.value')}</th>
                  <th>{t('settings.variables.secret')}</th>
                  <th>{t('settings.variables.forAgents')}</th>
                  <th>{t('settings.variables.updated')}</th>
                  <th aria-label={t('settings.variables.actions')} />
                </tr>
              </thead>
              <tbody>
                {shown.map((row) => (
                  <tr key={row.key}>
                    <td>
                      <input className="input mono" value={row.name} aria-label={t('settings.variables.name')} spellCheck={false}
                        placeholder="ConnectionStrings__Default" onChange={(e) => edit(row.key, (r) => ({ ...r, name: e.target.value }))} />
                    </td>
                    <td>
                      <input className="input mono" type={row.secret ? 'password' : 'text'} value={row.value} autoComplete="new-password" spellCheck={false}
                        aria-label={t('settings.variables.valueOf', { name: row.name })}
                        placeholder={row.saved?.secret ? t('settings.variables.secretStored') : ''}
                        onChange={(e) => edit(row.key, (r) => ({ ...r, value: e.target.value }))} />
                    </td>
                    <td>
                      <input type="checkbox" checked={row.secret} aria-label={t('settings.variables.secretOf', { name: row.name })}
                        // A new secret is kept from agents; letting it through is a separate, deliberate tick.
                        onChange={(e) => edit(row.key, (r) => ({ ...r, secret: e.target.checked, forAgents: e.target.checked ? false : r.forAgents }))} />
                    </td>
                    <td>
                      <input type="checkbox" checked={row.forAgents} aria-label={t('settings.variables.forAgentsOf', { name: row.name })}
                        onChange={(e) => edit(row.key, (r) => ({ ...r, forAgents: e.target.checked }))} />
                      {row.secret && row.forAgents && <span className="variables-warning">{t('settings.variables.agentSecret')}</span>}
                    </td>
                    <td className="faint">{row.saved ? `${row.saved.updatedBy} · ${formatTime(row.saved.updatedAt)}` : t('settings.variables.new')}</td>
                    <td>
                      <button className="btn ghost sm" aria-label={t('settings.variables.remove', { name: row.name })}
                        onClick={() => setRows(shown.filter((r) => r.key !== row.key))}>×</button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        <div className="row">
          <button className="btn variables-add" onClick={() => setRows([...shown, { key: nextKey++, name: '', value: '', secret: false, forAgents: true }])}>
            {t('settings.variables.add')}
          </button>
          <span className="hint">{t('settings.variables.hint')}</span>
        </div>
        </fieldset>
      </div>
    </section>
  )
}
