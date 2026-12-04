import { describe, expect, it } from 'vitest'
import type { TaskRisk } from '../api/types'
import { combineRisk, maxRisk, mergesItself } from './risk'

const low: TaskRisk = { level: 'low', size: 'lite', lines: 40, files: 3, reasons: [] }
const high: TaskRisk = {
  level: 'high', size: 'full', lines: 12, files: 1,
  reasons: [{ code: 'migration', level: 'high', path: 'db/migrations/V3.sql' }],
}

describe('risk of a change (T-041)', () => {
  it('keeps the highest level and size and the latest counts', () => {
    const combined = combineRisk(high, low)
    expect(combined).toMatchObject({ level: 'high', size: 'full', lines: 40, files: 3 })
    expect(combined.reasons).toEqual(high.reasons)
  })

  it('takes the first assessment as it is', () => {
    expect(combineRisk(undefined, low)).toBe(low)
  })

  it('lists a reason seen twice once, at its higher level', () => {
    const medium: TaskRisk = { ...low, level: 'medium', reasons: [{ code: 'project_rule', level: 'medium', path: 'a.cs', rule: 'src/**' }] }
    const raised: TaskRisk = { ...low, level: 'high', reasons: [{ code: 'project_rule', level: 'high', path: 'a.cs', rule: 'src/**' }] }
    expect(combineRisk(medium, raised).reasons).toEqual([{ code: 'project_rule', level: 'high', path: 'a.cs', rule: 'src/**' }])
  })

  it('orders levels', () => {
    expect(maxRisk('low', 'medium')).toBe('medium')
    expect(maxRisk('high', 'medium')).toBe('high')
  })

  it('never merges a high-risk change on its own', () => {
    expect(mergesItself('auto_merge', low)).toBe(true)
    expect(mergesItself('auto_merge', undefined)).toBe(true)
    expect(mergesItself('auto_merge', high)).toBe(false)
    expect(mergesItself('pr_only', low)).toBe(false)
  })
})
