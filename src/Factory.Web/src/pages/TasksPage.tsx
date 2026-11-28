import { useSearchParams } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { Task } from '../api/types'
import { usePageTitle } from '../hooks/usePageTitle'
import { withoutPages } from '../hooks/usePagination'
import { TaskTable } from '../components/TaskTable'
import { ErrorBox, Loading } from '../components/ui'

const STATUS_FILTERS: { id: string; label: string; match: (t: Task) => boolean }[] = [
  { id: 'all', label: 'Все', match: () => true },
  { id: 'active', label: 'Идут', match: (t) => t.status === 'running' || t.status === 'queued' || t.status === 'paused' },
  { id: 'waiting', label: 'Ждут меня', match: (t) => t.status === 'waiting_human' },
  { id: 'finished', label: 'Завершены', match: (t) => t.status === 'done' || t.status === 'cancelled' || t.status === 'stopped' },
]

export function TasksPage() {
  usePageTitle('Все задачи')
  const tasksQ = useQuery((api) => api.listTasks())
  const projectsQ = useQuery((api) => api.listProjects())
  const [params, setParams] = useSearchParams()
  const status = params.get('status') ?? 'all'
  const project = params.get('project') ?? ''
  const source = params.get('source') ?? ''
  const q = params.get('q') ?? ''

  const update = (key: string, value: string) => {
    const next = withoutPages(params)
    if (value && value !== 'all') next.set(key, value)
    else next.delete(key)
    setParams(next, { replace: true })
  }

  if (tasksQ.error) return <main className="main"><ErrorBox error={tasksQ.error} /></main>
  if (!tasksQ.data || !projectsQ.data) return <main className="main"><Loading /></main>

  const statusMatch = STATUS_FILTERS.find((f) => f.id === status)?.match ?? (() => true)
  const filtered = tasksQ.data.filter((t) =>
    statusMatch(t) &&
    (!project || t.projectId === project) &&
    (!source || t.source === source) &&
    (!q || `${t.id} ${t.title}`.toLowerCase().includes(q.toLowerCase())))

  return (
    <main className="main">
      <div className="row wrap" style={{ marginBottom: 12 }}>
        <div className="segmented" role="group" aria-label="Статус">
          {STATUS_FILTERS.map((f) => (
            <button key={f.id} className={status === f.id ? 'active' : ''} aria-pressed={status === f.id} onClick={() => update('status', f.id)}>
              {f.label} <span className="faint">{tasksQ.data!.filter(f.match).length}</span>
            </button>
          ))}
        </div>
        <select className="select sm" aria-label="Проект" value={project} onChange={(e) => update('project', e.target.value)}>
          <option value="">Все проекты</option>
          {projectsQ.data.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
        </select>
        <select className="select sm" aria-label="Источник" value={source} onChange={(e) => update('source', e.target.value)}>
          <option value="">Все источники</option>
          <option value="manual">Ручные</option>
          <option value="github">GitHub</option>
          <option value="jira">Jira</option>
        </select>
        <input className="input sm" style={{ width: 220 }} placeholder="Фильтр по ID или названию" aria-label="Фильтр по ID или названию" value={q} onChange={(e) => update('q', e.target.value)} />
        <span className="spacer faint">{filtered.length} из {tasksQ.data.length}</span>
      </div>
      <TaskTable tasks={filtered} projects={projectsQ.data} empty="Под фильтр ничего не подходит" />
    </main>
  )
}
