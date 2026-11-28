import type { Executor, StepKind, StepRun, StepState, Task, TaskStatus, WaitingKind } from '../api/types'

/** The 8 segments of the mini pipeline shown in task lists. */
export const PIPELINE: { kind: StepKind; label: string }[] = [
  { kind: 'refinement', label: 'Refine' },
  { kind: 'planning', label: 'Plan' },
  { kind: 'plan_approval', label: 'Approve' },
  { kind: 'implement', label: 'Implement' },
  { kind: 'write_tests', label: 'Tests' },
  { kind: 'critic', label: 'Critic' },
  { kind: 'acceptance', label: 'Приёмка' },
  { kind: 'publish', label: 'PR' },
]

export function pipelineSegments(task: Task): { kind: StepKind; label: string; state: StepState }[] {
  return PIPELINE.map(({ kind, label }) => {
    // Judge is shown inside the critic segment: a failed judge means the critic loop ended in STOP.
    const runs = task.steps.filter((s) => s.kind === kind || (kind === 'critic' && s.kind === 'judge'))
    const last = runs.at(-1)
    if (last) return { kind, label, state: last.state }
    if (kind === 'plan_approval' && task.source !== 'manual' && task.steps.length > 0) return { kind, label, state: 'skipped' }
    return { kind, label, state: 'todo' }
  })
}

export function currentStep(task: Task): StepRun | undefined {
  return task.steps.findLast((s) => s.state === 'running' || s.state === 'waiting' || s.state === 'failed') ?? task.steps.at(-1)
}

export function totalTokens(task: Task): number {
  return task.steps.reduce((sum, s) => sum + s.tokens, 0)
}

export function tokensBy(task: Task, executor: Executor): number {
  return task.steps.filter((s) => s.executor === executor).reduce((sum, s) => sum + s.tokens, 0)
}

export const STATUS_LABEL: Record<TaskStatus, string> = {
  queued: 'В очереди',
  running: 'Идёт',
  waiting_human: 'Ждёт человека',
  paused: 'Пауза',
  done: 'Готово',
  stopped: 'STOP',
  cancelled: 'Отменена',
}

export const WAITING_LABEL: Record<WaitingKind, string> = {
  stop: 'STOP',
  answers: 'Вопросы агента',
  plan_approval: 'План на утверждение',
  pr_review: 'PR на ревью',
}

export const WAITING_ACTION: Record<WaitingKind, string> = {
  stop: 'Разобрать',
  answers: 'Ответить',
  plan_approval: 'Открыть план',
  pr_review: 'Открыть PR',
}

export const EXECUTOR_LABEL: Record<Executor, string> = {
  claude: 'Claude',
  codex: 'Codex',
  tool: 'Инструмент',
  human: 'Человек',
  orchestrator: 'Orchestrator',
}

export function stepDetail(step: StepRun): string {
  const parts: string[] = []
  // The limits live in the project profile; lists show the current number only.
  if (step.fix) parts.push(`фикс ${step.fix}`)
  else if (step.round) parts.push(`раунд ${step.round}`)
  return parts.join(' · ')
}

/** STOP first, then the longest waiting. */
export function byWaitingPriority(a: Task, b: Task) {
  const rank = (t: Task) => (t.waiting?.kind === 'stop' ? 0 : 1)
  return rank(a) - rank(b) || (a.waiting?.since ?? 0) - (b.waiting?.since ?? 0)
}

/** Where to handle a waiting task: STOP has its own screen, the rest is handled in Inbox. */
export function waitingLink(task: Task) {
  return task.waiting?.kind === 'stop' ? `/tasks/${task.id}/decision` : `/inbox?task=${task.id}`
}

/**
 * Everything that waits for a human: tasks in `waiting_human` with a payload, plus open PRs waiting for review.
 * Shared by Inbox, the sidebar badge and the dashboard so the three never disagree.
 */
export function inboxItems(tasks: Task[]): Task[] {
  const waiting = tasks.filter((t) => t.status === 'waiting_human' && t.waiting).sort(byWaitingPriority)
  const prReview: Task[] = tasks
    .filter((t) => t.status === 'done' && t.outcome === 'pr_open')
    .sort((a, b) => a.updatedAt - b.updatedAt)
    .map((t) => ({ ...t, waiting: { kind: 'pr_review', since: t.updatedAt, summary: 'Приёмка пройдена, PR ждёт ревью человека.' } }))
  return [...waiting, ...prReview]
}

export function startOfToday(now = Date.now()) {
  const d = new Date(now)
  return new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime()
}

export function isActive(task: Task) {
  return task.status === 'running' || task.status === 'queued' || task.status === 'paused'
}

export function isFinished(task: Task) {
  return task.status === 'done' || task.status === 'cancelled' || task.status === 'stopped'
}
