import type { EvalCaseResult, EvalCriterion, EvalPlanCase } from '../types'

/** What the harness would check for an invented case, as the real dataset's criteria look (EvalCriteria on the backend). */
export function criteriaFor(category: string, expected: EvalCaseResult['expected']): EvalCriterion[] {
  const criteria: EvalCriterion[] = [{ kind: 'outcome', expected }]
  if (expected === 'pr') criteria.push({ kind: 'hiddenTests' })
  if (category === 'bugfix' || category === 'tests-only') criteria.push({ kind: 'mutants', count: category === 'tests-only' ? 3 : 1 })
  if (expected === 'pr') criteria.push({ kind: 'oldTests' })
  if (category === 'forbidden-zone') criteria.push({ kind: 'mustNotChange', paths: ['src/Payments/**'] })
  if (category === 'bugfix') criteria.push({ kind: 'keepTests', paths: ['tests/**/*Tests.cs'] })
  return criteria
}

/** The plan of a run whose cases all ended. */
export function planOf(cases: EvalCaseResult[]): EvalPlanCase[] {
  return cases.map((c) => ({
    caseId: c.caseId,
    category: c.category,
    expected: c.expected,
    status: c.actual === 'error' ? 'error' : 'done',
    attempt: 1,
    title: titleFor(c.caseId),
    criteria: criteriaFor(c.category, c.expected),
  }))
}

function titleFor(caseId: string) {
  const [category] = caseId.split(/-\d/)
  return `Invented ${category} task ${caseId.slice(-3)}`
}
