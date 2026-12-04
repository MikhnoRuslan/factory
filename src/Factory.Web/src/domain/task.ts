import i18n from '../i18n'
import type { Executor, StepKind, StepRun, StepState, Task, TaskStatus, WaitingKind } from '../api/types'

/** The 8 segments of the mini pipeline shown in task lists. */
type PipelineKind = Exclude<StepKind, 'judge' | 'security_review' | 'release_notes' | 'custom'>
/**
 * How a task is named on screen: its ticket or issue, else its number (`#42`); the mock's ids are already keys. A Jira
 * task's reference is the issue's browse URL (T-013): only its key (`ORD-7`) is shown.
 */
export function taskKey(task: Pick<Task, 'id' | 'externalRef'>): string {
  const jira = task.externalRef?.match(/\/browse\/([A-Z][A-Z0-9_]+-\d+)$/)
  if (jira) return jira[1]!
  return task.externalRef ?? (/^\d+$/.test(task.id) ? `#${task.id}` : task.id)
}

export const PIPELINE: PipelineKind[] = ['refinement', 'planning', 'plan_approval', 'implement', 'write_tests', 'critic', 'acceptance', 'publish']

export function pipelineSegments(task: Task): { kind: StepKind; label: string; state: StepState }[] {
  return PIPELINE.map((kind) => {
    const label = i18n.t(`pipeline.${kind}`)
    // Judge is shown inside the critic segment (a failed judge means the critic loop ended in STOP), the security
    // review inside acceptance (it is acceptance's last check), release notes inside the PR segment: the PR text is
    // written right before the PR.
    const runs = task.steps.filter(
      (s) =>
        s.kind === kind ||
        (kind === 'critic' && s.kind === 'judge') ||
        (kind === 'acceptance' && s.kind === 'security_review') ||
        (kind === 'publish' && s.kind === 'release_notes'),
    )
    const last = runs.at(-1)
    // Release notes done but Publish not yet run: the PR is still to come.
    if (last?.kind === 'release_notes' && last.state === 'done') return { kind, label, state: 'running' }
    // A check that ran to the end but failed the change (acceptance, security review) is a failed segment.
    if (last?.state === 'done' && last.verdict === 'fail') return { kind, label, state: 'failed' }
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

// Labels are looked up at render time, so they follow the current interface language.
export const statusLabel = (status: TaskStatus) => i18n.t(`status.${status}`)
export const waitingLabel = (kind: WaitingKind) => i18n.t(`waiting.${kind}`)

/**
 * Why a task stopped, worded from its code; the engine's message stays a detail where it says more than the code (which
 * fix or step failed, and with what error). A task without a code (the mock's older seed, a human cancel) shows its text.
 */
export function stopText(task: Task): { title: string; detail?: string } {
  const message = task.stopReason ?? (task.waiting?.kind === 'stop' ? task.waiting.summary : undefined)
  if (!task.stopCode) return { title: message ?? '' }
  const title = i18n.t(`stopCode.${task.stopCode}`, { count: task.criticRound })
  const detailed = task.stopCode === 'fixes_exhausted' || task.stopCode === 'custom_step_failed' || task.stopCode === 'step_failed'
    || task.stopCode === 'branch_conflict' || task.stopCode === 'task_blocked' || task.stopCode === 'needs_human'
  return { title, detail: detailed ? message : undefined }
}

/** The short label of a STOP in lists: which gate stopped the task. */
export const stopLabel = (task: Task) => (task.stopCode ? i18n.t(`stopShort.${task.stopCode}`) : waitingLabel('stop'))
export const waitingAction = (kind: WaitingKind) => i18n.t(`waitingAction.${kind}`)
export const executorLabel = (executor: Executor) => i18n.t(`executor.${executor}`)
export const stepStateLabel = (state: StepState) => i18n.t(`stepState.${state}`)

/**
 * Display name of a step: built-in steps are named by kind in the interface language,
 * custom steps keep the name the project gave them.
 */
export function stepName(step: { kind: StepKind; name: string; executor?: Executor }): string {
  if (step.kind === 'custom') return step.name
  if (step.kind === 'judge' && step.executor === 'human') return i18n.t('stepName.humanDecision')
  return i18n.t(`stepName.${step.kind}`)
}

/** What a step does, for tooltips; custom steps use their own description or a generic text. */
export function stepDescription(step: { kind: StepKind; executor?: Executor; description?: string; customKind?: 'agent' | 'command' }): string {
  if (step.kind === 'custom') return step.description?.trim() || i18n.t(step.customKind === 'command' ? 'stepInfo.customCommand' : 'stepInfo.customAgent')
  if (step.kind === 'judge' && step.executor === 'human') return i18n.t('stepInfo.humanDecision')
  return i18n.t(`stepInfo.${step.kind}`)
}

export function stepDetail(step: StepRun): string {
  // The limits live in the project profile; lists show the current number only.
  if (step.fix) return i18n.t('step.fix', { n: step.fix })
  if (step.round) return i18n.t('step.round', { n: step.round })
  return ''
}

/** Newest first, like a notification feed: what just arrived is on top. STOP stands out by colour and has its own tab. */
export function byNewest(a: Task, b: Task) {
  return (b.waiting?.since ?? 0) - (a.waiting?.since ?? 0)
}

/** STOP ahead of everything else, otherwise the order is kept; for short lists such as the dashboard's top three. */
export function stopFirst(items: Task[]): Task[] {
  const rank = (t: Task) => (t.waiting?.kind === 'stop' ? 0 : 1)
  return [...items].sort((a, b) => rank(a) - rank(b))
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
  const waiting = tasks.filter((t) => t.status === 'waiting_human' && t.waiting)
  const prReview: Task[] = tasks
    .filter((t) => t.status === 'done' && t.outcome === 'pr_open')
    .map((t) => ({ ...t, waiting: { kind: 'pr_review', since: t.updatedAt, summary: i18n.t('waiting.prReviewSummary') } }))
  return [...waiting, ...prReview].sort(byNewest)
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
