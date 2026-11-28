import type { ReactNode } from 'react'
import type { Executor, StepState, TaskStatus } from '../api/types'
import { EXECUTOR_LABEL, STATUS_LABEL, pipelineSegments } from '../domain/task'
import type { Task } from '../api/types'

const STEP_TO_ICON: Record<StepState, string> = {
  todo: '',
  running: 'running',
  done: 'done',
  waiting: 'waiting',
  failed: 'failed',
  skipped: '',
}

const TASK_TO_ICON: Record<TaskStatus, string> = {
  queued: '',
  running: 'running',
  waiting_human: 'waiting',
  paused: 'paused',
  done: 'done',
  stopped: 'failed',
  cancelled: 'failed',
}

export function StatusIcon({ status, title }: { status: TaskStatus; title?: string }) {
  return <span className={`st ${TASK_TO_ICON[status]}`} role="img" aria-label={title ?? STATUS_LABEL[status]} title={title ?? STATUS_LABEL[status]} />
}

export function StepIcon({ state }: { state: StepState }) {
  return <span className={`st ${STEP_TO_ICON[state]}`} role="img" aria-label={state} />
}

export function ExecutorChip({ executor, children }: { executor: Executor; children?: ReactNode }) {
  const cls = executor === 'orchestrator' ? 'orch' : executor
  return (
    <span className={`chip ${cls}`}>
      <span className="dot" aria-hidden />
      {children ?? EXECUTOR_LABEL[executor]}
    </span>
  )
}

export function Chip({ tone = 'neutral', children }: { tone?: 'neutral' | 'done' | 'failed' | 'human'; children: ReactNode }) {
  return <span className={`chip ${tone}`}>{children}</span>
}

export function Pipe({ task }: { task: Task }) {
  const segments = pipelineSegments(task)
  const title = segments.map((s) => `${s.label}: ${s.state}`).join(' · ')
  return (
    <div className="pipe" title={title} aria-label={`Шаги: ${title}`}>
      {segments.map((s) => (
        <i key={s.kind} className={`seg ${s.state === 'todo' ? '' : s.state}`} />
      ))}
    </div>
  )
}

export function Kbd({ children }: { children: ReactNode }) {
  return <span className="kbd">{children}</span>
}

export function Metric({ label, value, sub }: { label: string; value: ReactNode; sub?: ReactNode }) {
  return (
    <div className="metric">
      <div className="metric-label">{label}</div>
      <div className="metric-value">{value}</div>
      {sub && <div className="metric-sub">{sub}</div>}
    </div>
  )
}

export function Loading() {
  return <div className="empty">Загрузка…</div>
}

export function ErrorBox({ error }: { error: Error }) {
  return <div className="error-box" role="alert">Ошибка: {error.message}</div>
}

export function Switch({ checked, onChange, disabled, label }: { checked: boolean; onChange: (v: boolean) => void; disabled?: boolean; label: string }) {
  return (
    <label className="switch" title={label}>
      <input type="checkbox" role="switch" checked={checked} disabled={disabled} aria-label={label} onChange={(e) => onChange(e.target.checked)} />
      <span />
    </label>
  )
}
