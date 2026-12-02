import { useTranslation } from 'react-i18next'
import { useSearchParams } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { Task } from '../api/types'
import { usePageTitle } from '../hooks/usePageTitle'
import { currentSearchParams, withoutPages } from '../hooks/usePagination'
import { TaskTable } from '../components/TaskTable'
import { ErrorBox, Loading } from '../components/ui'
import { taskKey } from '../domain/task'

const STATUS_FILTERS = [
  { id: 'all', label: 'tasks.filterAll', match: () => true },
  { id: 'active', label: 'tasks.filterActive', match: (t) => t.status === 'running' || t.status === 'queued' || t.status === 'paused' },
  { id: 'waiting', label: 'tasks.filterWaiting', match: (t) => t.status === 'waiting_human' },
  { id: 'finished', label: 'tasks.filterFinished', match: (t) => t.status === 'done' || t.status === 'cancelled' || t.status === 'stopped' },
] as const satisfies readonly { id: string; label: string; match: (t: Task) => boolean }[]

export function TasksPage() {
  const { t } = useTranslation()
  usePageTitle(t('tasks.title'))
  const tasksQ = useQuery((api) => api.listTasks())
  const projectsQ = useQuery((api) => api.listProjects())
  const [params, setParams] = useSearchParams()
  const status = params.get('status') ?? 'all'
  const project = params.get('project') ?? ''
  const source = params.get('source') ?? ''
  const q = params.get('q') ?? ''

  // Built from the live URL, so quick successive filter changes build on each other.
  const update = (key: string, value: string) => setParams(() => {
    const next = withoutPages(currentSearchParams())
    if (value && value !== 'all') next.set(key, value)
    else next.delete(key)
    return next
  }, { replace: true })

  if (tasksQ.error) return <main className="main"><ErrorBox error={tasksQ.error} /></main>
  if (!tasksQ.data || !projectsQ.data) return <main className="main"><Loading /></main>

  const statusMatch: (task: Task) => boolean = STATUS_FILTERS.find((f) => f.id === status)?.match ?? (() => true)
  const filtered = tasksQ.data.filter((task) =>
    statusMatch(task) &&
    (!project || task.projectId === project) &&
    (!source || task.source === source) &&
    (!q || `${taskKey(task)} ${task.title}`.toLowerCase().includes(q.toLowerCase())))

  return (
    <main className="main">
      <div className="row wrap" style={{ marginBottom: 12 }}>
        <div className="segmented" role="group" aria-label={t('tasks.statusGroup')}>
          {STATUS_FILTERS.map((f) => (
            <button key={f.id} className={status === f.id ? 'active' : ''} aria-pressed={status === f.id} onClick={() => update('status', f.id)}>
              {t(f.label)} <span className="faint">{tasksQ.data!.filter(f.match).length}</span>
            </button>
          ))}
        </div>
        <select className="select sm" aria-label={t('tasks.project')} value={project} onChange={(e) => update('project', e.target.value)}>
          <option value="">{t('tasks.allProjects')}</option>
          {projectsQ.data.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
        </select>
        <select className="select sm" aria-label={t('tasks.source')} value={source} onChange={(e) => update('source', e.target.value)}>
          <option value="">{t('tasks.allSources')}</option>
          <option value="manual">{t('source.manual')}</option>
          <option value="github">{t('source.github')}</option>
          <option value="jira">{t('source.jira')}</option>
        </select>
        <input className="input sm" style={{ width: 220 }} placeholder={t('tasks.filter')} aria-label={t('tasks.filter')} value={q} onChange={(e) => update('q', e.target.value)} />
        <span className="spacer faint">{t('tasks.counter', { shown: filtered.length, total: tasksQ.data.length })}</span>
      </div>
      <TaskTable tasks={filtered} projects={projectsQ.data} empty={t('tasks.nothingMatches')} />
    </main>
  )
}
