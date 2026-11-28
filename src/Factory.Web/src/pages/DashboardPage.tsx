import { Link, useNavigate } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { Project, Task } from '../api/types'
import { usePageTitle } from '../hooks/usePageTitle'
import { TaskTable } from '../components/TaskTable'
import { ErrorBox, Loading, Metric, StatusIcon } from '../components/ui'
import { WaitingCard } from '../components/WaitingCard'
import { formatAgo, formatTokens } from '../domain/format'
import { inboxItems, startOfToday, totalTokens } from '../domain/task'
import { useNow } from '../hooks/useNow'

export function DashboardPage() {
  usePageTitle('Дашборд')
  const tasksQ = useQuery((api) => api.listTasks())
  const projectsQ = useQuery((api) => api.listProjects())
  const now = useNow(30_000)

  if (tasksQ.error) return <main className="main"><ErrorBox error={tasksQ.error} /></main>
  if (!tasksQ.data || !projectsQ.data) return <main className="main"><Loading /></main>
  const tasks = tasksQ.data
  const projects = projectsQ.data

  const waiting = inboxItems(tasks)
  const today = startOfToday(now)
  const active = tasks.filter((t) => t.status === 'running' || t.status === 'queued' || t.status === 'paused')
  const running = tasks.filter((t) => t.status === 'running')
  const queued = tasks.filter((t) => t.status === 'queued')
  const doneToday = tasks.filter((t) => t.status === 'done' && t.updatedAt >= today)
  const finished = tasks.filter((t) => t.status === 'done' || t.status === 'cancelled').sort((a, b) => b.updatedAt - a.updatedAt).slice(0, 5)
  const slots = projects.reduce((sum, p) => sum + p.maxParallel, 0)
  // Tokens of steps that started today (calendar day, local time).
  const todaySteps = tasks.flatMap((t) => t.steps).filter((s) => (s.startedAt ?? 0) >= today)
  const claude = todaySteps.filter((s) => s.executor === 'claude').reduce((sum, s) => sum + s.tokens, 0)
  const codex = todaySteps.filter((s) => s.executor === 'codex').reduce((sum, s) => sum + s.tokens, 0)

  return (
    <main className="main">
      <section className="section">
        <div className="section-head">
          <span className={`st ${waiting.length > 0 ? 'waiting' : 'done'}`} aria-hidden />
          <span className="section-title">{waiting.length > 0 ? `Ждёт меня · ${waiting.length}` : 'Ничего не ждёт вас'}</span>
          <Link className="link" to="/inbox">Открыть Inbox →</Link>
        </div>
        {waiting.length > 0 && (
          <div className="waiting-grid">
            {waiting.slice(0, 3).map((t) => <WaitingCard key={t.id} task={t} project={projects.find((p) => p.id === t.projectId)} />)}
          </div>
        )}
        {waiting.length > 3 && <div className="faint" style={{ marginTop: 6 }}>и ещё {waiting.length - 3} в Inbox</div>}
      </section>

      <section className="section">
        <div className="metrics">
          <Metric label="Идут сейчас" value={running.length} sub={`из ${slots} слотов по проектам`} />
          <Metric label="В очереди" value={queued.length} sub="ждут свободного слота" />
          <Metric label="Готово сегодня" value={doneToday.length}
            sub={`${doneToday.filter((t) => t.outcome === 'merged').length} смёржено, ${doneToday.filter((t) => t.outcome === 'pr_open').length} ждут ревью`} />
          <Metric label="Токены сегодня" value={formatTokens(claude + codex)} sub={`Claude ${formatTokens(claude)} · Codex ${formatTokens(codex)}`} />
        </div>
      </section>

      <section className="section">
        <div className="section-head">
          <span className="section-title">Идут сейчас</span>
          <span className="faint">обновляется вживую</span>
          <Link className="link" to="/tasks">Все задачи →</Link>
        </div>
        <TaskTable tasks={active} projects={projects} pageParam="activePage" empty="Сейчас ничего не идёт. Создайте задачу клавишей C." />
      </section>

      <section className="section two-col">
        <div>
          <div className="section-head"><span className="section-title">Проекты</span></div>
          <ProjectsTable projects={projects} tasks={tasks} today={today} />
        </div>
        <div>
          <div className="section-head"><span className="section-title">Недавно завершены</span><Link className="link" to="/tasks?status=finished">История →</Link></div>
          <div className="panel">
            {finished.length === 0 && <div className="empty">Пока ничего не завершено</div>}
            {finished.map((t) => (
              <Link key={t.id} className="feed-item" to={`/tasks/${t.id}`}>
                <StatusIcon status={t.status} />
                <span className="mono faint">{t.id}</span> {t.title}
                {t.outcome === 'merged' && <span className="chip done">смёржено</span>}
                {t.outcome === 'pr_open' && <span className="chip neutral">PR ждёт ревью</span>}
                {t.outcome === 'cancelled' && <span className="chip failed">отменена</span>}
                <span className="when">{formatAgo(t.updatedAt, now)}</span>
              </Link>
            ))}
          </div>
        </div>
      </section>
    </main>
  )
}

function ProjectsTable({ projects, tasks, today }: { projects: Project[]; tasks: Task[]; today: number }) {
  const navigate = useNavigate()
  return (
    <div className="panel">
      <table className="list">
        <thead><tr><th>Проект</th><th>Слоты</th><th className="num">Очередь</th><th className="num">Готово сегодня</th><th className="num">STOP</th><th className="num">Токены</th><th>Выпуск</th></tr></thead>
        <tbody>
          {projects.map((p) => {
            const mine = tasks.filter((t) => t.projectId === p.id)
            const running = mine.filter((t) => t.status === 'running').length
            const stops = mine.filter((t) => t.waiting?.kind === 'stop').length
            return (
              <tr key={p.id} onClick={() => navigate(`/projects/${p.id}`)}>
                <td><div className="cell-row"><span className="project-dot" style={{ background: p.color }} />{p.name}</div></td>
                <td>
                  <span className="slots" aria-label={`занято ${running} из ${p.maxParallel}`}>
                    {Array.from({ length: p.maxParallel }, (_, i) => <i key={i} className={i < running ? 'on' : ''} />)}
                  </span>
                </td>
                <td className="num">{mine.filter((t) => t.status === 'queued').length}</td>
                <td className="num">{mine.filter((t) => t.status === 'done' && t.updatedAt >= today).length}</td>
                <td className="num" style={stops ? { color: 'var(--st-failed)' } : undefined}>{stops}</td>
                <td className="num mono">{formatTokens(mine.reduce((s, t) => s + totalTokens(t), 0))}</td>
                <td className="muted">{p.mergePolicy === 'auto_merge' ? 'auto-merge' : 'PR only'} · {p.scm === 'github' ? 'GitHub' : 'Bitbucket'}</td>
              </tr>
            )
          })}
        </tbody>
      </table>
    </div>
  )
}
