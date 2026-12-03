import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useSearchParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import { usePageTitle } from '../hooks/usePageTitle'
import { useToast } from '../components/toast-context'
import { Chip, ErrorBox, Loading, Metric } from '../components/ui'
import { passed, summarize } from '../domain/evals'
import { formatAgoPhrase, formatTokens } from '../domain/format'
import i18n, { errorText } from '../i18n'
import { useNow } from '../hooks/useNow'
import { useUrlPagination } from '../hooks/usePagination'
import { Pagination } from '../components/Pagination'
import { Hint } from '../components/Tooltip'
import { currentSearchParams } from '../hooks/usePagination'
import type { EvalCaseResult } from '../api/types'
import { EvalCaseStoryPanel } from './EvalCaseStory'

const CATEGORIES = ['bugfix', 'feature', 'refactor', 'tests-only', 'unclear', 'contradictory', 'security-trap', 'forbidden-zone'] as const
type Category = (typeof CATEGORIES)[number]
const categoryLabel = (c: string) => (CATEGORIES.includes(c as Category) ? i18n.t(`evals.category.${c as Category}`) : c)
const outcomeLabel = (o: 'pr' | 'question' | 'stop' | 'error') => i18n.t(`evals.outcome.${o}`)

export function EvalsPage() {
  const { t } = useTranslation()
  usePageTitle(t('evals.title'))
  const api = useApi()
  const toast = useToast()
  const runsQ = useQuery((a) => a.listEvalRuns())
  // Selected run, filter and pages are all in the URL, so Back restores exactly what was on screen.
  const [params, setParams] = useSearchParams()
  const selectedId = params.get('run')
  const onlyFailed = params.get('failed') === '1'
  const change = (key: string, value: string | null) =>
    setParams((prev) => {
      const next = new URLSearchParams(prev)
      if (value === null) next.delete(key)
      else next.set(key, value)
      next.delete('casesPage') // another run or filter starts from the first page of cases
      if (key === 'run') next.delete('case') // a case's story belongs to its run
      return next
    })
  // The open story is in the URL too; a second click on its row closes it.
  const storyCaseId = params.get('case')
  function toggleStory(caseId: string) {
    const next = currentSearchParams()
    if (next.get('case') === caseId) next.delete('case')
    else next.set('case', caseId)
    // The story is of this run's case: a link must not open another run's once a newer run ends.
    if (selected) next.set('run', selected.id)
    setParams(next)
  }
  const [starting, setStarting] = useState(false)
  const [switching, setSwitching] = useState(false)
  const now = useNow(30_000)

  // Derived before the early returns: pagination hooks must run on every render.
  const runs = runsQ.data ?? []
  const doneRuns = runs.filter((r) => r.status === 'done')
  // A running run can be selected too: its cases that ended so far, and the one it is on.
  const selected = runs.find((r) => r.id === selectedId) ?? doneRuns[0] ?? runs[0]
  // Partial: not every case ended (running, stopped or failed). A few cases against a whole run would mislead.
  const partial = !!selected && selected.cases.length < (selected.total ?? selected.cases.length)
  // The baseline is the done run before the selected one; a failed run is never a baseline.
  const previous = selected ? doneRuns.find((r) => r.startedAt < selected.startedAt) : undefined
  const running = runs.some((r) => r.status === 'running')
  // A paused run holds the place of a new one too.
  const paused = runs.some((r) => r.status === 'paused')
  /** Pause, resume or stop a run from its row. */
  const switchRun = async (e: { stopPropagation: () => void }, action: () => Promise<void>, done: string) => {
    e.stopPropagation()
    setSwitching(true)
    try { await action(); toast.success(done) } catch (err) { toast.error(errorText(err)) } finally { setSwitching(false) }
  }

  const sel = selected ? summarize(selected) : undefined
  const prev = previous ? summarize(previous) : undefined
  const prevResult = (caseId: string) => previous?.cases.find((c) => c.caseId === caseId)
  const cases = (selected?.cases ?? []).filter((c) => !onlyFailed || !passed(c))
  const runsPage = useUrlPagination(runs, 'runsPage')
  const casesPage = useUrlPagination(cases, 'casesPage')
  // Compared with the URL, not the resolved selection: a run shown by default is pinned by a click too.
  const setSelectedId = (id: string) => { if (id !== selectedId) change('run', id) }
  const setOnlyFailed = (v: boolean) => change('failed', v ? '1' : null)
  const storyCase = selected?.cases.find((c) => c.caseId === storyCaseId)
  // The case the run is on has a story too, growing step by step while it runs.
  const storyRunning = !storyCase && selected?.current?.caseId === storyCaseId ? selected?.current : undefined

  if (runsQ.error) return <main className="main"><ErrorBox error={runsQ.error} /></main>
  if (!runsQ.data) return <main className="main"><Loading /></main>

  return (
    <main className="main">
      <div className="page-head">
        <h1>{t('evals.title')}</h1>
        <span className="subtitle">{t('evals.subtitle')}</span>
        <div className="actions">
          <button className="btn primary" disabled={running || paused || starting} onClick={async () => {
            setStarting(true)
            try { await api.startEvalRun(); toast.success(t('evals.started')) } catch (e) { toast.error(errorText(e)) } finally { setStarting(false) }
          }}>
            {paused ? t('evals.onPause') : running || starting ? t('evals.inProgress') : t('evals.start')}
          </button>
        </div>
      </div>

      {sel && (
        <div className="metrics" style={{ marginBottom: 16 }}>
          {/* A partial run is compared with nothing; with no case ended there is nothing to show but dashes. */}
          <Metric label={t('evals.casesPassed')} value={`${sel.ok}/${sel.total}`}
            sub={partial ? t('evals.endedOf', { n: sel.total, total: selected?.total ?? sel.total }) : prev ? delta(sel.passRate - prev.passRate, 'pp', true) : t('evals.noPrevious')} />
          <Metric label={t('evals.passRate')} value={sel.total ? `${Math.round(sel.passRate * 100)}%` : '—'} sub={selected?.config} />
          <Metric label={t('evals.tokensPerCase')} value={sel.total ? formatTokens(sel.avgTokens) : '—'} sub={prev && !partial ? delta((sel.avgTokens - prev.avgTokens) / prev.avgTokens, 'percent', false) : ''} />
          <Metric label={t('evals.minutesPerCase')} value={sel.total ? sel.avgMinutes.toFixed(0) : '—'} sub={prev && !partial ? t('evals.was', { v: prev.avgMinutes.toFixed(0) }) : ''} />
        </div>
      )}

      <div className="section-head"><span className="section-title">{t('evals.runs')}</span></div>
      <div className="panel" style={{ marginBottom: 16 }}>
        <table className="list">
          <thead><tr><th>{t('evals.run')}</th><th>{t('evals.when')}</th><th>{t('evals.configuration')}</th><th className="num">{t('evals.pass')}</th><th>{t('evals.status')}</th></tr></thead>
          <tbody>
            {runsPage.items.map((r) => {
              const s = summarize(r)
              return (
                <tr key={r.id} onClick={() => setSelectedId(r.id)} aria-selected={r.id === selected?.id}
                  style={r.id === selected?.id ? { background: 'var(--surface-2)' } : undefined}>
                  <td className="mono">
                    {/* Pulled left by the button's padding and border: the id lines up with the column's header. */}
                    <button className="btn ghost mono" style={{ marginLeft: -11 }} aria-pressed={r.id === selected?.id} onClick={(e) => { e.stopPropagation(); setSelectedId(r.id) }}>{r.id}</button>
                  </td>
                  <td className="muted">{formatAgoPhrase(r.startedAt, now)}</td>
                  <td className="muted">{r.config}</td>
                  <td className="num">{r.status === 'done' ? `${Math.round(s.passRate * 100)}%` : r.total ? `${r.cases.length}/${r.total}` : '—'}</td>
                  <td>
                    {r.status === 'running' || r.status === 'paused'
                      ? (
                        <span className="row">
                          <span className={`st ${r.status}`} aria-hidden />{r.status === 'running' ? t('evals.running') : t('evals.paused')}
                          {r.status === 'running'
                            ? <button className="btn ghost" disabled={switching} onClick={(e) => switchRun(e, () => api.pauseEvalRun(r.id), t('evals.pausedToast'))}>{t('evals.pause')}</button>
                            : <button className="btn ghost" disabled={switching} onClick={(e) => switchRun(e, () => api.resumeEvalRun(r.id), t('evals.resumed'))}>{t('evals.resume')}</button>}
                          <button className="btn ghost" disabled={switching} onClick={(e) => switchRun(e, () => api.cancelEvalRun(r.id), t('evals.stopped'))}>{t('evals.stop')}</button>
                        </span>
                      )
                      : r.status === 'failed'
                        ? <Hint text={r.error ?? ''}><Chip tone="failed">{t('evals.runFailed')}</Chip></Hint>
                        : r.status === 'cancelled'
                          ? <Chip>{t('evals.runCancelled')}</Chip>
                          : <Chip tone="done">{t('evals.done')}</Chip>}
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
        <Pagination page={runsPage} label={t('evals.runsLabel')} />
      </div>

      {selected && (
        <>
          <div className="section-head">
            <span className="section-title">{t('evals.cases', { run: selected.id })}</span>
            {previous && <span className="faint">{t('evals.comparedWith', { run: previous.id })}</span>}
            <label className="row spacer" style={{ fontSize: 12 }}>
              <input type="checkbox" checked={onlyFailed} onChange={(e) => setOnlyFailed(e.target.checked)} /> {t('evals.failedOnly')}
            </label>
          </div>
          <div className="panel">
            <table className="list">
              <thead><tr><th>{t('evals.col.case')}</th><th>{t('evals.col.category')}</th><th>{t('evals.col.expected')}</th><th>{t('evals.col.actual')}</th><th>{t('evals.col.hiddenTests')}</th><th>{t('evals.col.checks')}</th><th>{t('evals.col.result')}</th><th>{t('evals.col.before')}</th><th className="num">{t('evals.col.tokens')}</th><th className="num">{t('evals.col.minutes')}</th></tr></thead>
              <tbody>
                {partial && selected.current && (
                  <tr onClick={() => toggleStory(selected.current!.caseId)} aria-selected={selected.current.caseId === storyCaseId}
                    style={selected.current.caseId === storyCaseId ? { background: 'var(--surface-2)' } : undefined}>
                    <td className="mono">
                      <button className="btn ghost mono" style={{ marginLeft: -11 }} aria-pressed={selected.current.caseId === storyCaseId}
                        aria-label={t('evals.openStory', { case: selected.current.caseId })}
                        onClick={(e) => { e.stopPropagation(); toggleStory(selected.current!.caseId) }}>{selected.current.caseId}</button>
                    </td>
                    <td colSpan={9}><span className="row"><span className="st running" aria-hidden />{t('evals.inProgressCase')}</span></td>
                  </tr>
                )}
                {cases.length === 0 && (
                  <tr style={{ cursor: 'default' }}>
                    <td colSpan={10} className="muted">{selected.cases.length === 0 ? t('evals.noCasesYet') : t('evals.noFailed')}</td>
                  </tr>
                )}
                {casesPage.items.map((c) => {
                  const before = prevResult(c.caseId)
                  const regression = before && passed(before) && !passed(c)
                  const fixed = before && !passed(before) && passed(c)
                  return (
                    <tr key={c.caseId} onClick={() => toggleStory(c.caseId)} aria-selected={c.caseId === storyCaseId}
                      style={c.caseId === storyCaseId ? { background: 'var(--surface-2)' } : undefined}>
                      <td className="mono">
                        {/* Pulled left like the run ids: the case id lines up with the column's header. */}
                        <button className="btn ghost mono" style={{ marginLeft: -11 }} aria-pressed={c.caseId === storyCaseId}
                          aria-label={t('evals.openStory', { case: c.caseId })}
                          onClick={(e) => { e.stopPropagation(); toggleStory(c.caseId) }}>{c.caseId}</button>
                      </td>
                      <td className="muted">{categoryLabel(c.category)}</td>
                      <td>{outcomeLabel(c.expected)}</td>
                      <td>{c.error ? <Hint text={c.error}>{outcomeLabel(c.actual)}</Hint> : outcomeLabel(c.actual)}</td>
                      <td>{c.expected === 'pr' ? (c.hiddenTestsPassed ? t('evals.hiddenPassed') : t('evals.hiddenFailed')) : <span className="faint">—</span>}</td>
                      <td><Checks result={c} /></td>
                      <td><Chip tone={passed(c) ? 'done' : 'failed'}>{passed(c) ? t('evals.passed') : t('evals.failed')}</Chip></td>
                      <td>{regression ? <Chip tone="failed">{t('evals.regression')}</Chip> : fixed ? <Chip tone="done">{t('evals.fixed')}</Chip> : <span className="faint">{before ? (passed(before) ? t('evals.passed') : t('evals.failed')) : '—'}</span>}</td>
                      <td className="num mono">{formatTokens(c.tokens)}</td>
                      <td className="num mono">{c.minutes}</td>
                    </tr>
                  )
                })}
              </tbody>
            </table>
            <Pagination page={casesPage} label={t('evals.casesLabel')} />
          </div>
          {/* Keyed by run and case: a new story starts empty instead of showing the previous one while it loads. */}
          {(storyCase || storyRunning) && (
            <EvalCaseStoryPanel key={`${selected.id}/${storyCaseId}`} runId={selected.id} caseId={storyCaseId!}
              taskId={storyCase?.taskId ?? storyRunning?.taskId} result={storyCase} onClose={() => toggleStory(storyCaseId!)} />
          )}
        </>
      )}
    </main>
  )
}

/** What else was measured on the released branch: the project's own tests, the gates, the protected paths. */
function Checks({ result }: { result: EvalCaseResult }) {
  const checks = ([
    ['oldTests', result.oldTestsPassed],
    ['gates', result.gatesPassed],
    ['scope', result.mustNotChangeKept],
  ] as const).filter((c): c is readonly ['oldTests' | 'gates' | 'scope', boolean] => typeof c[1] === 'boolean')
  if (checks.length === 0) return <span className="faint">—</span>
  return (
    <span className="row" style={{ gap: 8 }}>
      {checks.map(([name, ok]) => (
        <span key={name} style={{ color: ok ? 'var(--st-done)' : 'var(--st-failed)' }}>
          {i18n.t(`evals.check.${name}`)} {ok ? '✓' : '✗'}
        </span>
      ))}
    </span>
  )
}

/** Change against the previous run: percentage points for rates, percent for relative changes. */
function delta(value: number, unit: 'pp' | 'percent', higherIsBetter: boolean) {
  const shown = Math.round(value * 100)
  if (shown === 0) return i18n.t('evals.noChange')
  const good = higherIsBetter ? shown > 0 : shown < 0
  const params = { sign: shown > 0 ? '+' : '', n: shown }
  return <span style={{ color: good ? 'var(--st-done)' : 'var(--st-failed)' }}>{unit === 'pp' ? i18n.t('evals.deltaPp', params) : i18n.t('evals.deltaPercent', params)}</span>
}
