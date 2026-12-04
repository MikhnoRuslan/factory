import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useParams, useSearchParams } from 'react-router-dom'
import { useApi, useLatest, useQuery } from '../api/context'
import type { Profile, ProfileValidationError } from '../api/types'
import { DiffView } from '../components/DiffView'
import { useProjectName } from '../hooks/useProjectName'
import { usePageTitle } from '../hooks/usePageTitle'
import { useToast } from '../components/toast-context'
import { ErrorBox, Loading } from '../components/ui'
import { errorText, validationText } from '../i18n'
import { StepsByStage } from './settings/StepsByStage'
import { MemorySettingsCard } from './settings/MemorySettingsCard'
import { ProjectFilesTab } from './settings/ProjectFilesTab'
import { VariablesTab } from './settings/VariablesTab'
import { NotificationsCard } from './settings/NotificationsCard'
import { currentSearchParams } from '../hooks/usePagination'

const TABS = ['profile', 'files', 'variables'] as const
import { ReadinessCard } from './settings/ReadinessCard'
import { DeleteProjectCard } from './settings/DeleteProjectCard'

export function ProjectSettingsPage() {
  const { t } = useTranslation()
  const { id = '' } = useParams()
  const api = useApi()
  const toast = useToast()
  const profileQ = useQuery((a) => a.getProfile(id), [id])
  const projectName = useProjectName(id)
  const [draft, setDraft] = useState<Profile | null>(null)
  // The draft as it is now, for a save that answers after more edits were made.
  const draftRef = useLatest(draft)
  const [errors, setErrors] = useState<ProfileValidationError[]>([])
  const [showDiff, setShowDiff] = useState(false)
  const [params, setParams] = useSearchParams()
  // The tab is in the URL, so a link can open the project's skills and files or its variables directly.
  const tab = TABS.find((v) => v !== 'profile' && v === params.get('tab')) ?? 'profile'
  const setTab = (next: (typeof TABS)[number]) => {
    const search = currentSearchParams()
    if (next !== 'profile') search.set('tab', next)
    else search.delete('tab')
    setParams(search)
  }
  usePageTitle(t('settings.pageTitle'), { label: projectName, to: `/projects/${id}` })

  if (profileQ.error) return <main className="main"><ErrorBox error={profileQ.error} /></main>
  const server = profileQ.data?.projectId === id ? profileQ.data : undefined
  if (!server) return <main className="main"><Loading /></main>
  // `draft` holds unsaved edits of this project only; without edits the page shows the server copy.
  const edits = draft?.projectId === id ? draft : null
  const current = edits ?? server
  const dirty = edits !== null && JSON.stringify({ ...edits, version: 0, repoChange: undefined }) !== JSON.stringify({ ...server, version: 0, repoChange: undefined })
  const visibleErrors = edits ? errors : []
  const errorFor = (path: string) => {
    const error = visibleErrors.find((e) => e.path === path)
    return error ? validationText(error) : undefined
  }

  const update = (fn: (p: Profile) => void) => {
    const next = structuredClone(current)
    fn(next)
    setDraft(next)
    setErrors(api.validateProfile(next))
  }

  const save = async () => {
    if (!edits) return
    const submitted = edits
    let result: ProfileValidationError[]
    try {
      result = await api.saveProfile(submitted)
    } catch (e) {
      // A newer version was saved meanwhile (profile_outdated): the message says to reload; the edits stay.
      toast.error(errorText(e))
      return
    }

    // Edits made while the save was in flight are checked on their own: the answer is about the submitted copy.
    const latest = draftRef.current
    setErrors(latest === submitted || !latest ? result : api.validateProfile(latest))
    if (result.length === 0) {
      toast.success(t('settings.saved'))
      // Edits made while the save was in flight are not in it: they stay as the draft.
      setDraft((d) => (d === submitted ? null : d))
    } else {
      toast.error(t('settings.saveFailed'))
    }
  }

  const exportYaml = async () => {
    const yaml = await api.exportProfileYaml(id)
    const url = URL.createObjectURL(new Blob([yaml], { type: 'text/yaml' }))
    const a = document.createElement('a')
    a.href = url
    a.download = 'factory.yaml'
    a.click()
    URL.revokeObjectURL(url)
  }

  return (
    <main className="main">
      <div className="page-head">
        <h1>{t('settings.heading', { id: projectName })}</h1>
        <span className="subtitle">{t('settings.profileVersion', { n: server.version })}</span>
        {tab === 'profile' && (
          <div className="actions">
            <button className="btn" onClick={exportYaml}>{t('settings.exportYaml')}</button>
            <button className="btn" disabled={!dirty} onClick={() => { setDraft(null); setErrors([]) }}>{t('settings.reset')}</button>
            <button className="btn primary" disabled={!dirty || visibleErrors.length > 0} onClick={save}>{t('settings.save')}</button>
          </div>
        )}
      </div>

      <div className="tabs" role="tablist" aria-label={t('settings.tabs.label')}>
        {TABS.map((v) => (
          <button key={v} role="tab" aria-selected={tab === v} className={`tab${tab === v ? ' active' : ''}`} onClick={() => setTab(v)}>
            {t(`settings.tabs.${v}`)}
          </button>
        ))}
      </div>

      {tab === 'files' && <ProjectFilesTab projectId={id} profile={server} />}
      {/* Keyed: a draft of one project never reaches another's save. */}
      {tab === 'variables' && <VariablesTab key={id} projectId={id} />}

      {tab === 'profile' && server.repoChange && (
        <div className="banner warn" style={{ marginBottom: 12 }}>
          <div className="grow">
            <div className="banner-title">{t('settings.repoChange.title')}</div>
            <div className="muted">{t('settings.repoChange.description')}</div>
            {showDiff && <div style={{ marginTop: 8 }}><DiffView diff={server.repoChange.diff} /></div>}
          </div>
          <div className="actions">
            <button className="btn" onClick={() => setShowDiff((v) => !v)}>{showDiff ? t('settings.repoChange.hideDiff') : t('settings.repoChange.showDiff')}</button>
            <button className="btn primary" onClick={async () => {
              try { await api.importProfileFromRepo(id) } catch (e) { toast.error(errorText(e)); return }
              setDraft(null); setShowDiff(false); toast.success(t('settings.repoChange.imported'))
            }}>{t('settings.repoChange.import')}</button>
          </div>
        </div>
      )}

      {tab === 'profile' && visibleErrors.length > 0 && (
        <div className="error-box" role="alert" style={{ marginBottom: 12 }}>
          <div>{t('settings.errorsSummary')}</div>
          {visibleErrors.map((e) => <div key={e.path}><span className="mono">{e.path}</span>: {validationText(e)}</div>)}
        </div>
      )}

      {tab === 'profile' && <div style={{ marginBottom: 12 }}><ReadinessCard projectId={id} /></div>}

      {tab === 'profile' && <div className="settings-grid">
        <div className="stack">
          <StepsByStage profile={current} errorFor={errorFor} update={update}
            reviewerErrors={visibleErrors.filter((e) => e.path.startsWith('release.reviewers')).map(validationText)} />
          {/* In the column of the stages, so it is as wide as they are. */}
          <DeleteProjectCard projectId={id} name={projectName} />
        </div>

        <div className="stack">
          <div className="card">
            <div className="card-head">{t('settings.limits.title')}</div>
            <div className="card-body stack">
              <NumberField label={t('settings.thresholds.maxRounds')} value={current.thresholds.maxRounds} error={errorFor('thresholds.maxRounds')} onChange={(v) => update((p) => { p.thresholds.maxRounds = v })} />
              <NumberField label={t('settings.thresholds.maxFixes')} value={current.thresholds.maxFixes} error={errorFor('thresholds.maxFixes')} onChange={(v) => update((p) => { p.thresholds.maxFixes = v })} />
              <NumberField label={t('settings.limits.maxParallel')} value={current.maxParallel} error={errorFor('maxParallel')} onChange={(v) => update((p) => { p.maxParallel = v })} />
            </div>
          </div>
          <MemorySettingsCard projectId={id} settings={current.memory} budgetError={errorFor('memory.budgetTokens')} update={update} />
          {/* Keyed: a draft of one project's recipients never reaches another's save. */}
          <NotificationsCard key={id} projectId={id} />
        </div>
      </div>}


    </main>
  )
}

function NumberField({ label, value, error, onChange }: { label: string; value: number; error?: string; onChange: (v: number) => void }) {
  const id = useId()
  return (
    <div className="field">
      <label htmlFor={id}>{label}</label>
      <input id={id} className="input" type="number" value={Number.isFinite(value) ? value : ''} aria-invalid={!!error}
        onChange={(e) => onChange(e.target.value === '' ? Number.NaN : Number(e.target.value))} />
      {error && <span className="field-error">{error}</span>}
    </div>
  )
}
