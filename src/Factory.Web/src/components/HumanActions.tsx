import { useTranslation } from 'react-i18next'
import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useApi } from '../api/context'
import type { Task } from '../api/types'
import { waitingLabel } from '../domain/task'
import { errorText } from '../i18n'
import { useToast } from './toast-context'

/** Inline form for agent questions (manual tasks: answered in UI). */
export function QuestionsForm({ task }: { task: Task }) {
  const { t } = useTranslation()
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
          toast(t('human.answersSent'))
        } catch (err) {
          toast(errorText(err))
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
            placeholder={t('human.answerPlaceholder')}
          />
        </div>
      ))}
      <div className="row">
        <button className="btn primary" type="submit" disabled={!complete || busy}>{t('human.sendAnswers')}</button>
        {!complete && <span className="faint">{t('human.answerAll')}</span>}
      </div>
    </form>
  )
}

/** Plan review with approve / request changes. */
export function PlanReview({ task }: { task: Task }) {
  const { t } = useTranslation()
  const api = useApi()
  const toast = useToast()
  const plan = task.waiting?.plan
  const [comment, setComment] = useState('')
  const [busy, setBusy] = useState(false)
  if (!plan) return null

  const run = async (fn: () => Promise<void>, message: string) => {
    setBusy(true)
    try { await fn(); toast(message) } catch (err) { toast(errorText(err)) } finally { setBusy(false) }
  }

  return (
    <div className="stack">
      <div>{plan.summary}</div>
      <div>
        <div className="label">{t('human.steps')}</div>
        <ol style={{ margin: '4px 0 0', paddingLeft: 20 }}>{plan.steps.map((s) => <li key={s}>{s}</li>)}</ol>
      </div>
      <div className="row wrap">
        <span className="label">{t('human.files')}</span>
        {plan.files.map((f) => <span key={f} className="chip neutral mono">{f}</span>)}
      </div>
      {plan.risks.length > 0 && (
        <div>
          <div className="label">{t('human.risks')}</div>
          <ul style={{ margin: '4px 0 0', paddingLeft: 20 }}>{plan.risks.map((r) => <li key={r}>{r}</li>)}</ul>
        </div>
      )}
      {plan.alternative && (
        <div className="banner info">
          <div>
            <div className="banner-title">{t('human.codexAlternative')}</div>
            <div>{plan.alternative.summary}</div>
            <ul style={{ margin: '4px 0 0', paddingLeft: 20 }}>{plan.alternative.differences.map((d) => <li key={d}>{d}</li>)}</ul>
          </div>
        </div>
      )}
      <div className="field">
        <label htmlFor={`${task.id}-plan-comment`}>{t('human.changesComment')}</label>
        <textarea id={`${task.id}-plan-comment`} className="textarea" style={{ minHeight: 56 }} value={comment} onChange={(e) => setComment(e.target.value)} />
      </div>
      <div className="row">
        <button className="btn primary" disabled={busy} onClick={() => run(() => api.approvePlan(task.id), t('human.planApproved'))}>{t('human.approvePlan')}</button>
        <button className="btn" disabled={busy || !comment.trim()} onClick={() => run(() => api.requestPlanChanges(task.id, comment.trim()), t('human.changesSent'))}>{t('human.sendChanges')}</button>
      </div>
    </div>
  )
}

/** The body of a waiting task, shown both in Inbox and on the task page. */
export function WaitingPanel({ task }: { task: Task }) {
  const { t } = useTranslation()
  const w = task.waiting
  if (!w) return null
  if (w.kind === 'answers') return <QuestionsForm task={task} />
  if (w.kind === 'plan_approval') return <PlanReview task={task} />
  if (w.kind === 'stop') {
    return (
      <div className="stack">
        <div>{w.summary}</div>
        <div><Link className="btn warn" to={`/tasks/${task.id}/decision`}>{t('human.reviewStop')}</Link></div>
      </div>
    )
  }
  return <div>{waitingLabel(w.kind)}: {w.summary}</div>
}
