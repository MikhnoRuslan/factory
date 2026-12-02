import { describe, expect, it } from 'vitest'
import type { EvalCaseResult, EvalCaseStory } from '../api/types'
import { caseFindings, passed } from './evals'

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
