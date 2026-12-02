import { useTranslation } from 'react-i18next'
import { useNavigate } from 'react-router-dom'
import type { Project, Task } from '../api/types'
import { formatDuration, formatTokens } from '../domain/format'
import { currentStep, stepDetail, totalTokens, stepName, taskKey } from '../domain/task'
import { useNow } from '../hooks/useNow'
import { useUrlPagination } from '../hooks/usePagination'
import { Pagination } from './Pagination'
import { Chip, ExecutorChip, Pipe, StatusIcon } from './ui'

export function NowCell({ task }: { task: Task }) {
  const { t } = useTranslation()
  if (task.status === 'queued') {
    const r = task.queueReason ?? { code: 'waiting_for_slot' as const }
    const reason = r.code === 'no_free_slot' ? t('queue.no_free_slot', { running: r.running, capacity: r.capacity }) : t('queue.waiting_for_slot')
    return <Chip>{t('tasks.nowQueued', { reason })}</Chip>
  }
  if (task.status === 'paused') return <Chip>{t('tasks.nowPaused')}</Chip>
  if (task.status === 'cancelled') return <Chip tone="failed">{t('tasks.nowCancelled')}</Chip>
  if (task.status === 'done') return <Chip tone="done">{task.outcome === 'merged' ? t('tasks.nowMerged') : task.outcome === 'branch_ready' ? t('tasks.nowBranchReady') : t('tasks.nowPrReview')}</Chip>
  const step = currentStep(task)
  if (!step) return <Chip>—</Chip>
  return (
    <div className="cell-row">
      <ExecutorChip executor={step.executor}>{stepName(step)}</ExecutorChip>
      <span className="faint">{stepDetail(step)}</span>
    </div>
  )
}

export function StepElapsed({ task }: { task: Task }) {
  const now = useNow()
  const step = task.status === 'running' ? task.steps.findLast((s) => s.state === 'running') : undefined
  if (!step?.startedAt) return <span className="faint">—</span>
  return <>{formatDuration(now - step.startedAt)}</>
}

export function TaskTable({ tasks, projects, empty, pageParam = 'page' }: { tasks: Task[]; projects: Project[]; empty?: string; pageParam?: string }) {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const page = useUrlPagination(tasks, pageParam)
  const projectName = (id: string) => projects.find((p) => p.id === id)?.name ?? id
  if (tasks.length === 0) return <div className="panel"><div className="empty">{empty ?? t('tasks.noTasks')}</div></div>
  return (
    <div className="panel">
      <table className="list">
        <thead>
          <tr>
            <th style={{ width: 28 }}><span className="sr-only">{t('tasks.colStatus')}</span></th><th>{t('tasks.colId')}</th><th>{t('tasks.colTask')}</th>
            <th>{t('tasks.colProject')}</th><th>{t('tasks.colSteps')}</th><th>{t('tasks.colNow')}</th>
            <th className="num">{t('tasks.colStepTime')}</th><th className="num">{t('tasks.colTokens')}</th>
          </tr>
        </thead>
        <tbody>
          {page.items.map((task) => (
            <tr key={task.id} onClick={() => navigate(`/tasks/${task.id}`)} tabIndex={0} onKeyDown={(e) => { if (e.key === 'Enter') navigate(`/tasks/${task.id}`) }}>
              <td><StatusIcon status={task.status} /></td>
              <td className="id">{taskKey(task)}</td>
              <td className="title">{task.title}</td>
              <td className="muted">{projectName(task.projectId)}</td>
              <td><Pipe task={task} /></td>
              <td><NowCell task={task} /></td>
              <td className="num mono"><StepElapsed task={task} /></td>
              <td className="num mono">{totalTokens(task) > 0 ? formatTokens(totalTokens(task)) : <span className="faint">—</span>}</td>
            </tr>
          ))}
        </tbody>
      </table>
      <Pagination page={page} label={t('tasks.pagerLabel')} />
    </div>
  )
}
