// Client-side checks of the settings and memory forms. The mock and the real API client share them; the Factory API
// checks the same rules again on save (the profile loader), so the UI shows a field error before the round trip.
import type { CustomStep, MemoryFactInput, Profile, ProfileValidationError, StepKind } from '../api/types'
import { anchorsOf } from './profile'
import { branchTemplateError, DEFAULT_BRANCH_TEMPLATE } from './branch'

const STEP_KINDS: StepKind[] = ['refinement', 'planning', 'plan_approval', 'implement', 'write_tests', 'critic', 'judge', 'acceptance', 'security_review', 'release_notes', 'publish', 'custom']

/** Longest memory fact text, in characters (ADR-0018). */
export const FACT_MAX = 600

export function validateProfile(profile: Profile): ProfileValidationError[] {
  const errors: ProfileValidationError[] = []
  const range = (path: string, v: number, min: number, max: number) => {
    if (!Number.isFinite(v) || v < min || v > max) errors.push({ path, code: 'range', params: { min, max } })
  }
  // A threshold of a disabled gate is not used, so it must not block saving.
  const gateOn = (kind: string) => profile.gates.find((g) => g.kind === kind)?.enabled ?? true
  if (gateOn('mutation')) range('thresholds.mutation', profile.thresholds.mutation, 0, 100)
  if (gateOn('coverage')) range('thresholds.coverage', profile.thresholds.coverage, 0, 100)
  // As the factory's own rules: the round limit matters only while the critic is on.
  const criticOn = profile.steps.find((s) => s.kind === 'critic')?.enabled ?? true
  if (criticOn) range('thresholds.maxRounds', profile.thresholds.maxRounds, 1, 5)
  range('thresholds.maxFixes', profile.thresholds.maxFixes, 0, 5)
  range('maxParallel', profile.maxParallel, 1, 5)
  range('memory.budgetTokens', profile.memory.budgetTokens, 500, 16000)
  profile.gates.forEach((g, i) => {
    if ((g.mandatory || g.group === 'security') && !g.enabled) errors.push({ path: `gates[${i}].enabled`, code: 'gate_mandatory', params: { gate: g.kind } })
  })
  profile.steps.forEach((s, i) => {
    if (s.fundamental && !s.enabled) errors.push({ path: `steps[${i}].enabled`, code: 'fundamental_step', params: { step: s.name } })
  })
  // Reviewers only matter when the PR is published.
  const publishOn = profile.steps.find((s) => s.kind === 'publish')?.enabled ?? true
  if (publishOn) profile.release.reviewers.forEach((r, i) => {
    if (!/^[A-Za-z0-9][A-Za-z0-9_.-]*$/.test(r)) errors.push({ path: `release.reviewers[${i}]`, code: 'reviewer_login', params: { login: r } })
  })
  const branchError = branchTemplateError(profile.release.branch ?? DEFAULT_BRANCH_TEMPLATE)
  if (branchError) errors.push({ path: 'release.branch', code: branchError, params: { template: profile.release.branch ?? '' } })
  // As the gate reads them: trimmed; a blank line matches nothing and a repeated one is a slip. The API refuses only a
  // blank one (the schema), so a stored profile that has either still loads and can be fixed here.
  const forbidden = new Set<string>()
  for (const [i, raw] of (profile.forbiddenPaths ?? []).entries()) {
    const path = raw.trim()
    if (!path) errors.push({ path: `forbiddenPaths[${i}]`, code: 'forbidden_path_empty' })
    else if (forbidden.has(path)) errors.push({ path: `forbiddenPaths[${i}]`, code: 'forbidden_path_duplicate', params: { path } })
    forbidden.add(path)
  }
  const names = new Set<string>()
  profile.customSteps.forEach((c: CustomStep, i) => {
    const at = `customSteps[${i}]`
    if (!c.name.trim()) errors.push({ path: `${at}.name`, code: 'name_required' })
    else if (!/^[a-z0-9][a-z0-9-]*$/.test(c.name)) errors.push({ path: `${at}.name`, code: 'name_format' })
    else if (names.has(c.name)) errors.push({ path: `${at}.name`, code: 'name_unique' })
    names.add(c.name)
    if (!STEP_KINDS.includes(c.after) || c.after === 'custom') errors.push({ path: `${at}.after`, code: 'unknown_step' })
    else if (!anchorsOf(c.stage).includes(c.after)) errors.push({ path: `${at}.after`, code: 'after_outside_stage' })
    if (c.kind === 'agent' && !c.prompt?.trim()) errors.push({ path: `${at}.prompt`, code: 'prompt_required' })
    if (c.kind === 'command' && !c.run?.trim()) errors.push({ path: `${at}.run`, code: 'command_required' })
  })
  return errors
}

export function validateMemoryFact(input: MemoryFactInput): ProfileValidationError[] {
  const errors: ProfileValidationError[] = []
  const text = input.text.trim()
  if (!text) errors.push({ path: 'text', code: 'fact_text_required' })
  else if (text.length > FACT_MAX) errors.push({ path: 'text', code: 'fact_text_too_long', params: { max: FACT_MAX } })
  if (!input.area.trim()) errors.push({ path: 'area', code: 'fact_area_required' })
  return errors
}
