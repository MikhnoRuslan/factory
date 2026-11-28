import { useTranslation } from 'react-i18next'
import { useState } from 'react'
import { niceScale } from '../domain/chart'
import { useElementWidth } from '../hooks/useElementWidth'
import { useLocalPagination } from '../hooks/usePagination'
import { Pagination } from './Pagination'

export interface Series {
  name: string
  /** CSS color (token) for the series. */
  color: string
}

export interface Bar {
  label: string
  values: number[]
}

const H = 220
const PAD = { top: 10, right: 8, bottom: 24, left: 48 }
const GAP = 2 // surface gap between stacked segments


/** Rect with rounded top corners only (the data end), anchored to the baseline. */
function topRoundedRect(x: number, y: number, w: number, h: number, r: number) {
  const rr = Math.min(r, w / 2, h)
  return `M${x},${y + h}V${y + rr}Q${x},${y} ${x + rr},${y}H${x + w - rr}Q${x + w},${y} ${x + w},${y + rr}V${y + h}Z`
}

/**
 * Stacked bar chart with one y-axis, hover tooltip per column, legend and a table view toggle.
 * Identity never relies on color alone: legend + tooltip names + table view.
 */
export function StackedBarChart({ title, bars, series, format, unitLabel }: {
  title: string
  bars: Bar[]
  series: Series[]
  format: (v: number) => string
  unitLabel: string
}) {
  const { t } = useTranslation()
  const [hover, setHover] = useState<number | null>(null)
  const [asTable, setAsTable] = useState(false)
  const { ref, width: W } = useElementWidth<HTMLDivElement>()
  const totals = bars.map((b) => b.values.reduce((s, v) => s + v, 0))
  const rows = useLocalPagination(bars.map((b, i) => ({ b, total: totals[i]! })))
  const { max, step } = niceScale(Math.max(0, ...totals))
  const plotW = W - PAD.left - PAD.right
  const plotH = H - PAD.top - PAD.bottom
  const slot = plotW / Math.max(bars.length, 1)
  const barW = Math.max(4, Math.min(24, slot * 0.55))
  const y = (v: number) => PAD.top + plotH - (v / max) * plotH
  const ticks = Array.from({ length: Math.round(max / step) + 1 }, (_, i) => i * step)
  const labelEvery = Math.max(1, Math.ceil(bars.length / Math.max(2, Math.floor(plotW / 64))))

  return (
    <div className="card chart-card">
      <div className="chart-head">
        <span className="chart-title">{title}</span>
        <div className="legend" aria-label={t('chart.legend')}>
          {series.map((s) => <span key={s.name}><i style={{ background: s.color }} />{s.name}</span>)}
        </div>
        <div className="segmented spacer" role="group" aria-label={t('chart.view')}>
          <button className={!asTable ? 'active' : ''} aria-pressed={!asTable} onClick={() => setAsTable(false)}>{t('chart.chart')}</button>
          <button className={asTable ? 'active' : ''} aria-pressed={asTable} onClick={() => setAsTable(true)}>{t('chart.table')}</button>
        </div>
      </div>

      {asTable ? (
        <>
        <table className="list">
          <thead><tr><th>{t('chart.date')}</th>{series.map((s) => <th key={s.name} className="num">{s.name}</th>)}<th className="num">{t('chart.totalUnit', { unit: unitLabel })}</th></tr></thead>
          <tbody>
            {rows.items.map(({ b, total }) => (
              <tr key={b.label} style={{ cursor: 'default' }}>
                <td>{b.label}</td>
                {b.values.map((v, j) => <td key={j} className="num mono">{format(v)}</td>)}
                <td className="num mono">{format(total)}</td>
              </tr>
            ))}
          </tbody>
        </table>
        <Pagination page={rows} label={title} />
        </>
      ) : (
        <div className="chart" ref={ref} style={{ position: 'relative' }} onMouseLeave={() => setHover(null)}>
          <svg width={W} height={H} viewBox={`0 0 ${W} ${H}`} role="img" aria-label={t('chart.aria', { title })}>
            {ticks.map((t) => (
              <g key={t}>
                <line className="grid-line" x1={PAD.left} x2={W - PAD.right} y1={y(t)} y2={y(t)} />
                <text className="axis-label" x={PAD.left - 6} y={y(t) + 4} textAnchor="end">{format(t)}</text>
              </g>
            ))}
            {bars.map((b, i) => {
              const cx = PAD.left + slot * i + slot / 2
              let acc = 0
              const visible = b.values.map((v, j) => ({ v, j })).filter((s) => s.v > 0)
              return (
                <g key={b.label}>
                  {visible.map(({ v, j }, k) => {
                    const top = y(acc + v)
                    const bottom = y(acc)
                    acc += v
                    const isTop = k === visible.length - 1
                    const h = Math.max(0, bottom - top - (k > 0 ? GAP : 0))
                    const x = cx - barW / 2
                    return isTop
                      ? <path key={j} d={topRoundedRect(x, top, barW, h, 4)} fill={series[j]!.color} opacity={hover === null || hover === i ? 1 : 0.45} />
                      : <rect key={j} x={x} y={top} width={barW} height={h} fill={series[j]!.color} opacity={hover === null || hover === i ? 1 : 0.45} />
                  })}
                  {i % labelEvery === 0 && <text className="axis-label" x={cx} y={H - 6} textAnchor="middle">{b.label.slice(5)}</text>}
                  {/* Hit target wider and taller than the bar. */}
                  <rect x={PAD.left + slot * i} y={PAD.top} width={slot} height={plotH} fill="transparent"
                    onMouseEnter={() => setHover(i)} onFocus={() => setHover(i)} tabIndex={0} aria-label={`${b.label}: ${format(totals[i]!)} ${unitLabel}`} />
                </g>
              )
            })}
          </svg>
          {hover !== null && bars[hover] && (
            <div className="chart-tooltip" style={{ left: `${((PAD.left + slot * hover + slot / 2) / W) * 100}%`, top: 0, transform: 'translateX(-50%)' }}>
              <div style={{ fontWeight: 600, marginBottom: 4 }}>{bars[hover].label}</div>
              {series.map((s, j) => (
                <div key={s.name} className="tt-row"><span><i style={{ display: 'inline-block', width: 8, height: 8, borderRadius: 2, background: s.color, marginRight: 6 }} />{s.name}</span><span className="mono">{format(bars[hover]!.values[j] ?? 0)}</span></div>
              ))}
              <div className="tt-row" style={{ borderTop: '1px solid var(--border)', marginTop: 4, paddingTop: 4 }}><span>{t('chart.total')}</span><span className="mono">{format(totals[hover]!)}</span></div>
            </div>
          )}
        </div>
      )}
    </div>
  )
}
