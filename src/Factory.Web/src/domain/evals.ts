import type { EvalCaseResult, EvalCaseStory, EvalRun } from '../api/types'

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
  return {
    total,
    ok,
    passRate: total ? ok / total : 0,
    avgTokens: total ? run.cases.reduce((s, c) => s + c.tokens, 0) / total : 0,
    avgMinutes: total ? run.cases.reduce((s, c) => s + c.minutes, 0) / total : 0,
  }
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
