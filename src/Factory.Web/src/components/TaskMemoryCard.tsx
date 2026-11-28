import { useTranslation } from 'react-i18next'
import { Link } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { MemoryFact, Task } from '../api/types'
import { factLink, factTypeLabel } from '../domain/memory'
import { Hint, TipRow } from './Tooltip'

/** Receipt of a task (ADR-0018): facts its steps were given, which of them were cited, what it learned and dropped. */
export function TaskMemoryCard({ task }: { task: Task }) {
  const { t } = useTranslation()
  const memoryQ = useQuery((a) => a.getTaskMemory(task.id), [task.id])
  const memory = memoryQ.data
  if (!memory || (memory.given.length === 0 && memory.learned.length === 0 && memory.dropped.length === 0)) return null
  return (
    <div className="card">
      <div className="card-head"><Hint text={t('memory.task.hint')}><span>{t('memory.task.title')}</span></Hint></div>
      <div className="card-body stack" style={{ gap: 10 }}>
        <Section title={`${t('memory.task.given')} · ${memory.given.length}`} facts={memory.given} cited={memory.cited} projectId={task.projectId} />
        <Section title={`${t('memory.task.learned')} · ${memory.learned.length}`} facts={memory.learned} projectId={task.projectId} showStatus />
        {memory.dropped.length > 0 && (
          // Guesses are not facts: listed so the receipt is complete, never stored as memory.
          <div>
            <div className="label" style={{ marginBottom: 4 }}>{t('memory.task.dropped', { count: memory.dropped.length })}</div>
            <ul className="memory-dropped">{memory.dropped.map((d, i) => <li key={i}>{d}</li>)}</ul>
          </div>
        )}
      </div>
    </div>
  )
}

function Section({ title, facts, cited = [], projectId, showStatus = false }: {
  title: string
  facts: MemoryFact[]
  cited?: string[]
  projectId: string
  showStatus?: boolean
}) {
  const { t } = useTranslation()
  return (
    <div>
      <div className="label" style={{ marginBottom: 4 }}>{title}</div>
      {facts.length === 0 && <div className="faint">{t('memory.task.none')}</div>}
      <div className="memory-mini" role="list">
        {facts.map((f) => (
          // The row explains itself with the fact text, like step rows do.
          <TipRow key={f.id} text={f.text} className="memory-mini-row" role="listitem">
            <Link to={factLink(projectId, f)} className="mono">{f.id}</Link>
            <span className="memory-mini-text">{factTypeLabel(f.type)} · {f.area}</span>
            {cited.includes(f.id) && <span className="chip done">{t('memory.task.cited')}</span>}
            {showStatus && <span className={`chip ${f.status === 'active' ? 'done' : f.status === 'conflict' ? 'human' : 'neutral'}`}>{t(`memory.status.${f.status}`)}</span>}
          </TipRow>
        ))}
      </div>
    </div>
  )
}
