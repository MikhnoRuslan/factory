import { useState } from 'react'
import { useSearchParams } from 'react-router-dom'

export const PAGE_SIZE = 20

export interface Page<T> {
  items: T[]
  page: number
  pageCount: number
  total: number
  /** 1-based index of the first and last item on the page; 0 when the list is empty. */
  from: number
  to: number
  setPage: (page: number) => void
}

/** Slices a list into pages; the page number is clamped, so a shrinking list never shows an empty page. */
export function paginate<T>(all: T[], page: number, pageSize = PAGE_SIZE): Omit<Page<T>, 'setPage'> {
  const pageCount = Math.max(1, Math.ceil(all.length / pageSize))
  const current = Math.min(Math.max(1, Math.trunc(page) || 1), pageCount)
  const start = (current - 1) * pageSize
  const items = all.slice(start, start + pageSize)
  return { items, page: current, pageCount, total: all.length, from: items.length ? start + 1 : 0, to: start + items.length }
}

/**
 * Pagination with the page number in the URL (`?page=2`), so Back/Forward and shared links keep the page.
 * Several lists on one screen use different `param` names.
 */
export function useUrlPagination<T>(all: T[], param = 'page', { pageSize = PAGE_SIZE, resets = [] as string[] } = {}): Page<T> {
  const [params, setParams] = useSearchParams()
  const result = paginate(all, Number(params.get(param) ?? 1), pageSize)
  const setPage = (page: number) =>
    setParams((prev) => {
      const next = new URLSearchParams(prev)
      for (const r of resets) next.delete(r)
      if (page <= 1) next.delete(param)
      else next.set(param, String(page))
      return next
    })
  return { ...result, setPage }
}

/** Pagination kept in component state, for secondary lists such as a chart's table view. */
export function useLocalPagination<T>(all: T[], pageSize = PAGE_SIZE): Page<T> {
  const [page, setPage] = useState(1)
  return { ...paginate(all, page, pageSize), setPage }
}

/**
 * The URL's current query. react-router hands a functional `setSearchParams` the params of the last render,
 * so a tab click followed at once by typing would rebuild the URL from a stale copy; history is already updated.
 */
export function currentSearchParams(): URLSearchParams {
  return new URLSearchParams(window.location.search)
}

/** Removes page parameters when a filter changes, so the user starts from the first page. */
export function withoutPages(params: URLSearchParams, ...names: string[]) {
  const next = new URLSearchParams(params)
  for (const n of names.length ? names : ['page']) next.delete(n)
  return next
}

/** Page numbers to show: always the first and last, the current one with neighbours, gaps as null. */
export function pageWindow(page: number, pageCount: number): (number | null)[] {
  const pages = new Set([1, pageCount, page - 1, page, page + 1].filter((p) => p >= 1 && p <= pageCount))
  const sorted = [...pages].sort((a, b) => a - b)
  const out: (number | null)[] = []
  sorted.forEach((p, i) => {
    const prev = sorted[i - 1]
    if (prev !== undefined && p - prev === 2) out.push(prev + 1)
    else if (prev !== undefined && p - prev > 2) out.push(null)
    out.push(p)
  })
  return out
}
