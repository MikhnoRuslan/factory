import { useTranslation } from 'react-i18next'
import { Link, useNavigate } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { Project, Task } from '../api/types'
import { usePageTitle } from '../hooks/usePageTitle'
import { TaskTable } from '../components/TaskTable'
import { ErrorBox, Loading, Metric, StatusIcon } from '../components/ui'
import { WaitingCard } from '../components/WaitingCard'
import { formatAgo, formatTokens } from '../domain/format'
import { inboxItems, startOfToday, stopFirst, totalTokens, taskKey } from '../domain/task'
import { useNow } from '../hooks/useNow'

export function DashboardPage() {
  const { t } = useTranslation()
  usePageTitle(t('dashboard.title'))
  const tasksQ = useQuery((api) => api.listTasks())
  const projectsQ = useQuery((api) => api.listProjects())
  const now = useNow(30_000)

  if (tasksQ.error) return <main className="main"><ErrorBox error={tasksQ.error} /></main>
  if (!tasksQ.data || !projectsQ.data) return <main className="main"><Loading /></main>
  const tasks = tasksQ.data
  const projects = projectsQ.data

  // The dashboard shows only three cards, so a STOP must not drop out of them.
  const waiting = stopFirst(inboxItems(tasks))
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
          <span className="section-title">{waiting.length > 0 ? t('dashboard.waitingForMe', { count: waiting.length }) : t('dashboard.nothingWaiting')}</span>
          <Link className="link" to="/inbox">{t('dashboard.openInbox')}</Link>
        </div>
        {waiting.length > 0 && (
          <div className="waiting-grid">
            {waiting.slice(0, 3).map((t) => <WaitingCard key={t.id} task={t} project={projects.find((p) => p.id === t.projectId)} />)}
          </div>
        )}
        {waiting.length > 3 && <div className="faint" style={{ marginTop: 6 }}>{t('dashboard.moreInInbox', { count: waiting.length - 3 })}</div>}
      </section>

      <section className="section">
        <div className="metrics">
          <Metric label={t('dashboard.runningNow')} value={running.length} sub={t('dashboard.slotsSub', { total: slots })} />
          <Metric label={t('dashboard.queued')} value={queued.length} sub={t('dashboard.queuedSub')} />
          <Metric label={t('dashboard.doneToday')} value={doneToday.length}
            sub={t('dashboard.doneTodaySub', { merged: doneToday.filter((x) => x.outcome === 'merged').length, review: doneToday.filter((x) => x.outcome === 'pr_open').length }) + (doneToday.some((x) => x.outcome === 'branch_ready') ? t('dashboard.doneTodayBranch', { count: doneToday.filter((x) => x.outcome === 'branch_ready').length }) : '')} />
          <Metric label={t('dashboard.tokensToday')} value={formatTokens(claude + codex)} sub={t('dashboard.tokensTodaySub', { claude: formatTokens(claude), codex: formatTokens(codex) })} />
        </div>
      </section>

      <section className="section">
        <div className="section-head">
          <span className="section-title">{t('dashboard.runningNow')}</span>
          <span className="faint">{t('dashboard.liveUpdates')}</span>
          <Link className="link" to="/tasks">{t('dashboard.allTasks')}</Link>
        </div>
        <TaskTable tasks={active} projects={projects} pageParam="activePage" empty={t('dashboard.emptyRunning')} />
      </section>

      <section className="section two-col">
        <div>
          <div className="section-head"><span className="section-title">{t('dashboard.projects')}</span><Link className="link" to="/projects/new">{t('dashboard.connectProject')}</Link></div>
          <ProjectsTable projects={projects} tasks={tasks} today={today} />
        </div>
        <div>
          <div className="section-head"><span className="section-title">{t('dashboard.recentlyFinished')}</span><Link className="link" to="/tasks?status=finished">{t('dashboard.history')}</Link></div>
          <div className="panel">
            {finished.length === 0 && <div className="empty">{t('dashboard.nothingFinished')}</div>}
            {finished.map((task) => (
              <Link key={task.id} className="feed-item" to={`/tasks/${task.id}`}>
                <StatusIcon status={task.status} />
                <span className="mono faint">{taskKey(task)}</span> {task.title}
                {task.outcome === 'merged' && <span className="chip done">{t('tasks.nowMerged')}</span>}
                {task.outcome === 'pr_open' && <span className="chip neutral">{t('tasks.nowPrReview')}</span>}
                {task.outcome === 'branch_ready' && <span className="chip neutral">{t('tasks.nowBranchReady')}</span>}
                {task.outcome === 'cancelled' && <span className="chip failed">{t('tasks.nowCancelled')}</span>}
                <span className="when">{formatAgo(task.updatedAt, now)}</span>
              </Link>
            ))}
          </div>
        </div>
      </section>
    </main>
  )
}

function ProjectsTable({ projects, tasks, today }: { projects: Project[]; tasks: Task[]; today: number }) {
  const { t } = useTranslation()
  const navigate = useNavigate()
  return (
    <div className="panel">
      <table className="list">
        <thead><tr><th>{t('dashboard.colProject')}</th><th>{t('dashboard.colSlots')}</th><th className="num">{t('dashboard.colQueue')}</th><th className="num">{t('dashboard.colDoneToday')}</th><th className="num">{t('dashboard.colStop')}</th><th className="num">{t('dashboard.colTokens')}</th><th>{t('dashboard.colRelease')}</th></tr></thead>
        <tbody>
          {projects.map((p) => {
            const mine = tasks.filter((x) => x.projectId === p.id)
            const running = mine.filter((x) => x.status === 'running').length
            const stops = mine.filter((x) => x.waiting?.kind === 'stop').length
            return (
              <tr key={p.id} onClick={() => navigate(`/projects/${p.id}`)}>
                <td><div className="cell-row"><span className="project-dot" style={{ background: p.color }} />{p.name}</div></td>
                <td>
                  <span className="slots" aria-label={t('dashboard.slotsBusy', { running, max: p.maxParallel })}>
                    {Array.from({ length: p.maxParallel }, (_, i) => <i key={i} className={i < running ? 'on' : ''} />)}
                  </span>
                </td>
                <td className="num">{mine.filter((x) => x.status === 'queued').length}</td>
                <td className="num">{mine.filter((x) => x.status === 'done' && x.updatedAt >= today).length}</td>
                <td className="num" style={stops ? { color: 'var(--st-failed)' } : undefined}>{stops}</td>
                <td className="num mono">{formatTokens(mine.reduce((s, x) => s + totalTokens(x), 0))}</td>
                <td className="muted">{p.scm === 'local' ? t('scm.local') : `${p.mergePolicy === 'auto_merge' ? t('dashboard.autoMerge') : t('dashboard.prOnly')} · ${t(`scm.${p.scm}`)}`}</td>
              </tr>
            )
          })}
        </tbody>
      </table>
    </div>
  )
}
