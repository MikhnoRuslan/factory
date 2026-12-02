import type { EvalCaseResult, EvalRun } from '../api/types'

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
