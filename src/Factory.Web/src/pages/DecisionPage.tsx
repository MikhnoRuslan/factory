import { useState } from 'react'
import { Link, useNavigate, useParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import { DiffView } from '../components/DiffView'
import { usePageTitle } from '../hooks/usePageTitle'
import { useToast } from '../components/toast-context'
import { Chip, ErrorBox, Loading } from '../components/ui'

const SEVERITY: Record<string, string> = { high: 'high', medium: 'medium', low: 'low' }

/** STOP screen: three rounds side by side, the judge's reasoning and the human decision. */
export function DecisionPage() {
  const { id = '' } = useParams()
  const api = useApi()
  const toast = useToast()
  const navigate = useNavigate()
  const taskQ = useQuery((a) => a.getTask(id), [id])
  const [round, setRound] = useState<number | null>(null)
  const [hint, setHint] = useState('')
  const [busy, setBusy] = useState(false)
  const task = taskQ.data
  usePageTitle('Решение по STOP', { label: id, to: `/tasks/${id}` })

  if (taskQ.error) return <main className="main"><ErrorBox error={taskQ.error} /></main>
  if (taskQ.loading && !task) return <main className="main"><Loading /></main>
  if (!task) return <main className="main"><div className="empty">Задача {id} не найдена. <Link to="/inbox">Inbox</Link></div></main>
  const decision = task.waiting?.kind === 'stop' ? task.waiting.decision : undefined
  if (!decision) {
    return (
      <main className="main">
        <div className="empty">Задача {task.id} не ждёт решения. <Link to={`/tasks/${task.id}`}>Открыть задачу</Link></div>
      </main>
    )
  }

  const run = async (action: Parameters<typeof api.resolveStop>[1], message: string) => {
    setBusy(true)
    try {
      await api.resolveStop(task.id, action)
      toast(message)
      navigate(`/tasks/${task.id}`)
    } finally {
      setBusy(false)
    }
  }

  return (
    <main className="main">
      <div className="page-head">
        <span className="st failed" aria-hidden />
        <h1><span className="mono faint">{task.id}</span> {task.title}</h1>
        <Chip tone="failed">STOP · нужно ваше решение</Chip>
      </div>

      <div className="banner stop" style={{ marginBottom: 12 }}>
        <div>
          <div className="banner-title">Почему остановлено</div>
          <div>{decision.reason}</div>
        </div>
      </div>

      <div className="rounds" role="radiogroup" aria-label="Раунды">
        {decision.rounds.map((r) => (
          <div
            key={r.round}
            className={`round${round === r.round ? ' selected' : ''}${decision.judge.preferredRound === r.round ? ' preferred' : ''}`}
            role="radio"
            aria-checked={round === r.round}
            tabIndex={0}
            onClick={() => setRound(r.round)}
            onKeyDown={(e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); setRound(r.round) } }}
          >
            <div className="row">
              <strong>Раунд {r.round}</strong>
              <span className="mono faint">{r.commit}</span>
              <span className="spacer mono" style={{ fontSize: 12 }}>
                <span style={{ color: 'var(--st-done)' }}>+{r.added}</span> <span style={{ color: 'var(--st-failed)' }}>−{r.removed}</span>
              </span>
            </div>
            <DiffView diff={r.diff} maxHeight={260} />
            <div className="row">
              <span className="chip codex"><span className="dot" />Критик</span>
              <span className="faint">{r.critic.verdict === 'reject' ? `reject · ${r.critic.remarks.length} замеч.` : 'accept'}</span>
            </div>
            <div className="stack" style={{ gap: 4 }}>
              {r.critic.remarks.map((m, i) => (
                <div key={i} className="remark">
                  <span className={`sev ${SEVERITY[m.severity]}`}>{m.severity}</span>
                  <span>{m.text}{m.file && <span className="mono faint"> · {m.file}{m.line ? `:${m.line}` : ''}</span>}</span>
                </div>
              ))}
            </div>
          </div>
        ))}
      </div>

      <div className="card" style={{ marginTop: 12 }}>
        <div className="card-head"><span className="chip codex"><span className="dot" />Судья</span> {decision.judge.verdict === 'undecided' ? 'не смог выбрать' : `предлагает раунд ${decision.judge.preferredRound}`}</div>
        <div className="card-body">{decision.judge.rationale}</div>
      </div>

      <div className="card" style={{ marginTop: 12 }}>
        <div className="card-head">Ваше решение</div>
        <div className="card-body stack">
          <div className="row wrap">
            <button className="btn primary" disabled={busy || round === null} onClick={() => round !== null && run({ action: 'take_round', round }, `Взят раунд ${round}, задача идёт в приёмку`)}>
              {round === null ? 'Выберите раунд выше' : `Взять раунд ${round}`}
            </button>
            <span className="faint">раунд уйдёт в приёмку как есть</span>
          </div>
          <div className="field">
            <label htmlFor="hint">Подсказка агенту для перезапуска</label>
            <textarea id="hint" className="textarea" style={{ minHeight: 60 }} placeholder="Например: после последней попытки отправлять сообщение в dead-letter, лимит брать из конфигурации" value={hint} onChange={(e) => setHint(e.target.value)} />
          </div>
          <div className="row">
            <button className="btn" disabled={busy || !hint.trim()} onClick={() => run({ action: 'restart', hint: hint.trim() }, 'Задача перезапущена с подсказкой')}>Перезапустить с подсказкой</button>
            <button className="btn danger spacer" disabled={busy} onClick={() => { if (window.confirm(`Отменить задачу ${task.id}?`)) void run({ action: 'cancel' }, 'Задача отменена') }}>Отменить задачу</button>
          </div>
        </div>
      </div>
    </main>
  )
}
