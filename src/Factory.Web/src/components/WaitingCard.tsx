import { useTranslation } from 'react-i18next'
import { useNavigate } from 'react-router-dom'
import type { Project, Task } from '../api/types'
import { formatAgo } from '../domain/format'
import { stopLabel, stopText, waitingAction, waitingLabel, waitingLink, taskKey } from '../domain/task'
import { useNow } from '../hooks/useNow'

export function WaitingCard({ task, project }: { task: Task; project?: Project }) {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const now = useNow(30_000)
  const w = task.waiting
  if (!w) return null
  const stop = w.kind === 'stop'
  const kind = w.kind === 'answers' && w.questions ? `${waitingLabel(w.kind)} · ${w.questions.length}` : waitingLabel(w.kind)
  return (
    <div className={`wcard${stop ? ' stop' : ''}`}>
      <div className="wcard-head">
        <span className={`st ${stop ? 'failed' : 'waiting'}`} aria-hidden />
        <span className="wcard-kind">{stop ? stopLabel(task) : kind}</span>
        <span className="wcard-age">{formatAgo(w.since, now)}</span>
      </div>
      <div className="wcard-title"><span className="mono faint">{taskKey(task)}</span> {task.title}</div>
      <div className="wcard-reason">{stop ? stopText(task).title : w.summary}</div>
      <div className="wcard-foot">
        <span className="meta">{project?.name ?? task.projectId}{task.source === 'manual' ? t('inbox.manualSuffix') : ''}</span>
        {w.kind === 'pr_review' && task.prUrl
          ? <a className="btn" href={task.prUrl} target="_blank" rel="noreferrer">{waitingAction(w.kind)}</a>
          : <button className="btn" onClick={() => navigate(waitingLink(task))}>{waitingAction(w.kind)}</button>}
      </div>
    </div>
  )
}
