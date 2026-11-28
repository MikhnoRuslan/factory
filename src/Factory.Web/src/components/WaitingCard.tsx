import { useNavigate } from 'react-router-dom'
import type { Project, Task } from '../api/types'
import { formatAgo } from '../domain/format'
import { WAITING_ACTION, WAITING_LABEL, waitingLink } from '../domain/task'
import { useNow } from '../hooks/useNow'

export function WaitingCard({ task, project }: { task: Task; project?: Project }) {
  const navigate = useNavigate()
  const now = useNow(30_000)
  const w = task.waiting
  if (!w) return null
  const stop = w.kind === 'stop'
  const kind = w.kind === 'answers' && w.questions ? `${WAITING_LABEL[w.kind]} · ${w.questions.length}` : WAITING_LABEL[w.kind]
  return (
    <div className={`wcard${stop ? ' stop' : ''}`}>
      <div className="wcard-head">
        <span className={`st ${stop ? 'failed' : 'waiting'}`} aria-hidden />
        <span className="wcard-kind">{stop ? 'STOP · судья' : kind}</span>
        <span className="wcard-age">{formatAgo(w.since, now)}</span>
      </div>
      <div className="wcard-title"><span className="mono faint">{task.id}</span> {task.title}</div>
      <div className="wcard-reason">{w.summary}</div>
      <div className="wcard-foot">
        <span className="meta">{project?.name ?? task.projectId}{task.source === 'manual' ? ' · ручная' : ''}</span>
        {w.kind === 'pr_review' && task.prUrl
          ? <a className="btn" href={task.prUrl} target="_blank" rel="noreferrer">{WAITING_ACTION[w.kind]}</a>
          : <button className="btn" onClick={() => navigate(waitingLink(task))}>{WAITING_ACTION[w.kind]}</button>}
      </div>
    </div>
  )
}
