import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useQuery } from '../api/context'
import { usePageTitle } from '../hooks/usePageTitle'
import { StackedBarChart } from '../components/StackedBarChart'
import { ErrorBox, Loading, Metric } from '../components/ui'
import { formatTokens } from '../domain/format'

const PERIODS = [7, 14, 30]

export function AnalyticsPage() {
  const { t } = useTranslation()
  usePageTitle(t('analytics.title'))
  const [days, setDays] = useState(14)
  const statsQ = useQuery((a) => a.getDailyStats(days), [days])

  if (statsQ.error) return <main className="main"><ErrorBox error={statsQ.error} /></main>
  if (!statsQ.data) return <main className="main"><Loading /></main>
  const stats = statsQ.data
  const sum = (f: (s: (typeof stats)[number]) => number) => stats.reduce((acc, s) => acc + f(s), 0)
  const merged = sum((s) => s.merged)
  const prOpen = sum((s) => s.prOpen)
  const stopped = sum((s) => s.stopped)
  const branchReady = sum((s) => s.branchReady)
  const tokens = sum((s) => s.tokensClaude + s.tokensCodex)
  const finished = merged + prOpen + branchReady + stopped

  return (
    <main className="main">
      <div className="page-head">
        <h1>{t('analytics.title')}</h1>
        <div className="actions">
          <div className="segmented" role="group" aria-label={t('analytics.period')}>
            {PERIODS.map((p) => (
              <button key={p} className={days === p ? 'active' : ''} aria-pressed={days === p} onClick={() => setDays(p)}>{t('analytics.days', { n: p })}</button>
            ))}
          </div>
        </div>
      </div>

      <div className="metrics" style={{ marginBottom: 16 }}>
        <Metric label={t('analytics.tasksFinished')} value={finished} sub={t('analytics.overDays', { days })} />
        <Metric label={t('analytics.reachPr')} value={finished ? `${Math.round(((merged + prOpen) / finished) * 100)}%` : '—'} sub={t('analytics.stopped', { count: stopped })} />
        <Metric label={t('analytics.tokens')} value={formatTokens(tokens)} sub={t('analytics.perDay', { avg: formatTokens(tokens / days) })} />
        <Metric label={t('analytics.tokensPerTask')} value={finished ? formatTokens(tokens / finished) : '—'} sub={t('analytics.finishedTasks')} />
      </div>

      <div className="stack">
        <StackedBarChart
          title={t('analytics.tokensPerDay')}
          unitLabel={t('analytics.tokensUnit')}
          series={[{ name: 'Claude', color: 'var(--series-claude)' }, { name: 'Codex', color: 'var(--series-codex)' }]}
          bars={stats.map((s) => ({ label: s.date, values: [s.tokensClaude, s.tokensCodex] }))}
          format={formatTokens}
        />
        <StackedBarChart
          title={t('analytics.byOutcome')}
          unitLabel={t('analytics.tasksUnit')}
          series={[
            { name: t('analytics.merged'), color: 'var(--st-done)' },
            { name: t('analytics.prAwaiting'), color: 'var(--st-waiting)' },
            ...(branchReady > 0 ? [{ name: t('analytics.branchReadySeries'), color: 'var(--text-3)' }] : []),
            { name: t('analytics.stoppedSeries'), color: 'var(--st-failed)' },
          ]}
          bars={stats.map((s) => ({ label: s.date, values: [s.merged, s.prOpen, ...(branchReady > 0 ? [s.branchReady] : []), s.stopped] }))}
          format={(v) => String(Math.round(v))}
        />
      </div>
    </main>
  )
}
