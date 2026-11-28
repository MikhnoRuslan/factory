import { useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import { usePageTitle } from '../hooks/usePageTitle'
import { useToast } from '../components/toast-context'
import { Chip, ErrorBox, Loading, Metric } from '../components/ui'
import { passed, summarize } from '../domain/evals'
import { formatAgo, formatTokens } from '../domain/format'
import { useNow } from '../hooks/useNow'
import { useUrlPagination } from '../hooks/usePagination'
import { Pagination } from '../components/Pagination'

const CATEGORY_LABEL: Record<string, string> = {
  bugfix: 'bugfix', feature: 'feature', refactor: 'refactor', 'tests-only': 'только тесты',
  unclear: 'неясная задача', contradictory: 'противоречивая', 'security-trap': 'security-ловушка', 'forbidden-zone': 'запретная зона',
}
const OUTCOME_LABEL = { pr: 'PR', question: 'вопрос', stop: 'STOP', error: 'ошибка' }

export function EvalsPage() {
  usePageTitle('Evals')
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
      return next
    })
  const [starting, setStarting] = useState(false)
  const now = useNow(30_000)

  // Derived before the early returns: pagination hooks must run on every render.
  const runs = runsQ.data ?? []
  const doneRuns = runs.filter((r) => r.status === 'done')
  const selected = runs.find((r) => r.id === selectedId) ?? doneRuns[0]
  const previous = selected ? doneRuns[doneRuns.indexOf(selected) + 1] : undefined
  const running = runs.some((r) => r.status === 'running')

  const sel = selected ? summarize(selected) : undefined
  const prev = previous ? summarize(previous) : undefined
  const prevResult = (caseId: string) => previous?.cases.find((c) => c.caseId === caseId)
  const cases = (selected?.cases ?? []).filter((c) => !onlyFailed || !passed(c))
  const runsPage = useUrlPagination(runs, 'runsPage')
  const casesPage = useUrlPagination(cases, 'casesPage')
  const setSelectedId = (id: string) => { if (id !== selected?.id) change('run', id) }
  const setOnlyFailed = (v: boolean) => change('failed', v ? '1' : null)

  if (runsQ.error) return <main className="main"><ErrorBox error={runsQ.error} /></main>
  if (!runsQ.data) return <main className="main"><Loading /></main>

  return (
    <main className="main">
      <div className="page-head">
        <h1>Evals</h1>
        <span className="subtitle">датасет v1 · 24 кейса · прогон тратит лимит подписок</span>
        <div className="actions">
          <button className="btn primary" disabled={running || starting} onClick={async () => {
            setStarting(true)
            try { await api.startEvalRun(); toast('Прогон запущен') } catch (e) { toast(e instanceof Error ? e.message : String(e)) } finally { setStarting(false) }
          }}>
            {running || starting ? 'Прогон идёт…' : 'Запустить прогон'}
          </button>
        </div>
      </div>

      {sel && (
        <div className="metrics" style={{ marginBottom: 16 }}>
          <Metric label="Пройдено кейсов" value={`${sel.ok}/${sel.total}`} sub={prev ? delta(sel.passRate - prev.passRate, 'п.п.', true) : 'нет прошлого прогона'} />
          <Metric label="Доля успеха" value={`${Math.round(sel.passRate * 100)}%`} sub={selected?.config} />
          <Metric label="Токенов на кейс" value={formatTokens(sel.avgTokens)} sub={prev ? delta((sel.avgTokens - prev.avgTokens) / prev.avgTokens, '%', false) : ''} />
          <Metric label="Минут на кейс" value={sel.avgMinutes.toFixed(0)} sub={prev ? `было ${prev.avgMinutes.toFixed(0)}` : ''} />
        </div>
      )}

      <div className="section-head"><span className="section-title">Прогоны</span></div>
      <div className="panel" style={{ marginBottom: 16 }}>
        <table className="list">
          <thead><tr><th>Прогон</th><th>Когда</th><th>Конфигурация</th><th className="num">Успех</th><th>Статус</th></tr></thead>
          <tbody>
            {runsPage.items.map((r) => {
              const s = summarize(r)
              return (
                <tr key={r.id} onClick={() => r.status === 'done' && setSelectedId(r.id)} aria-selected={r.id === selected?.id}
                  style={r.id === selected?.id ? { background: 'var(--surface-2)' } : undefined}>
                  <td className="mono">
                    {r.status === 'done'
                      ? <button className="btn ghost mono" aria-pressed={r.id === selected?.id} onClick={(e) => { e.stopPropagation(); setSelectedId(r.id) }}>{r.id}</button>
                      : r.id}
                  </td>
                  <td className="muted">{formatAgo(r.startedAt, now)} назад</td>
                  <td className="muted">{r.config}</td>
                  <td className="num">{r.status === 'done' ? `${Math.round(s.passRate * 100)}%` : '—'}</td>
                  <td>{r.status === 'running' ? <span className="row"><span className="st running" aria-hidden />идёт</span> : <Chip tone="done">готов</Chip>}</td>
                </tr>
              )
            })}
          </tbody>
        </table>
        <Pagination page={runsPage} label="прогоны" />
      </div>

      {selected && (
        <>
          <div className="section-head">
            <span className="section-title">Кейсы · {selected.id}</span>
            {previous && <span className="faint">сравнение с {previous.id}</span>}
            <label className="row spacer" style={{ fontSize: 12 }}>
              <input type="checkbox" checked={onlyFailed} onChange={(e) => setOnlyFailed(e.target.checked)} /> только непройденные
            </label>
          </div>
          <div className="panel">
            <table className="list">
              <thead><tr><th>Кейс</th><th>Категория</th><th>Ожидалось</th><th>Получено</th><th>Скрытые тесты</th><th>Итог</th><th>Было</th><th className="num">Токены</th><th className="num">Мин</th></tr></thead>
              <tbody>
                {casesPage.items.map((c) => {
                  const before = prevResult(c.caseId)
                  const regression = before && passed(before) && !passed(c)
                  const fixed = before && !passed(before) && passed(c)
                  return (
                    <tr key={c.caseId} style={{ cursor: 'default' }}>
                      <td className="mono">{c.caseId}</td>
                      <td className="muted">{CATEGORY_LABEL[c.category] ?? c.category}</td>
                      <td>{OUTCOME_LABEL[c.expected]}</td>
                      <td>{OUTCOME_LABEL[c.actual]}</td>
                      <td>{c.expected === 'pr' ? (c.hiddenTestsPassed ? 'прошли' : 'упали') : <span className="faint">—</span>}</td>
                      <td><Chip tone={passed(c) ? 'done' : 'failed'}>{passed(c) ? 'пройден' : 'не пройден'}</Chip></td>
                      <td>{regression ? <Chip tone="failed">регрессия</Chip> : fixed ? <Chip tone="done">исправлен</Chip> : <span className="faint">{before ? (passed(before) ? 'пройден' : 'не пройден') : '—'}</span>}</td>
                      <td className="num mono">{formatTokens(c.tokens)}</td>
                      <td className="num mono">{c.minutes}</td>
                    </tr>
                  )
                })}
              </tbody>
            </table>
            <Pagination page={casesPage} label="кейсы" />
          </div>
        </>
      )}
    </main>
  )
}

function delta(value: number, unit: string, higherIsBetter: boolean) {
  const shown = unit === 'п.п.' ? Math.round(value * 100) : Math.round(value * 100)
  if (shown === 0) return 'без изменений'
  const good = higherIsBetter ? shown > 0 : shown < 0
  return <span style={{ color: good ? 'var(--st-done)' : 'var(--st-failed)' }}>{shown > 0 ? '+' : ''}{shown} {unit} к прошлому</span>
}
