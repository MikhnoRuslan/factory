import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useNavigate, useSearchParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import { usePageTitle } from '../hooks/usePageTitle'
import { useToast } from '../components/toast-context'
import { Loading } from '../components/ui'
import { errorText } from '../i18n'
import { taskKey } from '../domain/task'
import { isValidBranchName } from '../domain/branch'
import { ReadinessBanner } from '../components/ReadinessBanner'

/** Manual task: text first; refinement questions and plan approval then happen on the task page. */
export function NewTaskPage() {
  const { t } = useTranslation()
  usePageTitle(t('newTask.title'))
  const api = useApi()
  const toast = useToast()
  const navigate = useNavigate()
  const [params] = useSearchParams()
  const projectsQ = useQuery((a) => a.listProjects())
  const [projectId, setProjectId] = useState(params.get('project') ?? '')
  const [title, setTitle] = useState('')
  const [description, setDescription] = useState('')
  const [branch, setBranch] = useState('')
  const [touched, setTouched] = useState(false)
  const [busy, setBusy] = useState(false)

  if (!projectsQ.data) return <main className="main"><Loading /></main>
  // An unknown ?project= value falls back to the first project instead of creating an orphan task.
  const project = projectsQ.data.some((p) => p.id === projectId) ? projectId : projectsQ.data[0]?.id ?? ''
  const errors = {
    title: title.trim().length < 5 ? t('newTask.titleError') : undefined,
    description: description.trim().length < 20 ? t('newTask.descriptionError') : undefined,
    branch: branch.trim() && !isValidBranchName(branch.trim()) ? t('errors.branch_name_invalid', { branch: branch.trim() }) : undefined,
  }
  const valid = !errors.title && !errors.description && !errors.branch && !!project

  return (
    <main className="main">
      <form
        className="stack"
        style={{ maxWidth: 720 }}
        onSubmit={async (e) => {
          e.preventDefault()
          setTouched(true)
          if (!valid) return
          setBusy(true)
          try {
            const task = await api.createTask({ projectId: project, title, description, ...(branch.trim() ? { branch: branch.trim() } : {}) })
            toast.success(t('newTask.created', { id: taskKey(task) }))
            navigate(`/tasks/${task.id}`)
          } catch (err) {
            toast.error(errorText(err))
          } finally {
            setBusy(false)
          }
        }}
      >
        <div className="page-head" style={{ marginBottom: 0 }}><h1>{t('newTask.title')}</h1></div>
        <div className="subtitle">{t('newTask.subtitle')}</div>

        <div className="field">
          <label htmlFor="project">{t('newTask.project')}</label>
          <select id="project" className="select" value={project} onChange={(e) => setProjectId(e.target.value)}>
            {projectsQ.data.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
          </select>
        </div>
        {project && <ReadinessBanner projectId={project} />}
        <div className="field">
          <label htmlFor="title">{t('newTask.taskTitle')}</label>
          <input id="title" className="input" value={title} onChange={(e) => setTitle(e.target.value)} placeholder={t('newTask.titlePlaceholder')} aria-invalid={touched && !!errors.title} autoFocus />
          {touched && errors.title && <span className="field-error">{errors.title}</span>}
        </div>
        <div className="field">
          <label htmlFor="description">{t('newTask.description')}</label>
          <textarea id="description" className="textarea" style={{ minHeight: 180 }} value={description} onChange={(e) => setDescription(e.target.value)}
            placeholder={t('newTask.descriptionPlaceholder')} aria-invalid={touched && !!errors.description} />
          {touched && errors.description && <span className="field-error">{errors.description}</span>}
          <span className="hint">{t('newTask.hint')}</span>
        </div>
        <div className="field">
          <label htmlFor="branch">{t('newTask.branch')}</label>
          <input id="branch" className="input mono" value={branch} onChange={(e) => setBranch(e.target.value)} placeholder="factory/<task>"
            aria-invalid={touched && !!errors.branch} />
          {touched && errors.branch ? <span className="field-error">{errors.branch}</span> : <span className="hint">{t('newTask.branchHint')}</span>}
        </div>
        <div className="row">
          <button className="btn primary lg" type="submit" disabled={busy}>{t('newTask.create')}</button>
          <button className="btn ghost" type="button" onClick={() => navigate(-1)}>{t('newTask.cancel')}</button>
        </div>
      </form>
    </main>
  )
}
