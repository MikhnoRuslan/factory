import { Link, useNavigate, useParams } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { Task } from '../api/types'
import { usePageTitle } from '../hooks/usePageTitle'
import { NowCell } from '../components/TaskTable'
import { ErrorBox, Loading, Pipe, StatusIcon } from '../components/ui'
import { WAITING_LABEL } from '../domain/task'
import { useUrlPagination } from '../hooks/usePagination'
import { Pagination } from '../components/Pagination'

const COLUMNS: { id: string; title: string; match: (t: Task) => boolean }[] = [
  { id: 'queue', title: 'Очередь', match: (t) => t.status === 'queued' || t.status === 'paused' },
  { id: 'running', title: 'Идут', match: (t) => t.status === 'running' },
  { id: 'waiting', title: 'Ждут человека', match: (t) => t.status === 'waiting_human' },
  { id: 'done', title: 'Готово', match: (t) => t.status === 'done' },
  { id: 'cancelled', title: 'Остановлены', match: (t) => t.status === 'cancelled' || t.status === 'stopped' },
]

export function ProjectPage() {
  const { id = '' } = useParams()
  const tasksQ = useQuery((a) => a.listTasks())
  const projectsQ = useQuery((a) => a.listProjects())
  const project = projectsQ.data?.find((p) => p.id === id)
  usePageTitle(project?.name ?? id, { label: 'Проекты' })

  if (tasksQ.error) return <main className="main"><ErrorBox error={tasksQ.error} /></main>
  if (!tasksQ.data || !projectsQ.data) return <main className="main"><Loading /></main>
  if (!project) return <main className="main"><div className="empty">Проект {id} не найден</div></main>
  const tasks = tasksQ.data.filter((t) => t.projectId === id)
  const running = tasks.filter((t) => t.status === 'running').length

  return (
    <main className="main">
      <div className="page-head">
        <span className="project-dot" style={{ background: project.color, width: 12, height: 12 }} />
        <h1>{project.name}</h1>
        <span className="subtitle">
          {project.scm === 'github' ? 'GitHub' : 'Bitbucket'} · {project.mergePolicy === 'auto_merge' ? 'auto-merge' : 'PR only'} · слоты {running}/{project.maxParallel}
        </span>
        <div className="actions">
          <Link className="btn" to={`/projects/${id}/settings`}>Настройки</Link>
          <Link className="btn primary" to={`/tasks/new?project=${id}`}>+ Задача</Link>
        </div>
      </div>
      <div className="board">
        {COLUMNS.map((col) => <Column key={col.id} title={col.title} param={`${col.id}Page`} items={tasks.filter(col.match)} />)}
      </div>
    </main>
  )
}

function Column({ title, param, items }: { title: string; param: string; items: Task[] }) {
  const navigate = useNavigate()
  const page = useUrlPagination(items, param)
  return (
    <section className="column" aria-label={title}>
      <div className="column-head">{title} <span className="count">{items.length}</span></div>
      {items.length === 0 && <div className="faint" style={{ padding: '4px 4px 8px', fontSize: 12 }}>пусто</div>}
      {page.items.map((t) => (
        <div
          key={t.id}
          className={`kcard${t.status === 'waiting_human' ? ' waiting' : ''}`}
          role="link"
          tabIndex={0}
          onClick={() => navigate(`/tasks/${t.id}`)}
          onKeyDown={(e) => { if (e.key === 'Enter') navigate(`/tasks/${t.id}`) }}
        >
          <div className="row"><StatusIcon status={t.status} /><span className="mono faint">{t.id}</span></div>
          <div>{t.title}</div>
          {t.waiting ? <span className="chip human">{WAITING_LABEL[t.waiting.kind]}</span> : <NowCell task={t} />}
          {t.steps.length > 0 && <Pipe task={t} />}
        </div>
      ))}
      <Pagination page={page} label={title} compact />
    </section>
  )
}
