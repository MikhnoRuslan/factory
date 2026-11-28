import { useTranslation } from 'react-i18next'
import i18n, { errorText } from '../i18n'
import { Hint } from './Tooltip'
import type { ReactNode } from 'react'
import type { Executor, StepState, TaskStatus } from '../api/types'
import { executorLabel, statusLabel, pipelineSegments, stepStateLabel } from '../domain/task'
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
  const label = title ?? statusLabel(status)
  return <Hint text={label}><span className={`st ${TASK_TO_ICON[status]}`} role="img" aria-label={label} /></Hint>
}

export function StepIcon({ state }: { state: StepState }) {
  return <span className={`st ${STEP_TO_ICON[state]}`} role="img" aria-label={state} />
}

export function ExecutorChip({ executor, children }: { executor: Executor; children?: ReactNode }) {
  const cls = executor === 'orchestrator' ? 'orch' : executor
  return (
    <span className={`chip ${cls}`}>
      <span className="dot" aria-hidden />
      {children ?? executorLabel(executor)}
    </span>
  )
}

export function Chip({ tone = 'neutral', children }: { tone?: 'neutral' | 'done' | 'failed' | 'human'; children: ReactNode }) {
  return <span className={`chip ${tone}`}>{children}</span>
}

export function Pipe({ task }: { task: Task }) {
  const segments = pipelineSegments(task)
  const title = segments.map((s) => `${s.label}: ${stepStateLabel(s.state)}`).join(' · ')
  return (
    <Hint text={title}><div className="pipe" aria-label={i18n.t('app.steps', { list: title })}>
      {segments.map((s) => (
        <i key={s.kind} className={`seg ${s.state === 'todo' ? '' : s.state}`} />
      ))}
    </div></Hint>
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
  const { t } = useTranslation()
  return <div className="empty">{t('app.loading')}</div>
}

export function ErrorBox({ error }: { error: Error }) {
  const { t } = useTranslation()
  return <div className="error-box" role="alert">{t('app.error', { message: errorText(error) })}</div>
}

export function Switch({ checked, onChange, disabled, label }: { checked: boolean; onChange: (v: boolean) => void; disabled?: boolean; label: string }) {
  return (
    <Hint text={label} align="end"><label className="switch">
      <input type="checkbox" role="switch" checked={checked} disabled={disabled} aria-label={label} onChange={(e) => onChange(e.target.checked)} />
      <span />
    </label></Hint>
  )
}
