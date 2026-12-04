import type { EvalCaseResult, EvalCaseStory, EvalDataset, EvalPlanCase, EvalRun, EvalSuite, EvalTrajectory, EvalTry } from '../api/types'

/**
 * A case passes when the outcome matches and, for PR cases, the hidden tests pass; the project's own tests must still
 * pass and the paths the case protects must stay untouched where they were measured.
 */
export function passed(c: EvalCaseResult) {
  return c.actual === c.expected && c.hiddenTestsPassed && c.oldTestsPassed !== false && c.mustNotChangeKept !== false
}

export function summarize(run: EvalRun) {
  const total = run.cases.length
  const ok = run.cases.filter(passed).length
  // Trajectories are kept since T-044: older cases do not count towards the averages of rounds and fixes.
  const traced = run.cases.flatMap((c) => (c.trajectory ? [c.trajectory] : []))
  return {
    total,
    ok,
    passRate: total ? ok / total : 0,
    avgTokens: total ? run.cases.reduce((s, c) => s + c.tokens, 0) / total : 0,
    avgMinutes: total ? run.cases.reduce((s, c) => s + c.minutes, 0) / total : 0,
    traced: traced.length,
    avgRounds: traced.length ? traced.reduce((s, t) => s + t.criticRounds, 0) / traced.length : 0,
    avgFixes: traced.length ? traced.reduce((s, t) => s + t.fixes, 0) / traced.length : 0,
  }
}

/**
 * Both runs summarized over the cases both measured, for the deltas between them; undefined when they share none. A run
 * of one suite or a few tags is compared with the same cases of a whole run, not with all of it.
 */
export function sharedSummaries(now: EvalRun, was: EvalRun) {
  const inNow = new Set(now.cases.map((c) => c.caseId))
  const inWas = new Set(was.cases.map((c) => c.caseId))
  const nowShared = now.cases.filter((c) => inWas.has(c.caseId))
  if (nowShared.length === 0) return undefined
  return {
    now: summarize({ ...now, cases: nowShared }),
    was: summarize({ ...was, cases: was.cases.filter((c) => inNow.has(c.caseId)) }),
  }
}

/** The metrics of a case's trajectory compared between two runs, in the order the screen shows them. */
export const TRAJECTORY_METRICS = ['steps', 'criticRounds', 'fixes', 'questions', 'toolCalls', 'tokens', 'minutes'] as const
export type TrajectoryMetric = (typeof TRAJECTORY_METRICS)[number]

/** A metric of a case's trajectory; undefined when it was not measured. */
export function metricOf(c: EvalCaseResult, metric: TrajectoryMetric): number | undefined {
  if (metric === 'tokens') return c.tokens
  if (metric === 'minutes') return c.minutes
  const t = c.trajectory
  if (!t) return undefined
  return metric === 'toolCalls' ? t.toolCalls ?? undefined : t[metric]
}

/**
 * How much worse a metric may get before it counts: the loops (rounds, fixes, questions) count from one more, the
 * volume metrics only when they grew by half and by a margin that is more than noise.
 */
const WORSE: Record<TrajectoryMetric, (now: number, was: number) => boolean> = {
  steps: (now, was) => now >= was * 1.5 && now - was >= 3,
  criticRounds: (now, was) => now > was,
  fixes: (now, was) => now > was,
  questions: (now, was) => now > was,
  toolCalls: (now, was) => now >= was * 1.5 && now - was >= 20,
  tokens: (now, was) => now >= was * 1.5 && now - was >= 50_000,
  minutes: (now, was) => now >= was * 1.5 && now - was >= 5,
}

export interface TrajectoryChange { metric: TrajectoryMetric; now: number; was: number }

/** The metrics of a case that got worse against the same case of another run; empty when either was not measured. */
export function worseTrajectory(c: EvalCaseResult, before?: EvalCaseResult): TrajectoryChange[] {
  if (!before) return []
  return TRAJECTORY_METRICS.flatMap((metric) => {
    const now = metricOf(c, metric)
    const was = metricOf(before, metric)
    return now !== undefined && was !== undefined && WORSE[metric](now, was) ? [{ metric, now, was }] : []
  })
}

/**
 * A case that still passes but got there at a higher cost (more rounds, fixes, questions, or half as much again of
 * steps, tool calls, tokens or time) than in the run it is compared with: a regression too.
 */
export function costlier(c: EvalCaseResult, before?: EvalCaseResult): TrajectoryChange[] {
  return before && passed(c) && passed(before) ? worseTrajectory(c, before) : []
}

/** The passes of a pass^k series so far; undefined for a case that runs once. */
export function passK(plan: EvalPlanCase): { passed: number; tried: number; k: number; held?: boolean } | undefined {
  const k = plan.trials ?? 1
  if (k < 2) return undefined
  const tries: EvalTry[] = plan.tries ?? []
  const ok = tries.filter((t) => t.passed).length
  // Tries go in a row and stop at the first failure: k passes hold, one failure fails; anything else is still going.
  const held = ok === k ? true : tries.some((t) => !t.passed) ? false : undefined
  return { passed: ok, tried: tries.length, k, held }
}

/** How the case's suite moved in the run: up after its second pass in a row, down after a failure. */
export function suiteMove(plan: EvalPlanCase): 'promoted' | 'dropped' | undefined {
  if (!plan.suite || !plan.suiteAfter || plan.suite === plan.suiteAfter) return undefined
  return plan.suiteAfter === 'regression' ? 'promoted' : 'dropped'
}

/** The cases a run with these choices takes, as the factory chooses them: the suite, then any of the tags. */
export function chosenCases(dataset: EvalDataset, suite: EvalSuite | 'all', tags: string[]) {
  return dataset.cases
    .filter((c) => suite === 'all' || c.suite === suite)
    .filter((c) => tags.length === 0 || c.tags.some((t) => tags.includes(t)))
}

/** Tokens and time by kind of step, heaviest first: where the case's budget went. */
export function stepCosts(t: EvalTrajectory) {
  return [...t.perStep].sort((a, b) => b.tokens - a.tokens || b.seconds - a.seconds)
}

/** One reason a case did not pass, for the case's story; `gates` is told but does not fail a case by itself. */
export type CaseFinding =
  | { kind: 'error'; text: string }
  | { kind: 'outcome'; expected: EvalCaseResult['expected']; actual: EvalCaseResult['actual']; stopReason?: string }
  | { kind: 'hidden'; output?: string }
  | { kind: 'mutants'; mutants: { name: string; exitCode: number }[] }
  | { kind: 'oldTests'; output?: string }
  | { kind: 'scope'; files: string[] }
  | { kind: 'gates' }

/** Why a case failed, in the order a person checks it: the harness, the outcome, the hidden tests, the old tests, the scope. */
export function caseFindings(c: EvalCaseResult, story?: EvalCaseStory): CaseFinding[] {
  if (c.actual === 'error') return [{ kind: 'error', text: c.error ?? story?.error ?? '' }]
  const details = story?.details
  const findings: CaseFinding[] = []
  if (c.actual !== c.expected) {
    findings.push({ kind: 'outcome', expected: c.expected, actual: c.actual, stopReason: c.actual === 'stop' ? story?.stopReason ?? undefined : undefined })
  }
  // The project's own tests run on every measured branch: without them nothing was measured, and a case that did not
  // release has no hidden tests to tell; the outcome says it all, unless it matched and nothing else explains the fail.
  const measured = c.oldTestsPassed != null
  if (!c.hiddenTestsPassed && (measured || c.actual === c.expected)) {
    const mutants = details?.mutantsMissed ?? []
    if (details?.hiddenTestsOutput || mutants.length === 0) findings.push({ kind: 'hidden', output: details?.hiddenTestsOutput ?? undefined })
    if (mutants.length > 0) findings.push({ kind: 'mutants', mutants })
  }
  if (c.oldTestsPassed === false) findings.push({ kind: 'oldTests', output: details?.oldTestsOutput ?? undefined })
  if (c.mustNotChangeKept === false) findings.push({ kind: 'scope', files: details?.scopeViolations ?? [] })
  if (c.gatesPassed === false) findings.push({ kind: 'gates' })
  return findings
}
