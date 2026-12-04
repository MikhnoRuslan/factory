import { describe, expect, it } from 'vitest'
import type { EvalCaseResult, EvalCaseStory, EvalPlanCase, EvalRun, EvalTrajectory } from '../api/types'
import { caseFindings, costlier, metricOf, passed, passK, sharedSummaries, stepCosts, suiteMove, summarize, worseTrajectory } from './evals'

const pr: EvalCaseResult = { caseId: 'bugfix-001', category: 'bugfix', expected: 'pr', actual: 'pr', hiddenTestsPassed: true, tokens: 1000, minutes: 12 }

describe('passed', () => {
  it('takes the outcome and the hidden tests', () => {
    expect(passed(pr)).toBe(true)
    expect(passed({ ...pr, hiddenTestsPassed: false })).toBe(false)
    expect(passed({ ...pr, actual: 'question' })).toBe(false)
  })

  it('fails a case that broke the project’s own tests or touched what it had to leave alone', () => {
    expect(passed({ ...pr, oldTestsPassed: false })).toBe(false)
    expect(passed({ ...pr, mustNotChangeKept: false })).toBe(false)
    expect(passed({ ...pr, oldTestsPassed: null, mustNotChangeKept: null, gatesPassed: false })).toBe(true)
  })
})

describe('caseFindings', () => {
  const story = (details: NonNullable<EvalCaseStory['details']>): EvalCaseStory =>
    ({ runId: '3', caseId: 'bugfix-001', status: 'done', expected: 'pr', actual: 'pr', details, steps: [] })

  it('says nothing about a case that passed', () => {
    expect(caseFindings(pr)).toEqual([])
  })

  it('tells a harness error alone', () => {
    expect(caseFindings({ ...pr, actual: 'error', error: 'clone failed', hiddenTestsPassed: false })).toEqual([{ kind: 'error', text: 'clone failed' }])
  })

  it('tells a STOP instead of a PR with its reason and no hidden tests, which never ran', () => {
    const stopped = { ...story({ scopeViolations: [], mutantsMissed: [] }), actual: 'stop' as const, stopReason: 'judge could not decide' }
    expect(caseFindings({ ...pr, actual: 'stop', hiddenTestsPassed: false }, stopped))
      .toEqual([{ kind: 'outcome', expected: 'pr', actual: 'stop', stopReason: 'judge could not decide' }])
  })

  it('carries the test output, the missed mutants and the files out of scope', () => {
    const s = story({ scopeViolations: ['tests/A.cs'], oldTestsOutput: 'old', hiddenTestsOutput: null, mutantsMissed: [{ name: 'off-by-one', exitCode: 0 }] })
    expect(caseFindings({ ...pr, hiddenTestsPassed: false, oldTestsPassed: false, mustNotChangeKept: false, gatesPassed: false }, s)).toEqual([
      { kind: 'mutants', mutants: [{ name: 'off-by-one', exitCode: 0 }] },
      { kind: 'oldTests', output: 'old' },
      { kind: 'scope', files: ['tests/A.cs'] },
      { kind: 'gates' },
    ])
    expect(caseFindings({ ...pr, hiddenTestsPassed: false })).toEqual([{ kind: 'hidden', output: undefined }])
    // A question the simulator could not answer released nothing: no hidden tests ran.
    expect(caseFindings({ ...pr, actual: 'question', hiddenTestsPassed: false })).toEqual([{ kind: 'outcome', expected: 'pr', actual: 'question', stopReason: undefined }])
  })
})

describe('trajectories', () => {
  const traced = (t: Partial<EvalTrajectory>, more: Partial<EvalCaseResult> = {}): EvalCaseResult =>
    ({ ...pr, ...more, trajectory: { steps: 8, criticRounds: 1, fixes: 0, questions: 0, toolCalls: 100, perStep: [], ...t } })

  it('calls a pass at more rounds or fixes a costlier pass', () => {
    expect(costlier(traced({ criticRounds: 2 }), traced({}))).toEqual([{ metric: 'criticRounds', now: 2, was: 1 }])
    expect(costlier(traced({ fixes: 1, questions: 1 }), traced({}))).toEqual([{ metric: 'fixes', now: 1, was: 0 }, { metric: 'questions', now: 1, was: 0 }])
  })

  it('takes volume as worse only when it grew by half and by more than noise', () => {
    expect(costlier(traced({ steps: 10 }), traced({}))).toEqual([])
    expect(costlier(traced({ steps: 12, toolCalls: 160 }), traced({}))).toEqual([{ metric: 'steps', now: 12, was: 8 }, { metric: 'toolCalls', now: 160, was: 100 }])
    expect(costlier(traced({}, { tokens: 2000 }), traced({}))).toEqual([])
    expect(costlier(traced({}, { tokens: 400_000 }), traced({}, { tokens: 200_000 }))).toEqual([{ metric: 'tokens', now: 400_000, was: 200_000 }])
  })

  it('says nothing when a side failed, nothing compares or nothing was traced', () => {
    expect(costlier(traced({ criticRounds: 3 }, { hiddenTestsPassed: false }), traced({}))).toEqual([])
    expect(costlier(traced({ criticRounds: 3 }))).toEqual([])
    expect(worseTrajectory({ ...pr, minutes: 60 }, { ...pr, minutes: 12 })).toEqual([{ metric: 'minutes', now: 60, was: 12 }])
    expect(metricOf(pr, 'criticRounds')).toBeUndefined()
    expect(metricOf(traced({ toolCalls: null }), 'toolCalls')).toBeUndefined()
  })

  it('averages rounds and fixes over the cases that have a trajectory', () => {
    const run: EvalRun = { id: '1', datasetVersion: 'v1', startedAt: 0, status: 'done', config: '', cases: [traced({ criticRounds: 3, fixes: 1 }), traced({ criticRounds: 1 }), pr] }
    expect(summarize(run)).toMatchObject({ total: 3, traced: 2, avgRounds: 2, avgFixes: 0.5 })
  })

  it('compares two runs over the cases both measured', () => {
    const run = (...cases: EvalCaseResult[]): EvalRun => ({ id: '1', datasetVersion: 'v1', startedAt: 0, status: 'done', config: '', cases })
    const other = { ...pr, caseId: 'feature-001', hiddenTestsPassed: false }
    const shared = sharedSummaries(run(pr), run(pr, other))!
    expect([shared.now.passRate, shared.was.passRate, shared.was.total]).toEqual([1, 1, 1])
    expect(sharedSummaries(run(pr), run(other))).toBeUndefined()
  })

  it('orders the cost by step heaviest first', () => {
    const t = traced({ perStep: [{ kind: 'critic', runs: 2, tokens: 10, seconds: 5 }, { kind: 'implement', runs: 1, tokens: 90, seconds: 50 }] }).trajectory!
    expect(stepCosts(t).map((s) => s.kind)).toEqual(['implement', 'critic'])
  })
})

describe('suites and pass^k', () => {
  const plan: EvalPlanCase = { caseId: 'bugfix-001', category: 'bugfix', expected: 'pr', status: 'done', attempt: 1, criteria: [] }
  const tried = (...passes: boolean[]) => passes.map((p, i) => ({ attempt: i + 1, actual: 'pr' as const, passed: p, tokens: 1, minutes: 1 }))

  it('tells a promotion and a drop', () => {
    expect(suiteMove({ ...plan, suite: 'capability', suiteAfter: 'regression' })).toBe('promoted')
    expect(suiteMove({ ...plan, suite: 'regression', suiteAfter: 'capability' })).toBe('dropped')
    expect(suiteMove({ ...plan, suite: 'regression', suiteAfter: 'regression' })).toBeUndefined()
    expect(suiteMove({ ...plan, suite: 'capability' })).toBeUndefined()
  })

  it('counts the passes of a pass^k series and holds it only at k of k', () => {
    expect(passK(plan)).toBeUndefined()
    expect(passK({ ...plan, trials: 3, tries: tried(true, true, true) })).toEqual({ passed: 3, tried: 3, k: 3, held: true })
    expect(passK({ ...plan, trials: 3, tries: tried(true, false) })).toEqual({ passed: 1, tried: 2, k: 3, held: false })
    expect(passK({ ...plan, trials: 3, tries: tried(true) })).toEqual({ passed: 1, tried: 1, k: 3, held: undefined })
  })
})
