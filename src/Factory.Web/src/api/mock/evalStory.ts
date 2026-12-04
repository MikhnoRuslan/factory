import type { EvalCaseResult, EvalCaseStory, EvalStoryEntry } from '../types'

const MINUTE = 60_000

/**
 * A made-up story of a mock eval case, shaped like the real API's: the steps a task of that kind goes through and, for
 * a failed case, where it went wrong. Built from the case alone, so every seeded run has one.
 */
export function evalCaseStory(runId: string, result: EvalCaseResult): EvalCaseStory {
  const start = Date.UTC(2026, 11, 1, 9, 0)
  const steps: EvalStoryEntry[] = []
  const step = (entry: Partial<EvalStoryEntry> & Pick<EvalStoryEntry, 'kind' | 'summary'>) => {
    const at = start + steps.length * 3 * MINUTE
    steps.push({
      id: String(steps.length + 1), name: entry.kind, executor: 'claude', model: 'opus-5.5', state: 'done', attempt: 1,
      startedAt: at, finishedAt: at + 2 * MINUTE, tokens: 12_000 + steps.length * 4_000,
      points: [], remarks: [], questions: [], ...entry,
    })
  }

  // A contradictory task is refused at refinement (T-037): nothing to plan, the simulator takes the STOP and cancels it.
  if (result.actual === 'stop' && result.expected === 'stop') {
    const reason = 'refinement refused the task: it asks for two rules that contradict each other'
    step({ kind: 'refinement', verdict: 'blocked', summary: 'The task asks for two rules that contradict each other.' })
    step({ kind: 'event', name: 'stopped', executor: 'orchestrator', model: null, tokens: 0, verdict: 'task_blocked', summary: reason })
    step({ kind: 'event', name: 'cancelled', executor: 'human', model: null, tokens: 0, summary: null })
    return {
      runId, caseId: result.caseId, status: 'done', expected: result.expected, actual: result.actual, error: null, taskId: result.taskId ?? null,
      taskStatus: 'cancelled', stopCode: 'task_blocked', stopReason: reason, details: null, steps,
    }
  }

  const asked = result.expected === 'question' || result.actual === 'question'
  step({
    kind: 'refinement',
    summary: asked ? 'The task leaves the rounding rule open.' : 'The task is clear.',
    questions: asked ? [{ text: 'Should totals round per line or per invoice?', answer: 'Per invoice.' }] : [],
  })
  step({ kind: 'planning', summary: 'Fix the calculation and cover it with a regression test.', points: ['Add a failing test', 'Fix the calculation', 'Run the suite'] })
  step({ kind: 'event', name: 'approve_plan', executor: 'human', model: null, tokens: 0, summary: null })
  step({ kind: 'implement', executor: 'codex', model: 'gpt-6.2-sol', round: 1, summary: 'Changed the calculation.', points: ['src/Billing/Totals.cs'] })
  step({ kind: 'write_tests', round: 1, summary: 'Added a regression test.', points: ['Totals_round_once (tests/Billing.Tests/TotalsTests.cs)'] })

  const stopped = result.actual === 'stop' && result.expected !== 'stop'
  if (stopped) {
    for (const round of [1, 2, 3]) {
      step({
        kind: 'critic', executor: 'codex', model: 'gpt-6.2-sol', round, verdict: 'reject', summary: 'The change breaks issued invoices.',
        remarks: [{ severity: 'high', text: 'Issued invoices would be recalculated.', file: 'src/Billing/Totals.cs', line: 42 }],
      })
    }
    step({ kind: 'judge', verdict: 'undecided', summary: 'Every round changes issued invoices; none is safe to take.' })
    step({ kind: 'event', name: 'stopped', executor: 'orchestrator', model: null, tokens: 0, verdict: 'judge_undecided', summary: 'The judge could not choose a round.' })
    step({ kind: 'event', name: 'cancelled', executor: 'human', model: null, tokens: 0, summary: null })
  } else {
    step({ kind: 'critic', executor: 'codex', model: 'gpt-6.2-sol', round: 1, verdict: 'accept', summary: 'The change is focused and tested.' })
    step({ kind: 'acceptance', executor: 'tool', model: null, tokens: 0, verdict: result.gatesPassed === false ? 'fail' : 'pass', summary: null,
      points: result.gatesPassed === false ? ['Unit tests: 1 of 40 failed'] : [] })
  }

  const hiddenFailed = result.expected === 'pr' && !result.hiddenTestsPassed && result.actual === 'pr'
  const details = hiddenFailed || result.oldTestsPassed === false || result.mustNotChangeKept === false
    ? {
        scopeViolations: result.mustNotChangeKept === false ? ['tests/Billing.Tests/TotalsTests.cs'] : [],
        oldTestsOutput: result.oldTestsPassed === false ? 'failed Totals_keep_issued_invoices (12ms)\n  Assert.Equal() Failure: 100.05 != 100.00\n\nTest run summary: Failed! total: 40, failed: 1' : null,
        hiddenTestsOutput: hiddenFailed ? 'failed Hidden.Totals_round_per_invoice (8ms)\n  Assert.Equal() Failure: 33.34 != 33.33\n\nTest run summary: Failed! total: 3, failed: 1' : null,
        mutantsMissed: [],
      }
    : null

  return {
    runId, caseId: result.caseId, status: result.actual === 'error' ? 'error' : 'done',
    expected: result.expected, actual: result.actual, error: result.error ?? null, taskId: result.taskId ?? null,
    taskStatus: stopped ? 'cancelled' : 'done',
    stopCode: stopped ? 'judge_undecided' : null,
    stopReason: stopped ? 'The judge could not choose a round.' : null,
    details, steps,
  }
}
