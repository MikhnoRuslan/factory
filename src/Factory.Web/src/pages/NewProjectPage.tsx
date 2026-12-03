import { useId, useRef, useState } from 'react'
import { Trans, useTranslation } from 'react-i18next'
import { useNavigate } from 'react-router-dom'
import { useApi } from '../api/context'
import type { MergePolicy, RepositoryInfo } from '../api/types'
import { usePageTitle } from '../hooks/usePageTitle'
import { useToast } from '../components/toast-context'
import { projectNameError } from '../domain/project'
import i18n, { errorText } from '../i18n'

/** Project colors: distinct in both themes and different from status colors. */
const PROJECT_COLORS = ['#5e6ad2', '#2f9e5b', '#c9a20a', '#d0568c', '#1e9bb8', '#8a5cf0', '#e0702e', '#6b7280']

/** `<code>` in a dictionary string renders as a monospace file name. */
const CODE = { code: <span className="mono" /> }

/**
 * Connecting a repository (ADR-0009): the factory reads it first, then imports `.factory/`
 * when it exists or creates its default profile, which is tuned on the settings page.
 */
export function NewProjectPage() {
  const { t } = useTranslation()
  usePageTitle(t('newProject.title'), { label: t('newProject.crumb') })
  const api = useApi()
  const toast = useToast()
  const navigate = useNavigate()
  const ids = { url: useId(), name: useId(), branch: useId(), parallel: useId() }

  const [url, setUrl] = useState('')
  const [checking, setChecking] = useState(false)
  // Errors are kept as values and turned into text at render time, so they follow a language switch.
  const [checkError, setCheckError] = useState<unknown>(null)
  const [repo, setRepo] = useState<RepositoryInfo | null>(null)
  // Only the latest check may fill the form: a slow answer for an edited URL is dropped.
  const inspectSeq = useRef(0)

  const [name, setName] = useState('')
  const [color, setColor] = useState(PROJECT_COLORS[3]!)
  const [branch, setBranch] = useState('main')
  const [profileSource, setProfileSource] = useState<'repo' | 'default'>('repo')
  const [merge, setMerge] = useState<MergePolicy>('pr_only')
  const [maxParallel, setMaxParallel] = useState(2)
  const [busy, setBusy] = useState(false)
  const [submitError, setSubmitError] = useState<unknown>(null)

  const inspect = async () => {
    if (!url.trim()) return
    const seq = ++inspectSeq.current
    setChecking(true)
    setCheckError(null)
    try {
      const info = await api.inspectRepository(url)
      if (seq !== inspectSeq.current) return
      setRepo(info)
      setName(info.name)
      setBranch(info.defaultBranch)
      setProfileSource(info.hasFactoryProfile ? 'repo' : 'default')
    } catch (e) {
      if (seq !== inspectSeq.current) return
      setRepo(null)
      setCheckError(e)
    } finally {
      if (seq === inspectSeq.current) setChecking(false)
    }
  }

  const nameCode = projectNameError(name)
  const nameError = nameCode ? t(`errors.${nameCode}`, { name }) : null

  const submit = async () => {
    if (!repo || nameError) return
    setBusy(true)
    setSubmitError(null)
    try {
      const project = await api.createProject({ repoUrl: repo.repoUrl, name, color, defaultBranch: branch, profileSource, mergePolicy: merge, maxParallel })
      if (profileSource === 'default') {
        toast.success(() => i18n.t('newProject.connectedDefault', { name: project.name }))
        navigate(`/projects/${project.id}/settings`)
      } else {
        toast.success(() => i18n.t('newProject.connectedImported', { name: project.name }))
        navigate(`/projects/${project.id}`)
      }
    } catch (e) {
      setSubmitError(e)
    } finally {
      setBusy(false)
    }
  }

  return (
    <main className="main">
      <div className="stack" style={{ maxWidth: 720 }}>
        <div className="page-head" style={{ marginBottom: 0 }}><h1>{t('newProject.title')}</h1></div>
        <div className="subtitle"><Trans i18nKey="newProject.subtitle" components={CODE} /></div>

        <section className="card">
          <div className="card-head">{t('newProject.repository.title')}</div>
          <div className="card-body stack">
            <form className="field" onSubmit={(e) => { e.preventDefault(); void inspect() }}>
              <label htmlFor={ids.url}>{t('newProject.repository.url')}</label>
              <div className="row">
                <input id={ids.url} className="input grow mono" value={url} autoFocus placeholder="https://github.com/acme/orders-api"
                  aria-invalid={checkError !== null} aria-describedby={checkError !== null ? `${ids.url}-error` : undefined}
                  // Another URL invalidates what was found for the previous one.
                  onChange={(e) => { inspectSeq.current++; setUrl(e.target.value); setRepo(null); setCheckError(null); setChecking(false); setSubmitError(null) }} />
                <button className="btn" type="submit" disabled={checking || !url.trim()}>{checking ? t('newProject.repository.checking') : t('newProject.repository.check')}</button>
              </div>
              {checkError !== null && <span id={`${ids.url}-error`} className="field-error" role="alert">{errorText(checkError)}</span>}
              <span className="hint">{t('newProject.repository.hint')}</span>
            </form>

            {repo && (
              <ul className="checklist" aria-label={t('newProject.repository.found')}>
                <li className="ok">
                  <Trans i18nKey="newProject.repository.access" values={{ scm: t(`scm.${repo.scm}`), branch: repo.defaultBranch }} components={CODE} />
                </li>
                {/* An imported profile keeps its own Publish PR setting: the readiness check warns when it is on. */}
                {repo.scm === 'local' && profileSource === 'default' && <li className="ok"><Trans i18nKey="newProject.repository.local" components={CODE} /></li>}
                <li className={repo.hasFactoryProfile ? 'ok' : 'warn'}>
                  <Trans i18nKey={repo.hasFactoryProfile ? 'newProject.repository.factoryFound' : 'newProject.repository.factoryMissing'} components={CODE} />
                </li>
                <li className={repo.hasAgentsMd ? 'ok' : 'warn'}>
                  <Trans i18nKey={repo.hasAgentsMd ? 'newProject.repository.agentsFound' : 'newProject.repository.agentsMissing'} components={CODE} />
                </li>
              </ul>
            )}
          </div>
        </section>

        {repo && (
          <section className="card">
            <div className="card-head">{t('newProject.project.title')}</div>
            <div className="card-body stack">
              <div className="grid-2">
                <div className="field">
                  <label htmlFor={ids.name}>{t('newProject.project.name')}</label>
                  <input id={ids.name} className="input mono" value={name} onChange={(e) => setName(e.target.value.trim().toLowerCase())} aria-invalid={!!nameError} />
                  {nameError ? <span className="field-error">{nameError}</span> : <span className="hint">{t('newProject.project.nameHint')}</span>}
                </div>
                <div className="field">
                  <label htmlFor={ids.branch}>{t('newProject.project.branch')}</label>
                  <select id={ids.branch} className="select" value={branch} onChange={(e) => setBranch(e.target.value)}>
                    {repo.branches.map((b) => <option key={b} value={b}>{b}</option>)}
                  </select>
                  <span className="hint">{t('newProject.project.branchHint')}</span>
                </div>
              </div>

              <fieldset className="field">
                <legend className="label">{t('newProject.project.color')}</legend>
                <div className="swatches">
                  {PROJECT_COLORS.map((c) => (
                    <label key={c} className="swatch" style={{ background: c }}>
                      <input type="radio" name="color" className="sr-only" checked={color === c} onChange={() => setColor(c)} aria-label={t('newProject.project.colorOption', { color: c })} />
                    </label>
                  ))}
                </div>
              </fieldset>

              <fieldset className="field">
                <legend className="label">{t('newProject.project.profile')}</legend>
                <label className="radio-row">
                  <input type="radio" name="profile" checked={profileSource === 'repo'} disabled={!repo.hasFactoryProfile} onChange={() => setProfileSource('repo')} />
                  <span>
                    <Trans i18nKey="newProject.project.importProfile" components={CODE} />
                    {!repo.hasFactoryProfile && <span className="faint">{t('newProject.project.importMissing')}</span>}
                  </span>
                </label>
                <label className="radio-row">
                  <input type="radio" name="profile" checked={profileSource === 'default'} onChange={() => setProfileSource('default')} />
                  <span>{t('newProject.project.defaultProfile')} <span className="faint">{t('newProject.project.defaultHint')}</span></span>
                </label>
              </fieldset>

              {profileSource === 'default' && (
                <div className="grid-2">
                  {repo.scm !== 'local' && <fieldset className="field">
                    <legend className="label">{t('newProject.project.release')}</legend>
                    <div className="segmented radio-segmented">
                      {([['pr_only', t('newProject.project.prOnly')], ['auto_merge', t('newProject.project.autoMerge')]] as const).map(([value, text]) => (
                        <label key={value} className={merge === value ? 'active' : ''}>
                          <input type="radio" name="merge" className="sr-only" checked={merge === value} onChange={() => setMerge(value)} />{text}
                        </label>
                      ))}
                    </div>
                  </fieldset>}
                  <div className="field">
                    <label htmlFor={ids.parallel}>{t('newProject.project.maxParallel')}</label>
                    <input id={ids.parallel} className="input" type="number" min={1} max={5} value={maxParallel}
                      step={1} onChange={(e) => setMaxParallel(Math.min(5, Math.max(1, Math.trunc(Number(e.target.value)) || 1)))} />
                  </div>
                </div>
              )}

              {submitError !== null && <div className="error-box" role="alert">{errorText(submitError)}</div>}
              <div className="row">
                <button className="btn primary lg" type="button" disabled={busy || !!nameError} onClick={() => void submit()}>
                  {busy ? t('newProject.connecting') : t('newProject.connect')}
                </button>
                <button className="btn ghost" type="button" onClick={() => navigate(-1)}>{t('newProject.cancel')}</button>
              </div>
            </div>
          </section>
        )}
      </div>
    </main>
  )
}
