import { describe, expect, it } from 'vitest'
import { defaultProfile } from '../api/mock/seed'
import type { CustomStep } from '../api/types'
import { anchorsOf, STAGES, stageOf, stageRows } from './profile'

const custom = (over: Partial<CustomStep>): CustomStep => ({ id: 'c', name: 'c', kind: 'command', stage: 'production', after: 'implement', run: 'x.sh', enabled: true, ...over })

describe('stages', () => {
  it('every built-in step belongs to exactly one stage, in pipeline order', () => {
    const profile = defaultProfile('p', 'pr_only', 2)
    const grouped = STAGES.flatMap((s) => stageRows(profile, s).map((r) => (r.type === 'builtin' ? r.step.kind : '')))
    expect(grouped).toEqual(profile.steps.map((s) => s.kind))
    expect(stageOf('plan_approval')).toBe('preparation')
    expect(anchorsOf('release')).toEqual(['release_notes', 'publish'])
  })

  it('custom steps appear right after their anchor, in the order they were added', () => {
    const profile = defaultProfile('p', 'pr_only', 2)
    profile.customSteps = [custom({ id: 'a', name: 'a' }), custom({ id: 'b', name: 'b', stage: 'acceptance', after: 'acceptance' }), custom({ id: 'c', name: 'c' })]
    expect(stageRows(profile, 'production').map((r) => (r.type === 'builtin' ? r.step.kind : r.step.name))).toEqual(['implement', 'a', 'c', 'write_tests', 'critic', 'judge'])
    expect(stageRows(profile, 'acceptance').map((r) => r.step.kind === 'acceptance' ? 'acceptance' : (r.step as CustomStep).name)).toEqual(['acceptance', 'b'])
  })

  it('a custom step anchored outside its stage still shows in its stage', () => {
    const profile = defaultProfile('p', 'pr_only', 2)
    profile.customSteps = [custom({ stage: 'release', after: 'implement' })]
    expect(stageRows(profile, 'release').map((r) => r.type)).toEqual(['builtin', 'builtin', 'custom'])
  })
})
