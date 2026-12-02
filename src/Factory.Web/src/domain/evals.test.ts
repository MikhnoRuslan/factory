import { describe, expect, it } from 'vitest'
import type { EvalCaseResult } from '../api/types'
import { passed } from './evals'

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
