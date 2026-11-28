import { useTranslation } from 'react-i18next'
import { useEffect, useRef } from 'react'
import type { LogLine } from '../api/types'
import { formatTime } from '../domain/format'

const KIND_LABEL: Record<LogLine['kind'], string> = { tool: 'tool', message: 'agent', result: 'result', error: 'error' }

/** Live agent log. Sticks to the bottom while the user has not scrolled up. */
export function LogView({ lines }: { lines: LogLine[] }) {
  const { t } = useTranslation()
  const ref = useRef<HTMLDivElement>(null)
  const stick = useRef(true)

  useEffect(() => {
    const el = ref.current
    if (el && stick.current) el.scrollTop = el.scrollHeight
  }, [lines.length])

  if (lines.length === 0) return <div className="log"><div className="empty">{t('tasks.logEmpty')}</div></div>
  return (
    <div
      className="log"
      ref={ref}
      onScroll={(e) => {
        const el = e.currentTarget
        stick.current = el.scrollHeight - el.scrollTop - el.clientHeight < 24
      }}
      aria-live="polite"
    >
      {lines.map((l) => (
        <div key={l.id} className={`log-line ${l.kind}`}>
          <span className="t">{formatTime(l.at)}</span>
          <span className="k">{KIND_LABEL[l.kind]}</span>
          <span className="x">{l.text}</span>
        </div>
      ))}
    </div>
  )
}
