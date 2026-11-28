import { useMemo } from 'react'
import { Link, useSearchParams } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { Task, WaitingKind } from '../api/types'
import { WaitingPanel } from '../components/HumanActions'
import { usePageTitle } from '../hooks/usePageTitle'
import { ErrorBox, Loading } from '../components/ui'
import { formatAgo } from '../domain/format'
import { WAITING_LABEL, inboxItems } from '../domain/task'
import { useNow } from '../hooks/useNow'

type Filter = 'all' | WaitingKind

const FILTERS: { id: Filter; label: string }[] = [
  { id: 'all', label: 'Все' },
  { id: 'stop', label: 'STOP' },
  { id: 'answers', label: 'Вопросы' },
  { id: 'plan_approval', label: 'Планы' },
  { id: 'pr_review', label: 'PR' },
]

export function InboxPage() {
  usePageTitle('Inbox')
  const tasksQ = useQuery((api) => api.listTasks())
  const projectsQ = useQuery((api) => api.listProjects())
  const [params, setParams] = useSearchParams()
  const rawFilter = params.get('filter')
  const filter: Filter = FILTERS.some((f) => f.id === rawFilter) ? (rawFilter as Filter) : 'all'
  const select = (f: Filter, task?: string) => setParams({ ...(f !== 'all' && { filter: f }), ...(task && { task }) })
  const now = useNow(30_000)

  const items = useMemo(() => inboxItems(tasksQ.data ?? []), [tasksQ.data])

  if (tasksQ.error) return <main className="main"><ErrorBox error={tasksQ.error} /></main>
  if (!tasksQ.data || !projectsQ.data) return <main className="main"><Loading /></main>

  const visible: Task[] = items.filter((t) => filter === 'all' || t.waiting?.kind === filter)
  // The detail pane only shows an item of the current filter; otherwise it falls back to the first one.
  const selected = visible.find((t) => t.id === params.get('task')) ?? visible[0]
  const count = (f: Filter) => items.filter((t) => f === 'all' || t.waiting?.kind === f).length
  const projectName = (id: string) => projectsQ.data?.find((p) => p.id === id)?.name ?? id

  return (
    <main className="main flush">
      <div className="split">
        <div className="split-list">
          <div className="tabs" role="tablist" style={{ padding: '0 8px', marginBottom: 0 }}>
            {FILTERS.map((f) => (
              <button key={f.id} role="tab" aria-selected={filter === f.id} className={`tab${filter === f.id ? ' active' : ''}`} onClick={() => select(f.id)}>
                {f.label} <span className="count">{count(f.id)}</span>
              </button>
            ))}
          </div>
          {visible.length === 0 && <div className="empty">Здесь ничего не ждёт вас</div>}
          {visible.map((t) => {
            const kind = t.waiting!.kind
            return (
              <div
                key={t.id}
                className={`inbox-item${t.id === selected?.id ? ' selected' : ''}`}
                role="button"
                tabIndex={0}
                onClick={() => select(filter, t.id)}
                onKeyDown={(e) => { if (e.key === 'Enter') select(filter, t.id) }}
              >
                <span className={`st ${kind === 'stop' ? 'failed' : kind === 'pr_review' ? 'done' : 'waiting'}`} aria-hidden style={{ marginTop: 2 }} />
                <div className="grow">
                  <div className="row">
                    <span className={`inbox-kind${kind === 'stop' ? ' stop' : ''}`}>{WAITING_LABEL[kind]}</span>
                    <span className="spacer faint" style={{ fontSize: 12 }}>{formatAgo(t.waiting!.since, now)}</span>
                  </div>
                  <div className="title"><span className="mono faint">{t.id}</span> {t.title}</div>
                  <div className="reason">{t.waiting!.summary}</div>
                  <div className="faint" style={{ fontSize: 12 }}>{projectName(t.projectId)}</div>
                </div>
              </div>
            )
          })}
        </div>
        <div className="split-detail">
          {selected ? (
            <div className="stack" style={{ maxWidth: 820 }}>
              <div className="page-head" style={{ marginBottom: 0 }}>
                <h1><span className="mono faint">{selected.id}</span> {selected.title}</h1>
                <div className="actions"><Link className="btn" to={`/tasks/${selected.id}`}>Открыть задачу</Link></div>
              </div>
              <div className="subtitle">{projectName(selected.projectId)} · {selected.source === 'manual' ? 'ручная задача' : selected.source === 'jira' ? 'из Jira' : 'из GitHub'}</div>
              <div className="card">
                <div className="card-head">{WAITING_LABEL[selected.waiting!.kind]}</div>
                <div className="card-body">
                  {selected.waiting!.kind === 'pr_review'
                    ? <div className="stack"><div>{selected.waiting!.summary}</div><div><a className="btn primary" href={selected.prUrl ?? '#'}>Открыть PR</a></div></div>
                    : <WaitingPanel key={`${selected.id}-${selected.waiting!.since}`} task={selected} />}
                </div>
              </div>
              <div className="card">
                <div className="card-head">Задача</div>
                <div className="card-body muted">{selected.description}</div>
              </div>
            </div>
          ) : (
            <div className="empty">Выберите элемент слева</div>
          )}
        </div>
      </div>
    </main>
  )
}
