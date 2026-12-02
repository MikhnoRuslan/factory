import { useEffect } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useSearchParams } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { Task, WaitingKind } from '../api/types'
import { WaitingPanel } from '../components/HumanActions'
import { usePageTitle } from '../hooks/usePageTitle'
import { ErrorBox, Loading } from '../components/ui'
import { formatAgo } from '../domain/format'
import { stopLabel, stopText, waitingLabel, inboxItems, taskKey } from '../domain/task'
import { useNow } from '../hooks/useNow'
import { currentSearchParams, useUrlPagination } from '../hooks/usePagination'
import { Pagination } from '../components/Pagination'
import { MemoryReviewList } from '../components/MemoryReviewList'

type Filter = 'all' | WaitingKind

const FILTERS = [
  { id: 'all', label: 'inbox.tabAll' },
  { id: 'stop', label: 'inbox.tabStop' },
  { id: 'answers', label: 'inbox.tabQuestions' },
  { id: 'plan_approval', label: 'inbox.tabPlans' },
  { id: 'pr_review', label: 'inbox.tabPr' },
] as const satisfies readonly { id: Filter; label: string }[]

export function InboxPage() {
  const { t } = useTranslation()
  usePageTitle(t('inbox.title'))
  const tasksQ = useQuery((api) => api.listTasks())
  const projectsQ = useQuery((api) => api.listProjects())
  const [params, setParams] = useSearchParams()
  const rawFilter = params.get('filter')
  const filter: Filter = FILTERS.some((f) => f.id === rawFilter) ? (rawFilter as Filter) : 'all'
  const page = params.get('page')
  const select = (f: Filter, task?: string) =>
    setParams({ ...(f !== 'all' && { filter: f }), ...(f === filter && page && { page }), ...(task && { task }) })
  const now = useNow(30_000)

  // Not memoized: the PR-review summary is translated inside inboxItems and must follow a language switch.
  const items = inboxItems(tasksQ.data ?? [])
  const visible: Task[] = items.filter((x) => filter === 'all' || x.waiting?.kind === filter)
  // Turning the page drops the selection, so the detail pane follows the page being shown.
  const listPage = useUrlPagination(visible, 'page', { resets: ['task'] })
  // Pin the auto-selected item in the URL: with newest-first order a new arrival would otherwise take the top
  // spot, become the default selection and unmount a half-written answer.
  const autoSelected = params.get('task') ? undefined : listPage.items[0]?.id
  useEffect(() => {
    if (!autoSelected) return
    setParams(() => {
      const next = currentSearchParams()
      next.set('task', autoSelected)
      return next
    }, { replace: true })
  }, [autoSelected, setParams])

  if (tasksQ.error) return <main className="main"><ErrorBox error={tasksQ.error} /></main>
  if (!tasksQ.data || !projectsQ.data) return <main className="main"><Loading /></main>

  // The detail pane only shows an item of the current filter; otherwise it falls back to the first one.
  const selected = visible.find((x) => x.id === params.get('task')) ?? listPage.items[0]
  const count = (f: Filter) => items.filter((x) => f === 'all' || x.waiting?.kind === f).length
  const projectName = (id: string) => projectsQ.data?.find((p) => p.id === id)?.name ?? id

  return (
    <main className="main flush">
      <div className="split">
        <div className="split-list">
          <div className="tabs" role="tablist" style={{ padding: '0 8px', marginBottom: 0 }}>
            {FILTERS.map((f) => (
              <button key={f.id} role="tab" aria-selected={filter === f.id} className={`tab${filter === f.id ? ' active' : ''}`} onClick={() => select(f.id)}>
                {t(f.label)} <span className="count">{count(f.id)}</span>
              </button>
            ))}
          </div>
          <MemoryReviewList projects={projectsQ.data} />
          {visible.length === 0 && <div className="empty">{t('inbox.empty')}</div>}
          {listPage.items.map((item) => {
            const kind = item.waiting!.kind
            return (
              <div
                key={item.id}
                className={`inbox-item${item.id === selected?.id ? ' selected' : ''}`}
                role="button"
                tabIndex={0}
                onClick={() => select(filter, item.id)}
                onKeyDown={(e) => { if (e.key === 'Enter') select(filter, item.id) }}
              >
                <span className={`st ${kind === 'stop' ? 'failed' : kind === 'pr_review' ? 'done' : 'waiting'}`} aria-hidden style={{ marginTop: 2 }} />
                <div className="grow">
                  <div className="row">
                    <span className={`inbox-kind${kind === 'stop' ? ' stop' : ''}`}>{kind === 'stop' ? stopLabel(item) : waitingLabel(kind)}</span>
                    <span className="spacer faint" style={{ fontSize: 12 }}>{formatAgo(item.waiting!.since, now)}</span>
                  </div>
                  <div className="title"><span className="mono faint">{taskKey(item)}</span> {item.title}</div>
                  <div className="reason">{kind === 'stop' ? stopText(item).title : item.waiting!.summary}</div>
                  <div className="faint" style={{ fontSize: 12 }}>{projectName(item.projectId)}</div>
                </div>
              </div>
            )
          })}
          <Pagination page={listPage} label="Inbox" />
        </div>
        <div className="split-detail">
          {selected ? (
            <div className="stack" style={{ maxWidth: 820 }}>
              <div className="page-head" style={{ marginBottom: 0 }}>
                <h1><span className="mono faint">{taskKey(selected)}</span> {selected.title}</h1>
                <div className="actions"><Link className="btn" to={`/tasks/${selected.id}`}>{t('inbox.openTask')}</Link></div>
              </div>
              <div className="subtitle">{projectName(selected.projectId)} · {selected.source === 'manual' ? t('inbox.sourceManual') : selected.source === 'jira' ? t('inbox.sourceJira') : t('inbox.sourceGithub')}</div>
              <div className="card">
                <div className="card-head">{waitingLabel(selected.waiting!.kind)}</div>
                <div className="card-body">
                  {selected.waiting!.kind === 'pr_review'
                    ? <div className="stack"><div>{selected.waiting!.summary}</div><div><a className="btn primary" href={selected.prUrl ?? '#'}>{t('inbox.openPr')}</a></div></div>
                    : <WaitingPanel key={`${selected.id}-${selected.waiting!.since}`} task={selected} />}
                </div>
              </div>
              <div className="card">
                <div className="card-head">{t('inbox.task')}</div>
                <div className="card-body muted">{selected.description}</div>
              </div>
            </div>
          ) : (
            <div className="empty">{t('inbox.selectItem')}</div>
          )}
        </div>
      </div>
    </main>
  )
}
