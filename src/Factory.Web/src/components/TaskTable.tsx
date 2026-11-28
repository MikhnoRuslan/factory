import { useNavigate } from 'react-router-dom'
import type { Project, Task } from '../api/types'
import { formatDuration, formatTokens } from '../domain/format'
import { currentStep, stepDetail, totalTokens } from '../domain/task'
import { useNow } from '../hooks/useNow'
import { useUrlPagination } from '../hooks/usePagination'
import { Pagination } from './Pagination'
import { Chip, ExecutorChip, Pipe, StatusIcon } from './ui'

export function NowCell({ task }: { task: Task }) {
  if (task.status === 'queued') return <Chip>в очереди · {task.queueReason ?? 'ждёт слота'}</Chip>
  if (task.status === 'paused') return <Chip>пауза · пользователь</Chip>
  if (task.status === 'cancelled') return <Chip tone="failed">отменена</Chip>
  if (task.status === 'done') return <Chip tone="done">{task.outcome === 'merged' ? 'смёржено' : 'PR ждёт ревью'}</Chip>
  const step = currentStep(task)
  if (!step) return <Chip>—</Chip>
  return (
    <div className="cell-row">
      <ExecutorChip executor={step.executor}>{step.name}</ExecutorChip>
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
  const navigate = useNavigate()
  const page = useUrlPagination(tasks, pageParam)
  const projectName = (id: string) => projects.find((p) => p.id === id)?.name ?? id
  if (tasks.length === 0) return <div className="panel"><div className="empty">{empty ?? 'Задач нет'}</div></div>
  return (
    <div className="panel">
      <table className="list">
        <thead>
          <tr>
            <th style={{ width: 28 }}><span className="sr-only">Статус</span></th><th>ID</th><th>Задача</th><th>Проект</th><th>Шаги</th><th>Сейчас</th>
            <th className="num">Время шага</th><th className="num">Токены</th>
          </tr>
        </thead>
        <tbody>
          {page.items.map((t) => (
            <tr key={t.id} onClick={() => navigate(`/tasks/${t.id}`)} tabIndex={0} onKeyDown={(e) => { if (e.key === 'Enter') navigate(`/tasks/${t.id}`) }}>
              <td><StatusIcon status={t.status} /></td>
              <td className="id">{t.id}</td>
              <td className="title">{t.title}</td>
              <td className="muted">{projectName(t.projectId)}</td>
              <td><Pipe task={t} /></td>
              <td><NowCell task={t} /></td>
              <td className="num mono"><StepElapsed task={t} /></td>
              <td className="num mono">{totalTokens(t) > 0 ? formatTokens(totalTokens(t)) : <span className="faint">—</span>}</td>
            </tr>
          ))}
        </tbody>
      </table>
      <Pagination page={page} label="задачи" />
    </div>
  )
}
