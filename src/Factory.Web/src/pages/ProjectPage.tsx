import { useTranslation } from 'react-i18next'
import { Link, useNavigate, useParams } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { Task } from '../api/types'
import { usePageTitle } from '../hooks/usePageTitle'
import { NowCell } from '../components/TaskTable'
import { ErrorBox, Loading, Pipe, StatusIcon } from '../components/ui'
import { waitingLabel, taskKey } from '../domain/task'
import { useUrlPagination } from '../hooks/usePagination'
import { Pagination } from '../components/Pagination'
import { needsReview } from '../domain/memory'
import { ReadinessBanner } from '../components/ReadinessBanner'

const COLUMNS = [
  { id: 'queue', title: 'project.colQueue', match: (t) => t.status === 'queued' || t.status === 'paused' },
  { id: 'running', title: 'project.colRunning', match: (t) => t.status === 'running' },
  { id: 'waiting', title: 'project.colWaiting', match: (t) => t.status === 'waiting_human' },
  { id: 'done', title: 'project.colDone', match: (t) => t.status === 'done' },
  { id: 'cancelled', title: 'project.colStopped', match: (t) => t.status === 'cancelled' || t.status === 'stopped' },
] as const satisfies readonly { id: string; title: string; match: (t: Task) => boolean }[]

export function ProjectPage() {
  const { t } = useTranslation()
  const { id = '' } = useParams()
  const tasksQ = useQuery((a) => a.listTasks())
  const projectsQ = useQuery((a) => a.listProjects())
  const memoryQ = useQuery((a) => a.listMemory(id), [id])
  const project = projectsQ.data?.find((p) => p.id === id)
  usePageTitle(project?.name ?? id, { label: t('project.crumb') })

  if (tasksQ.error) return <main className="main"><ErrorBox error={tasksQ.error} /></main>
  if (!tasksQ.data || !projectsQ.data) return <main className="main"><Loading /></main>
  if (!project) return <main className="main"><div className="empty">{t('project.notFound', { id })}</div></main>
  const tasks = tasksQ.data.filter((x) => x.projectId === id)
  const running = tasks.filter((x) => x.status === 'running').length
  const toReview = (memoryQ.data ?? []).filter(needsReview).length

  return (
    <main className="main">
      <div className="page-head">
        <span className="project-dot" style={{ background: project.color, width: 12, height: 12 }} />
        <h1>{project.name}</h1>
        <span className="subtitle">
          {project.scm === 'local'
            ? <span className="mono">{project.repoUrl}</span>
            : <a href={project.repoUrl} target="_blank" rel="noreferrer">{t(`scm.${project.scm}`)}</a>} · <span className="mono">{project.defaultBranch}</span> · {project.scm === 'local' ? t('project.branchOnly') : project.mergePolicy === 'auto_merge' ? t('project.autoMerge') : t('project.prOnly')} · {t('project.slots', { running, max: project.maxParallel })}
        </span>
        <div className="actions">
          <Link className="btn" to={`/projects/${id}/memory`}>
            {t('memory.open')}
            {toReview > 0 && <span className="badge-count" aria-label={t('project.memoryToReview', { count: toReview })}>{toReview}</span>}
          </Link>
          <Link className="btn" to={`/projects/${id}/settings`}>{t('project.settings')}</Link>
          <Link className="btn primary" to={`/tasks/new?project=${id}`}>{t('project.newTask')}</Link>
        </div>
      </div>
      <ReadinessBanner projectId={id} />
      <div className="board">
        {COLUMNS.map((col) => <Column key={col.id} title={t(col.title)} param={`${col.id}Page`} items={tasks.filter((x) => col.match(x))} />)}
      </div>
    </main>
  )
}

function Column({ title, param, items }: { title: string; param: string; items: Task[] }) {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const page = useUrlPagination(items, param)
  return (
    <section className="column" aria-label={title}>
      <div className="column-head">{title} <span className="count">{items.length}</span></div>
      {items.length === 0 && <div className="faint" style={{ padding: '4px 4px 8px', fontSize: 12 }}>{t('project.empty')}</div>}
      {page.items.map((task) => (
        <div
          key={task.id}
          className={`kcard${task.status === 'waiting_human' ? ' waiting' : ''}`}
          role="link"
          tabIndex={0}
          onClick={() => navigate(`/tasks/${task.id}`)}
          onKeyDown={(e) => { if (e.key === 'Enter') navigate(`/tasks/${task.id}`) }}
        >
          <div className="row"><StatusIcon status={task.status} /><span className="mono faint">{taskKey(task)}</span></div>
          <div>{task.title}</div>
          {task.waiting ? <span className="chip human">{waitingLabel(task.waiting.kind)}</span> : <NowCell task={task} />}
          {task.steps.length > 0 && <Pipe task={task} />}
        </div>
      ))}
      <Pagination page={page} label={title} compact />
    </section>
  )
}
