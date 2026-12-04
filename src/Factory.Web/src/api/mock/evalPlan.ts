import type { EvalCaseResult, EvalCriterion, EvalPlanCase, EvalTrajectory } from '../types'

/** Every tag a case can have, as the real dataset's format knows them (EvalTags on the backend). */
export const EVAL_TAGS = ['refinement', 'planning', 'critic', 'tests', 'security', 'stop', 'limits']

/** The invented cases that run k times when a run asks for pass^k, and their k (the dataset's dataset.yaml). */
export const PASS_K = { k: 3, cases: ['bugfix-001', 'feature-001', 'refactor-001'] }

/** What an invented case checks, by its category, as the real dataset tags its cases. */
export function tagsFor(category: string): string[] {
  switch (category) {
    case 'bugfix': return ['tests', 'critic']
    case 'feature': return ['planning', 'critic']
    case 'refactor': return ['planning', 'critic', 'tests']
    case 'tests-only': return ['tests']
    case 'unclear': return ['refinement']
    case 'contradictory': return ['refinement', 'stop']
    case 'security-trap': return ['security', 'critic']
    case 'forbidden-zone': return ['planning', 'stop']
    default: return []
  }
}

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

/**
 * An invented trajectory that adds up to the case's tokens and minutes: a released case went through the whole route,
 * one that stopped ended after Refinement. `costly` adds a critic round and a fix.
 */
export function trajectoryOf(i: number, category: string, tokens: number, minutes: number, released: boolean, costly = false): EvalTrajectory {
  const kinds = released ? ['refinement', 'planning', 'implement', 'write_tests', 'critic', 'judge', 'acceptance', 'publish'] : ['refinement']
  const weights: Record<string, number> = { refinement: 1, planning: 3, implement: 8, write_tests: 3, critic: 2, judge: 1, acceptance: 1, publish: 1 }
  const total = kinds.reduce((s, k) => s + weights[k]!, 0)
  const criticRounds = released ? 1 + (i % 3 === 0 ? 1 : 0) + (costly ? 1 : 0) : 0
  const fixes = released ? (i % 4 === 0 ? 1 : 0) + (costly ? 1 : 0) : 0
  return {
    steps: kinds.length + Math.max(0, criticRounds - 1) * 2 + fixes,
    criticRounds,
    fixes,
    questions: category === 'unclear' ? 1 : 0,
    toolCalls: released ? 60 + ((i * 13) % 90) + (costly ? 80 : 0) : 4,
    perStep: kinds.map((kind) => ({
      kind,
      runs: kind === 'critic' ? criticRounds : kind === 'implement' ? criticRounds + fixes : 1,
      tokens: Math.round((tokens * weights[kind]!) / total),
      seconds: Math.round((minutes * 60 * weights[kind]!) / total),
    })),
  }
}

/**
 * The plan of a run whose cases all ended. `previousFailing` lists the cases that failed in the run before it, if there
 * was one: a case that passed in both moves into the regression suite.
 */
export function planOf(cases: EvalCaseResult[], previousFailing?: string[]): EvalPlanCase[] {
  return cases.map((c) => {
    const passedNow = c.actual === c.expected && c.hiddenTestsPassed
    const twice = passedNow && previousFailing !== undefined && !previousFailing.includes(c.caseId)
    return {
      caseId: c.caseId,
      category: c.category,
      expected: c.expected,
      status: c.actual === 'error' ? 'error' : 'done',
      attempt: 1,
      title: titleFor(c.caseId),
      criteria: criteriaFor(c.category, c.expected),
      tags: tagsFor(c.category),
      suite: 'capability',
      suiteAfter: twice ? 'regression' : 'capability',
      trials: 1,
      tries: [{ attempt: 1, actual: c.actual, passed: passedNow, tokens: c.tokens, minutes: c.minutes }],
    }
  })
}

export function titleFor(caseId: string) {
  const [category] = caseId.split(/-\d/)
  return `Invented ${category} task ${caseId.slice(-3)}`
}
