import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useApi } from '../api/context'
import type { Task } from '../api/types'
import { WAITING_LABEL } from '../domain/task'
import { useToast } from './toast-context'

/** Inline form for agent questions (manual tasks: answered in UI). */
export function QuestionsForm({ task }: { task: Task }) {
  const api = useApi()
  const toast = useToast()
  const questions = task.waiting?.questions ?? []
  const [answers, setAnswers] = useState<Record<string, string>>({})
  const [busy, setBusy] = useState(false)
  const complete = questions.every((q) => (answers[q.id] ?? '').trim().length > 0)

  return (
    <form
      className="stack"
      onSubmit={async (e) => {
        e.preventDefault()
        if (!complete) return
        setBusy(true)
        try {
          await api.answerQuestions(task.id, answers)
          toast('Ответы отправлены, агент продолжает')
        } finally {
          setBusy(false)
        }
      }}
    >
      {questions.map((q, i) => (
        <div className="field" key={q.id}>
          <label htmlFor={`${task.id}-${q.id}`}>{i + 1}. {q.text}</label>
          <textarea
            id={`${task.id}-${q.id}`}
            className="textarea"
            style={{ minHeight: 60 }}
            value={answers[q.id] ?? ''}
            onChange={(e) => setAnswers((a) => ({ ...a, [q.id]: e.target.value }))}
            placeholder="Ваш ответ"
          />
        </div>
      ))}
      <div className="row">
        <button className="btn primary" type="submit" disabled={!complete || busy}>Отправить ответы</button>
        {!complete && <span className="faint">Ответьте на все вопросы</span>}
      </div>
    </form>
  )
}

/** Plan review with approve / request changes. */
export function PlanReview({ task }: { task: Task }) {
  const api = useApi()
  const toast = useToast()
  const plan = task.waiting?.plan
  const [comment, setComment] = useState('')
  const [busy, setBusy] = useState(false)
  if (!plan) return null

  const run = async (fn: () => Promise<void>, message: string) => {
    setBusy(true)
    try { await fn(); toast(message) } finally { setBusy(false) }
  }

  return (
    <div className="stack">
      <div>{plan.summary}</div>
      <div>
        <div className="label">Шаги</div>
        <ol style={{ margin: '4px 0 0', paddingLeft: 20 }}>{plan.steps.map((s) => <li key={s}>{s}</li>)}</ol>
      </div>
      <div className="row wrap">
        <span className="label">Файлы:</span>
        {plan.files.map((f) => <span key={f} className="chip neutral mono">{f}</span>)}
      </div>
      {plan.risks.length > 0 && (
        <div>
          <div className="label">Риски</div>
          <ul style={{ margin: '4px 0 0', paddingLeft: 20 }}>{plan.risks.map((r) => <li key={r}>{r}</li>)}</ul>
        </div>
      )}
      {plan.alternative && (
        <div className="banner info">
          <div>
            <div className="banner-title">Альтернатива от Codex</div>
            <div>{plan.alternative.summary}</div>
            <ul style={{ margin: '4px 0 0', paddingLeft: 20 }}>{plan.alternative.differences.map((d) => <li key={d}>{d}</li>)}</ul>
          </div>
        </div>
      )}
      <div className="field">
        <label htmlFor={`${task.id}-plan-comment`}>Комментарий к правкам (если план нужно переделать)</label>
        <textarea id={`${task.id}-plan-comment`} className="textarea" style={{ minHeight: 56 }} value={comment} onChange={(e) => setComment(e.target.value)} />
      </div>
      <div className="row">
        <button className="btn primary" disabled={busy} onClick={() => run(() => api.approvePlan(task.id), 'План утверждён, начинается реализация')}>Утвердить план</button>
        <button className="btn" disabled={busy || !comment.trim()} onClick={() => run(() => api.requestPlanChanges(task.id, comment.trim()), 'Правки отправлены, агент переделывает план')}>Отправить правки</button>
      </div>
    </div>
  )
}

/** The body of a waiting task, shown both in Inbox and on the task page. */
export function WaitingPanel({ task }: { task: Task }) {
  const w = task.waiting
  if (!w) return null
  if (w.kind === 'answers') return <QuestionsForm task={task} />
  if (w.kind === 'plan_approval') return <PlanReview task={task} />
  if (w.kind === 'stop') {
    return (
      <div className="stack">
        <div>{w.summary}</div>
        <div><Link className="btn warn" to={`/tasks/${task.id}/decision`}>Разобрать: 3 раунда рядом</Link></div>
      </div>
    )
  }
  return <div>{WAITING_LABEL[w.kind]}: {w.summary}</div>
}
