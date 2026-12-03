import { useTranslation } from 'react-i18next'
import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useApi } from '../api/context'
import type { PlanBody, PlanDraft, Task } from '../api/types'
import { stopText, waitingLabel } from '../domain/task'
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
          await api.answerQuestions(task.id, answers, task.waiting?.stepId)
          toast.success(t('human.answersSent'))
        } catch (err) {
          toast.error(errorText(err))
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

/** Summary, steps, files and risks of a plan: the merged one or one of the two it came from. */
function PlanBodyView({ plan }: { plan: PlanBody }) {
  const { t } = useTranslation()
  return (
    <>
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
    </>
  )
}

/** Plan review with approve / request changes; a merged plan shows the two plans it came from in tabs (T-034). */
export function PlanReview({ task }: { task: Task }) {
  const { t } = useTranslation()
  const api = useApi()
  const toast = useToast()
  const plan = task.waiting?.plan
  const [comment, setComment] = useState('')
  const [busy, setBusy] = useState(false)
  const [view, setView] = useState<'merged' | PlanDraft['author']>('merged')
  if (!plan) return null

  const run = async (fn: () => Promise<void>, message: string) => {
    setBusy(true)
    try { await fn(); toast.success(message) } catch (err) { toast.error(errorText(err)) } finally { setBusy(false) }
  }

  const drafts = plan.drafts ?? []
  const shown = view === 'merged' ? undefined : drafts.find((d) => d.author === view)

  return (
    <div className="stack">
      {drafts.length > 0 && (
        <div className="tabs" role="tablist" aria-label={t('human.plansLabel')} style={{ marginBottom: 0 }}>
          <button role="tab" aria-selected={view === 'merged'} className={`tab${view === 'merged' ? ' active' : ''}`} onClick={() => setView('merged')}>
            {t('human.mergedPlan')}
          </button>
          {drafts.map((d) => (
            <button key={d.author} role="tab" aria-selected={view === d.author} className={`tab${view === d.author ? ' active' : ''}`} onClick={() => setView(d.author)}>
              {t(`human.draft.${d.author}`)} <span className="faint mono">{d.model}</span>
            </button>
          ))}
        </div>
      )}
      {view === 'merged' ? (
        <>
          <PlanBodyView plan={plan} />
          {plan.rationale && (
            <div className="banner info">
              <div>
                <div className="banner-title">{t('human.rationale')}</div>
                <div>{plan.rationale}</div>
                {plan.sources && plan.sources.length > 0 && (
                  <ul style={{ margin: '4px 0 0', paddingLeft: 20 }}>
                    {plan.sources.map((s) => <li key={s.part}><b>{s.part}</b> — {t(`human.source.${s.from}`)}: {s.why}</li>)}
                  </ul>
                )}
              </div>
            </div>
          )}
        </>
      ) : shown?.plan ? <PlanBodyView plan={shown.plan} /> : (
        <div className="banner stop"><div>{t('human.draftFailed', { error: shown?.error ?? '—' })}</div></div>
      )}
      <div className="field">
        <label htmlFor={`${task.id}-plan-comment`}>{t('human.changesComment')}</label>
        <textarea id={`${task.id}-plan-comment`} className="textarea" style={{ minHeight: 56 }} value={comment} onChange={(e) => setComment(e.target.value)} />
      </div>
      <div className="row">
        <button className="btn primary" disabled={busy} onClick={() => run(() => api.approvePlan(task.id, task.waiting?.stepId), t('human.planApproved'))}>{t('human.approvePlan')}</button>
        <button className="btn" disabled={busy || !comment.trim()} onClick={() => run(() => api.requestPlanChanges(task.id, comment.trim(), task.waiting?.stepId), t('human.changesSent'))}>{t('human.sendChanges')}</button>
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
  if (w.kind === 'plan_approval') return <PlanReview key={task.id} task={task} />
  if (w.kind === 'stop') {
    const rounds = w.decision?.rounds.length ?? 0
    return (
      <div className="stack">
        <StopReason task={task} />
        <div><Link className="btn warn" to={`/tasks/${task.id}/decision`}>{rounds ? t('human.reviewStop', { count: rounds }) : t('human.reviewStopNoRounds')}</Link></div>
      </div>
    )
  }
  return <div>{waitingLabel(w.kind)}: {w.summary}</div>
}

/** Why a task stopped: the reason worded from its code, with the engine's message underneath where it adds something. */
export function StopReason({ task }: { task: Task }) {
  const { title, detail } = stopText(task)
  return (
    <div>
      <div>{title}</div>
      {detail && <div className="faint mono" style={{ fontSize: 12, whiteSpace: 'pre-wrap' }}>{detail}</div>}
    </div>
  )
}
