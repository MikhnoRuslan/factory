import { useState } from 'react'
import { useQuery } from '../api/context'
import { usePageTitle } from '../hooks/usePageTitle'
import { StackedBarChart } from '../components/StackedBarChart'
import { ErrorBox, Loading, Metric } from '../components/ui'
import { formatTokens } from '../domain/format'

const PERIODS = [7, 14, 30]

export function AnalyticsPage() {
  usePageTitle('Аналитика')
  const [days, setDays] = useState(14)
  const statsQ = useQuery((a) => a.getDailyStats(days), [days])

  if (statsQ.error) return <main className="main"><ErrorBox error={statsQ.error} /></main>
  if (!statsQ.data) return <main className="main"><Loading /></main>
  const stats = statsQ.data
  const sum = (f: (s: (typeof stats)[number]) => number) => stats.reduce((acc, s) => acc + f(s), 0)
  const merged = sum((s) => s.merged)
  const prOpen = sum((s) => s.prOpen)
  const stopped = sum((s) => s.stopped)
  const tokens = sum((s) => s.tokensClaude + s.tokensCodex)
  const finished = merged + prOpen + stopped

  return (
    <main className="main">
      <div className="page-head">
        <h1>Аналитика</h1>
        <div className="actions">
          <div className="segmented" role="group" aria-label="Период">
            {PERIODS.map((p) => (
              <button key={p} className={days === p ? 'active' : ''} aria-pressed={days === p} onClick={() => setDays(p)}>{p} дн</button>
            ))}
          </div>
        </div>
      </div>

      <div className="metrics" style={{ marginBottom: 16 }}>
        <Metric label="Задач завершено" value={finished} sub={`за ${days} дн`} />
        <Metric label="Доходят до PR" value={finished ? `${Math.round(((merged + prOpen) / finished) * 100)}%` : '—'} sub={`${stopped} остановлены`} />
        <Metric label="Токены" value={formatTokens(tokens)} sub={`в среднем ${formatTokens(tokens / days)} в день`} />
        <Metric label="Токенов на задачу" value={finished ? formatTokens(tokens / finished) : '—'} sub="по завершённым" />
      </div>

      <div className="stack">
        <StackedBarChart
          title="Токены по дням"
          unitLabel="токенов"
          series={[{ name: 'Claude', color: 'var(--series-claude)' }, { name: 'Codex', color: 'var(--series-codex)' }]}
          bars={stats.map((s) => ({ label: s.date, values: [s.tokensClaude, s.tokensCodex] }))}
          format={formatTokens}
        />
        <StackedBarChart
          title="Задачи по итогам"
          unitLabel="задач"
          series={[
            { name: 'Смёржено', color: 'var(--st-done)' },
            { name: 'PR ждёт ревью', color: 'var(--st-waiting)' },
            { name: 'Остановлено', color: 'var(--st-failed)' },
          ]}
          bars={stats.map((s) => ({ label: s.date, values: [s.merged, s.prOpen, s.stopped] }))}
          format={(v) => String(Math.round(v))}
        />
      </div>
    </main>
  )
}
