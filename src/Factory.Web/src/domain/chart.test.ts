import { describe, expect, it } from 'vitest'
import { niceScale } from './chart'

describe('niceScale', () => {
  it('uses round steps for token amounts', () => {
    expect(niceScale(5_600_000)).toEqual({ max: 6_000_000, step: 2_000_000 })
  })

  it('keeps integer steps for small counts', () => {
    const { max, step } = niceScale(10)
    expect(Number.isInteger(step)).toBe(true)
    expect(max).toBeGreaterThanOrEqual(10)
  })

  it('handles an empty chart', () => {
    expect(niceScale(0)).toEqual({ max: 1, step: 1 })
  })
})
