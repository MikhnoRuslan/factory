import { useRef } from 'react'
import { pageWindow, type Page } from '../hooks/usePagination'

/** Pager under a list. Hidden when everything fits on one page; `compact` is for narrow kanban columns. */
export function Pagination({ page, label, compact }: { page: Page<unknown>; label: string; compact?: boolean }) {
  const ref = useRef<HTMLElement>(null)
  if (page.pageCount <= 1) return null
  const go = (p: number) => {
    page.setPage(Math.min(Math.max(1, p), page.pageCount))
    // The pager sits under the list: bring the list's top back into view so the new page is read from its start.
    const list = ref.current?.parentElement
    if (!list) return
    if (list.scrollHeight > list.clientHeight) { list.scrollTo({ top: 0 }); return } // the list scrolls itself
    const viewportTop = list.parentElement?.closest('main')?.getBoundingClientRect().top ?? 0
    if (list.getBoundingClientRect().top < viewportTop) list.scrollIntoView({ block: 'start' })
  }
  return (
    <nav ref={ref} className={`pager${compact ? ' compact' : ''}`} aria-label={`Страницы: ${label}`}>
      {!compact && <span className="pager-range">{page.from}–{page.to} из {page.total}</span>}
      <button className="pager-btn" onClick={() => go(page.page - 1)} disabled={page.page === 1} aria-label="Предыдущая страница">‹</button>
      {compact
        ? <span className="pager-range">{page.page} / {page.pageCount}</span>
        : pageWindow(page.page, page.pageCount).map((p, i) =>
          p === null
            ? <span key={`gap-${i}`} className="pager-gap" aria-hidden>…</span>
            : <button key={p} className={`pager-btn${p === page.page ? ' active' : ''}`} aria-current={p === page.page ? 'page' : undefined}
              aria-label={`Страница ${p}`} onClick={() => go(p)}>{p}</button>)}
      <button className="pager-btn" onClick={() => go(page.page + 1)} disabled={page.page === page.pageCount} aria-label="Следующая страница">›</button>
    </nav>
  )
}
