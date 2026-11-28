import { describe, expect, it } from 'vitest'
import { pageWindow, paginate } from './usePagination'

const list = Array.from({ length: 45 }, (_, i) => i + 1)

describe('paginate', () => {
  it('cuts 20 items per page with a 1-based range', () => {
    expect(paginate(list, 1)).toMatchObject({ page: 1, pageCount: 3, total: 45, from: 1, to: 20 })
    expect(paginate(list, 3)).toMatchObject({ page: 3, from: 41, to: 45, items: [41, 42, 43, 44, 45] })
  })

  it('clamps out-of-range and invalid pages', () => {
    expect(paginate(list, 99).page).toBe(3)
    expect(paginate(list, 0).page).toBe(1)
    expect(paginate(list, Number('abc')).page).toBe(1)
  })

  it('an empty list has one empty page', () => {
    expect(paginate([], 2)).toMatchObject({ page: 1, pageCount: 1, from: 0, to: 0, items: [] })
  })
})

describe('pageWindow', () => {
  it('shows all pages when there are few', () => {
    expect(pageWindow(2, 4)).toEqual([1, 2, 3, 4])
  })

  it('collapses distant pages into gaps', () => {
    expect(pageWindow(6, 12)).toEqual([1, null, 5, 6, 7, null, 12])
    expect(pageWindow(1, 12)).toEqual([1, 2, null, 12])
  })
})
