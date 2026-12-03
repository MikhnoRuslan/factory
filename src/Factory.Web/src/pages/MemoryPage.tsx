import { useEffect, useId, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useParams, useSearchParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import type { Evidence, MemoryEvent, MemoryFact, MemoryFactInput, MemoryFactStatus, MemoryReviewAction, ProfileValidationError } from '../api/types'
import { Pagination } from '../components/Pagination'
import { useToast } from '../components/toast-context'
import { Hint } from '../components/Tooltip'
import { ErrorBox, Loading } from '../components/ui'
import { formatAgo, formatAgoPhrase } from '../domain/format'
import { eventText, evidenceText, FACT_MAX, factLink, parseEvidence, FACT_STATUSES, FACT_TYPES, factMatches, factText, factTypeLabel, parseScope, sourceTask, sourceText, staleText } from '../domain/memory'
import { useNow } from '../hooks/useNow'
import { useProjectName } from '../hooks/useProjectName'
import { usePageTitle } from '../hooks/usePageTitle'
import { currentSearchParams, type Page, useUrlPagination, withoutPages } from '../hooks/usePagination'
import { errorText, validationText } from '../i18n'

type View = MemoryFactStatus | 'log'
const VIEWS: View[] = [...FACT_STATUSES, 'log']

/** Actions for a fact in each status (ADR-0018); a conflict is resolved in its own block. */
const ACTIONS: Record<MemoryFactStatus, MemoryReviewAction[]> = {
  conflict: [],
  active: ['retire'],
  stale: ['confirm', 'retire'],
  retired: ['restore'],
}
const PRIMARY: MemoryReviewAction[] = ['accept', 'confirm', 'restore']

export function MemoryPage() {
  const { t } = useTranslation()
  const { id = '' } = useParams()
  const api = useApi()
  const toast = useToast()
  const now = useNow(30_000)
  const factsQ = useQuery((a) => a.listMemory(id), [id])
  const eventsQ = useQuery((a) => a.listMemoryEvents(id), [id])
  const projectName = useProjectName(id)
  const profileQ = useQuery((a) => a.getProfile(id), [id])
  const [params, setParams] = useSearchParams()
  const [adding, setAdding] = useState(false)
  usePageTitle(t('memory.pageTitle'), { label: projectName, to: `/projects/${id}` })

  const rawView = params.get('view')
  const facts = factsQ.data ?? []
  const count = (s: MemoryFactStatus) => facts.filter((f) => f.status === s).length
  // Default to what waits for a human (conflicts, then lint flags), otherwise to the active facts.
  const view: View = VIEWS.includes(rawView as View) ? (rawView as View) : count('conflict') > 0 ? 'conflict' : count('stale') > 0 ? 'stale' : 'active'
  // Pin the default tab once the data is in, so resolving the last conflict does not switch tabs under the user.
  const loaded = factsQ.data !== undefined
  useEffect(() => {
    if (!loaded || VIEWS.includes(rawView as View)) return
    setParams(() => {
      const next = currentSearchParams()
      next.set('view', view)
      return next
    }, { replace: true })
  }, [loaded, rawView, view, setParams])
  const type = params.get('type') ?? ''
  const area = params.get('area') ?? ''
  const q = params.get('q') ?? ''
  const inView = facts.filter((f) => f.status === view)
  const visible = inView.filter((f) => (!type || f.type === type) && (!area || f.area === area) && factMatches(f, q))
  const page = useUrlPagination(visible)
  const eventsPage = useUrlPagination(eventsQ.data ?? [])

  // Built from the live URL: a tab click followed by typing must not restore the URL of an earlier render.
  const setParam = (key: string, value: string) => setParams(() => {
    const next = withoutPages(currentSearchParams())
    if (value) next.set(key, value)
    else next.delete(key)
    return next
  }, { replace: true })
  // A new tab starts without the search: a deep-linked id would otherwise hide that tab's facts.
  const setView = (v: View) => setParams(() => {
    const next = withoutPages(currentSearchParams(), 'page', 'q')
    next.set('view', v)
    return next
  })

  if (factsQ.error) return <main className="main"><ErrorBox error={factsQ.error} /></main>
  if (!factsQ.data || !profileQ.data) return <main className="main"><Loading /></main>
  const settings = profileQ.data.memory
  const lastLint = eventsQ.data?.find((e) => e.kind === 'lint')
  const areas = [...new Set(facts.map((f) => f.area))].sort()

  const exportMd = async () => {
    try {
      const md = await api.exportMemoryMarkdown(id)
      const url = URL.createObjectURL(new Blob([md], { type: 'text/markdown' }))
      const a = document.createElement('a')
      a.href = url
      a.download = 'memory.md'
      a.click()
      URL.revokeObjectURL(url)
    } catch (e) { toast.error(errorText(e)) }
  }
  const lint = async () => {
    try {
      const r = await api.lintMemory(id)
      toast.success(() => t('memory.lintDone', { checked: r.checked, count: r.flagged }))
    } catch (e) { toast.error(errorText(e)) }
  }

  return (
    <main className="main">
      <div className="page-head">
        <h1>{t('memory.heading')}</h1>
        <span className="subtitle">
          {t('memory.summary', { active: count('active'), budget: settings.budgetTokens, lint: t(`memory.settings.lintOptions.${settings.lint}`).toLocaleLowerCase() })}
          {lastLint && <> · {t('memory.lastLint', { ago: formatAgoPhrase(lastLint.at, now) })}</>}
        </span>
        <div className="actions">
          <button className="btn" onClick={exportMd}>{t('memory.export')}</button>
          <button className="btn" onClick={lint}>{t('memory.runLint')}</button>
          <button className="btn primary" onClick={() => setAdding(true)} disabled={adding}>{t('memory.add')}</button>
        </div>
      </div>
      <p className="muted memory-intro">{t('memory.intro')}</p>

      {adding && (
        <FactForm
          title={t('memory.form.title')}
          initial={{ type: 'convention', area: area || '', text: '', scope: [] }}
          areas={areas}
          onCancel={() => setAdding(false)}
          onSave={async (input) => {
            const fact = await api.addMemoryFact(id, input)
            setAdding(false)
            toast.success(() => t('memory.done.added', { id: fact.id }))
            // Show the new fact where it landed.
            // Open exactly the new fact, wherever pagination would have put it.
            setParams(() => {
              const next = withoutPages(currentSearchParams(), 'page', 'type', 'area', 'q')
              next.set('view', 'active')
              next.set('q', fact.id)
              return next
            })
          }}
        />
      )}

      <div className="tabs" role="tablist" aria-label={t('memory.tabsLabel')}>
        {VIEWS.map((v) => (
          <button key={v} role="tab" aria-selected={view === v} className={`tab${view === v ? ' active' : ''}`} onClick={() => setView(v)}>
            {t(`memory.tabs.${v}`)} {v !== 'log' && <span className="count">{count(v)}</span>}
          </button>
        ))}
      </div>

      {view === 'log' ? (
        <LogTable page={eventsPage} facts={facts} now={now} projectId={id} />
      ) : (
        <>
          <div className="row wrap" style={{ marginBottom: 12 }}>
            <select className="select sm" aria-label={t('memory.type')} value={type} onChange={(e) => setParam('type', e.target.value)}>
              <option value="">{t('memory.allTypes')}</option>
              {FACT_TYPES.map((ft) => <option key={ft} value={ft}>{factTypeLabel(ft)}</option>)}
            </select>
            <select className="select sm" aria-label={t('memory.area')} value={area} onChange={(e) => setParam('area', e.target.value)}>
              <option value="">{t('memory.allAreas')}</option>
              {areas.map((a) => <option key={a} value={a}>{a}</option>)}
            </select>
            <input className="input sm" style={{ width: 240 }} placeholder={t('memory.filter')} aria-label={t('memory.filter')} value={q} onChange={(e) => setParam('q', e.target.value)} />
            <span className="spacer faint">{t('memory.counter', { shown: visible.length, total: inView.length })}</span>
          </div>
          {inView.length === 0
            ? <div className="empty">{t(`memory.emptyTab.${view}`)}</div>
            : visible.length === 0 && <div className="empty">{t('memory.nothingMatches')}</div>}
          <div className="stack" style={{ gap: 8 }}>
            {page.items.map((f) => <FactCard key={f.id} fact={f} facts={facts} areas={areas} now={now} projectId={id} />)}
          </div>
          <Pagination page={page} label={t('memory.heading')} />
        </>
      )}
    </main>
  )
}

function FactCard({ fact, facts, areas, now, projectId }: { fact: MemoryFact; facts: MemoryFact[]; areas: string[]; now: number; projectId: string }) {
  const { t } = useTranslation()
  const api = useApi()
  const toast = useToast()
  const [editing, setEditing] = useState(false)
  const task = sourceTask(fact.source)

  const other = fact.conflict?.factId ?? ''
  const review = async (action: MemoryReviewAction) => {
    try {
      await api.reviewMemoryFact(fact.id, action)
      toast.success(() => t(`memory.done.${action}`, { id: fact.id, fact: other }))
    } catch (e) { toast.error(errorText(e)) }
  }

  if (editing) {
    return (
      <FactForm
        title={t('memory.form.editTitle', { id: fact.id })}
        initial={{ type: fact.type, area: fact.area, text: fact.text, scope: fact.scope, evidence: fact.evidence }}
        areas={areas}
        onCancel={() => setEditing(false)}
        onSave={async (input) => {
          await api.updateMemoryFact(fact.id, input)
          setEditing(false)
          toast.success(() => t('memory.done.saved', { id: fact.id }))
        }}
      />
    )
  }

  return (
    <article className={`fact ${fact.status}`} aria-label={fact.id}>
      <div className="fact-head">
        <Hint text={t(`memory.typeInfo.${fact.type}`)}><span className={`chip fact-type ${fact.type}`}>{factTypeLabel(fact.type)}</span></Hint>
        <span className="fact-area">{fact.area}</span>
        <span className="mono faint">{fact.id}</span>
        {fact.supersedes && <span className="faint">· <FactRef id={fact.supersedes} facts={facts} projectId={projectId} label={t('memory.supersedes', { fact: fact.supersedes })} /></span>}
        <span className="spacer faint fact-source">
          {task ? <Link to={`/tasks/${task}`}>{sourceText(fact.source)}</Link> : sourceText(fact.source)}
          {' · '}{formatAgo(fact.createdAt, now)}
        </span>
      </div>
      {fact.conflict
        ? <ConflictBlock fact={fact} facts={facts} projectId={projectId} onResolve={review} />
        : <div className="fact-text">{factText(fact.text)}</div>}
      {fact.staleReason && <StaleBanner reason={fact.staleReason} facts={facts} projectId={projectId} />}
      {!fact.conflict && <EvidenceList evidence={fact.evidence} />}
      <div className="fact-foot">
        <span className="fact-scope">
          {fact.scope.length === 0
            ? <span className="faint">{t('memory.scopeAll')}</span>
            : fact.scope.map((s) => <span key={s} className="mono scope-path">{s}</span>)}
        </span>
        <span className="faint">{fact.given > 0 ? t('memory.usage', { given: fact.given, cited: fact.cited }) : t('memory.neverGiven')}</span>
        <span className="actions spacer">
          {fact.status !== 'retired' && <button className="btn sm" onClick={() => setEditing(true)}>{t('memory.actions.edit')}</button>}
          {ACTIONS[fact.status].map((action) => (
            <button key={action} className={`btn sm${PRIMARY.includes(action) ? ' primary' : ''}`} onClick={() => review(action)}>
              {t(`memory.actions.${action}`)}
            </button>
          ))}
        </span>
      </div>
    </article>
  )
}

/** The new fact next to the one it contradicts, with the three ways out. */
function ConflictBlock({ fact, facts, projectId, onResolve }: {
  fact: MemoryFact
  facts: MemoryFact[]
  projectId: string
  onResolve: (action: MemoryReviewAction) => void
}) {
  const { t } = useTranslation()
  const conflict = fact.conflict!
  const current = facts.find((f) => f.id === conflict.factId)
  return (
    <section className="conflict" aria-label={t('memory.conflict.title', { fact: conflict.factId })}>
      <div className="conflict-title">
        {t('memory.conflict.title', { fact: conflict.factId })}
        {conflict.note && !conflict.change && <> · <span className="muted">{conflict.note}</span></>}
      </div>
      {conflict.change && <div className="banner warn fact-stale">{t(`memory.conflict.changes.${conflict.change}`, { fact: conflict.factId, from: conflict.from ?? '' })}</div>}
      <div className="conflict-grid">
        <div className="conflict-side current">
          <div className="label"><FactRef id={conflict.factId} facts={facts} projectId={projectId} label={t('memory.conflict.current', { fact: conflict.factId })} /></div>
          {current
            ? <><div className="fact-text">{factText(current.text)}</div><EvidenceList evidence={current.evidence} /></>
            : <div className="faint">{t('memory.conflict.gone', { fact: conflict.factId })}</div>}
        </div>
        <div className="conflict-side proposed">
          <div className="label">{t('memory.conflict.proposed', { fact: fact.id })}</div>
          <div className="fact-text">{factText(fact.text)}</div>
          <EvidenceList evidence={fact.evidence} />
        </div>
      </div>
      <div className="row wrap">
        {(['accept', 'keep_existing', 'keep_both'] as const).map((action) => (
          <Hint key={action} text={t(`memory.actionInfo.${action}`, { fact: conflict.factId })}>
            <button className={`btn sm${action === 'accept' ? ' primary' : ''}`} onClick={() => onResolve(action)}>
              {t(`memory.actions.${action}`, { fact: conflict.factId })}
            </button>
          </Hint>
        ))}
      </div>
    </section>
  )
}

/** What a fact rests on; quotes show on hover. */
function EvidenceList({ evidence }: { evidence: Evidence[] }) {
  const { t } = useTranslation()
  if (evidence.length === 0) return null
  return (
    <div className="evidence">
      <span className="faint">{t('memory.evidence.label')}:</span>
      {evidence.map((e) => {
        const chip = <span className={`evidence-item ${e.kind}`}>{evidenceText(e)}</span>
        return e.quote ? <Hint key={`${e.kind}:${e.ref}`} text={`“${e.quote}”`}>{chip}</Hint> : <span key={`${e.kind}:${e.ref}`}>{chip}</span>
      })}
    </div>
  )
}

/** Link to another fact by id, on the tab of its current status; plain text if it no longer exists. */
function FactRef({ id, facts, projectId, label }: { id: string; facts: MemoryFact[]; projectId: string; label?: string }) {
  const target = facts.find((f) => f.id === id)
  return target ? <Link to={factLink(projectId, target)}>{label ?? id}</Link> : <>{label ?? id}</>
}

function StaleBanner({ reason, facts, projectId }: { reason: NonNullable<MemoryFact['staleReason']>; facts: MemoryFact[]; projectId: string }) {
  const { t } = useTranslation()
  const other = reason.code === 'conflicts_with' || reason.code === 'duplicate_of' ? facts.find((f) => f.id === reason.factId) : undefined
  return (
    <div className="banner warn fact-stale">
      <div className="grow">
        <div>{staleText(reason)}</div>
        {other && (
          <div className="fact-other">
            <FactRef id={other.id} facts={facts} projectId={projectId} />: {factText(other.text)}
          </div>
        )}
      </div>
      {other && <span className="faint">{t(`memory.status.${other.status}`)}</span>}
    </div>
  )
}

function FactForm({ title, initial, areas, onSave, onCancel }: {
  title: string
  initial: MemoryFactInput
  areas: string[]
  onSave: (input: MemoryFactInput) => Promise<void>
  onCancel: () => void
}) {
  const { t } = useTranslation()
  const api = useApi()
  const ids = { type: useId(), area: useId(), text: useId(), scope: useId(), areas: useId(), areaNote: useId(), textNote: useId(), scopeNote: useId(), evidence: useId(), evidenceNote: useId() }
  const formRef = useRef<HTMLFormElement>(null)
  const [type, setType] = useState(initial.type)
  const [area, setArea] = useState(initial.area)
  const [text, setText] = useState(initial.text)
  const [scope, setScope] = useState(initial.scope.join(', '))
  const [source, setSource] = useState('')
  // Editing keeps the fact's evidence visible and removable; a new source is added next to it.
  const [kept, setKept] = useState<Evidence[]>(initial.evidence ?? [])
  const [touched, setTouched] = useState(false)
  const [failure, setFailure] = useState<string>()
  const input: MemoryFactInput = { type, area, text, scope: parseScope(scope), evidence: [...kept, ...parseEvidence(source)] }
  const errors: ProfileValidationError[] = api.validateMemoryFact(input)
  const errorFor = (path: string) => {
    const e = touched ? errors.find((x) => x.path === path) : undefined
    return e ? validationText(e) : undefined
  }

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    setTouched(true)
    if (errors.length > 0) {
      // Move focus to the first invalid field; its message is linked through aria-describedby.
      const first = errors[0]!.path === 'area' ? ids.area : ids.text
      formRef.current?.querySelector<HTMLElement>(`[id="${first}"]`)?.focus()
      return
    }
    try { await onSave(input) } catch (err) { setFailure(errorText(err)) }
  }

  return (
    <form ref={formRef} className="card fact-form" onSubmit={submit} aria-label={title} noValidate>
      <div className="card-head">{title}</div>
      <div className="card-body stack">
        <div className="row wrap" style={{ alignItems: 'flex-start' }}>
          <div className="field">
            <label htmlFor={ids.type}>{t('memory.type')}</label>
            <select id={ids.type} className="select" value={type} onChange={(e) => setType(e.target.value as MemoryFactInput['type'])}>
              {FACT_TYPES.map((ft) => <option key={ft} value={ft}>{factTypeLabel(ft)}</option>)}
            </select>
          </div>
          <div className="field grow">
            <label htmlFor={ids.area}>{t('memory.area')}</label>
            <input id={ids.area} className="input" list={ids.areas} value={area} aria-invalid={!!errorFor('area')} aria-describedby={ids.areaNote} onChange={(e) => setArea(e.target.value)} />
            <datalist id={ids.areas}>{areas.map((a) => <option key={a} value={a} />)}</datalist>
            <span id={ids.areaNote} className={errorFor('area') ? 'field-error' : 'hint'}>{errorFor('area') ?? t('memory.form.areaHint')}</span>
          </div>
        </div>
        <div className="field">
          <label htmlFor={ids.text}>{t('memory.form.text')}</label>
          <textarea id={ids.text} className="textarea" rows={3} value={text} aria-invalid={!!errorFor('text')} aria-describedby={ids.textNote} onChange={(e) => setText(e.target.value)} />
          <span className="row">
            <span id={ids.textNote} className={errorFor('text') ? 'field-error' : 'hint'}>{errorFor('text') ?? t('memory.form.textHint')}</span>
            <span className={`spacer hint${text.trim().length > FACT_MAX ? ' over' : ''}`}>{t('memory.form.textCounter', { n: text.trim().length, max: FACT_MAX })}</span>
          </span>
        </div>
        <div className="field">
          <label htmlFor={ids.scope}>{t('memory.form.scope')}</label>
          <input id={ids.scope} className="input mono" value={scope} placeholder="src/Orders/**, tests/**" aria-describedby={ids.scopeNote} onChange={(e) => setScope(e.target.value)} />
          <span id={ids.scopeNote} className="hint">{t('memory.form.scopeHint')}</span>
        </div>
        {kept.length > 0 && (
          <div className="field">
            <span className="label">{t('memory.evidence.label')}</span>
            <div className="evidence">
              {kept.map((e) => (
                <span key={`${e.kind}:${e.ref}`} className="evidence-item">
                  {evidenceText(e)}
                  <button type="button" className="evidence-remove" aria-label={t('memory.form.removeEvidence', { ref: e.ref })}
                    onClick={() => setKept((list) => list.filter((x) => x !== e))}>×</button>
                </span>
              ))}
            </div>
          </div>
        )}
        <div className="field">
          <label htmlFor={ids.evidence}>{t('memory.form.evidence')}</label>
          <input id={ids.evidence} className="input mono" value={source} placeholder="docs/build.md, PROJ-123, https://…" aria-describedby={ids.evidenceNote} onChange={(e) => setSource(e.target.value)} />
          <span id={ids.evidenceNote} className="hint">{t('memory.form.evidenceHint')}</span>
        </div>
        {failure && <div className="error-box" role="alert">{failure}</div>}
        <div className="row">
          <button type="submit" className="btn primary">{t('memory.form.save')}</button>
          <button type="button" className="btn" onClick={onCancel}>{t('memory.form.cancel')}</button>
        </div>
      </div>
    </form>
  )
}

function LogTable({ page, facts, now, projectId }: { page: Page<MemoryEvent>; facts: MemoryFact[]; now: number; projectId: string }) {
  const { t } = useTranslation()
  if (page.total === 0) return <div className="empty">{t('memory.log.empty')}</div>
  const fact = (id: string) => facts.find((f) => f.id === id)
  return (
    <>
      <div className="card">
        <table className="list">
          <thead><tr><th style={{ width: 120 }}>{t('memory.log.when')}</th><th style={{ width: 140 }}>{t('memory.log.who')}</th><th style={{ width: 110 }}>{t('memory.log.fact')}</th><th>{t('memory.log.what')}</th></tr></thead>
          <tbody>
            {page.items.map((e) => {
              const f = e.factId ? fact(e.factId) : undefined
              return (
                <tr key={e.id} style={{ cursor: 'default' }}>
                  <td className="faint">{formatAgo(e.at, now)}</td>
                  <td>{t(`memory.log.actors.${e.actor}`)}</td>
                  <td className="mono">{f ? <Link to={factLink(projectId, f)}>{f.id}</Link> : (e.factId ?? '—')}</td>
                  <td>
                    {eventText(e)}
                    {e.taskId && <> <Link to={`/tasks/${e.taskId}`} className="mono">{e.taskId}</Link></>}
                    {e.note && <span className="faint"> · “{e.note}”</span>}
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
      </div>
      <Pagination page={page} label={t('memory.tabs.log')} />
    </>
  )
}
