import type { CustomStep, Profile, Stage, StepKind, StepSetting } from '../api/types'

/** Pipeline stages in the order of the "How the factory works" diagram. */
export const STAGES: Stage[] = ['preparation', 'production', 'acceptance', 'release']

const STAGE_OF: Record<Exclude<StepKind, 'custom'>, Stage> = {
  refinement: 'preparation',
  planning: 'preparation',
  plan_approval: 'preparation',
  implement: 'production',
  write_tests: 'production',
  critic: 'production',
  judge: 'production',
  acceptance: 'acceptance',
  security_review: 'acceptance',
  release_notes: 'release',
  publish: 'release',
}

export function stageOf(kind: Exclude<StepKind, 'custom'>): Stage {
  return STAGE_OF[kind]
}

/** Built-in steps a custom step of this stage can follow. */
export function anchorsOf(stage: Stage): Exclude<StepKind, 'custom'>[] {
  return (Object.keys(STAGE_OF) as Exclude<StepKind, 'custom'>[]).filter((k) => STAGE_OF[k] === stage)
}

export type StageRow =
  | { type: 'builtin'; step: StepSetting; index: number }
  | { type: 'custom'; step: CustomStep; index: number }

/** Rows of a stage in run order: each built-in step followed by the custom steps placed after it. */
export function stageRows(profile: Profile, stage: Stage): StageRow[] {
  const rows: StageRow[] = []
  profile.steps.forEach((step, index) => {
    if (step.kind === 'custom' || stageOf(step.kind) !== stage) return
    rows.push({ type: 'builtin', step, index })
    profile.customSteps.forEach((c, i) => {
      if (c.stage === stage && c.after === step.kind) rows.push({ type: 'custom', step: c, index: i })
    })
  })
  // A custom step whose anchor is not in its stage still shows up (and carries a validation error).
  profile.customSteps.forEach((c, i) => {
    if (c.stage === stage && !rows.some((r) => r.type === 'custom' && r.index === i)) rows.push({ type: 'custom', step: c, index: i })
  })
  return rows
}
