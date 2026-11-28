import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useNavigate, useParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import { DiffView } from '../components/DiffView'
import { usePageTitle } from '../hooks/usePageTitle'
import { useToast } from '../components/toast-context'
import { Chip, ErrorBox, Loading } from '../components/ui'
import { errorText } from '../i18n'

const SEVERITY: Record<string, string> = { high: 'high', medium: 'medium', low: 'low' }

/** STOP screen: three rounds side by side, the judge's reasoning and the human decision. */
export function DecisionPage() {
  const { t } = useTranslation()
  const { id = '' } = useParams()
  const api = useApi()
  const toast = useToast()
  const navigate = useNavigate()
  const taskQ = useQuery((a) => a.getTask(id), [id])
  const [round, setRound] = useState<number | null>(null)
  const [hint, setHint] = useState('')
  const [busy, setBusy] = useState(false)
  const task = taskQ.data
  usePageTitle(t('decision.title'), { label: id, to: `/tasks/${id}` })

  if (taskQ.error) return <main className="main"><ErrorBox error={taskQ.error} /></main>
  if (taskQ.loading && !task) return <main className="main"><Loading /></main>
  if (!task) return <main className="main"><div className="empty">{t('decision.notFound', { id })} <Link to="/inbox">{t('nav.inbox')}</Link></div></main>
  const decision = task.waiting?.kind === 'stop' ? task.waiting.decision : undefined
  if (!decision) {
    return (
      <main className="main">
        <div className="empty">{t('decision.notPending', { id: task.id })} <Link to={`/tasks/${task.id}`}>{t('decision.openTask')}</Link></div>
      </main>
    )
  }

  const run = async (action: Parameters<typeof api.resolveStop>[1], message: string) => {
    setBusy(true)
    try {
      await api.resolveStop(task.id, action)
      toast(message)
      navigate(`/tasks/${task.id}`)
    } catch (e) {
      toast(errorText(e))
    } finally {
      setBusy(false)
    }
  }

  return (
    <main className="main">
      <div className="page-head">
        <span className="st failed" aria-hidden />
        <h1><span className="mono faint">{task.id}</span> {task.title}</h1>
        <Chip tone="failed">{t('decision.needsDecision')}</Chip>
      </div>

      <div className="banner stop" style={{ marginBottom: 12 }}>
        <div>
          <div className="banner-title">{t('decision.whyStopped')}</div>
          <div>{decision.reason}</div>
        </div>
      </div>

      <div className="rounds" role="radiogroup" aria-label={t('decision.rounds')}>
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
              <strong>{t('decision.round', { n: r.round })}</strong>
              <span className="mono faint">{r.commit}</span>
              <span className="spacer mono" style={{ fontSize: 12 }}>
                <span style={{ color: 'var(--st-done)' }}>+{r.added}</span> <span style={{ color: 'var(--st-failed)' }}>−{r.removed}</span>
              </span>
            </div>
            <DiffView diff={r.diff} maxHeight={260} />
            <div className="row">
              <span className="chip codex"><span className="dot" />{t('decision.critic')}</span>
              <span className="faint">{r.critic.verdict === 'reject' ? t('decision.rejectRemarks', { count: r.critic.remarks.length }) : 'accept'}</span>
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
        <div className="card-head"><span className="chip codex"><span className="dot" />{t('decision.judge')}</span> {decision.judge.verdict === 'undecided' ? t('decision.judgeUndecided') : t('decision.judgePrefers', { n: decision.judge.preferredRound })}</div>
        <div className="card-body">{decision.judge.rationale}</div>
      </div>

      <div className="card" style={{ marginTop: 12 }}>
        <div className="card-head">{t('decision.yourDecision')}</div>
        <div className="card-body stack">
          <div className="row wrap">
            <button className="btn primary" disabled={busy || round === null} onClick={() => round !== null && run({ action: 'take_round', round }, t('decision.tookRound', { n: round }))}>
              {round === null ? t('decision.chooseRound') : t('decision.takeRound', { n: round })}
            </button>
            <span className="faint">{t('decision.takeRoundHint')}</span>
          </div>
          <div className="field">
            <label htmlFor="hint">{t('decision.hint')}</label>
            <textarea id="hint" className="textarea" style={{ minHeight: 60 }} placeholder={t('decision.hintPlaceholder')} value={hint} onChange={(e) => setHint(e.target.value)} />
          </div>
          <div className="row">
            <button className="btn" disabled={busy || !hint.trim()} onClick={() => run({ action: 'restart', hint: hint.trim() }, t('decision.restarted'))}>{t('decision.restart')}</button>
            <button className="btn danger spacer" disabled={busy} onClick={() => { if (window.confirm(t('decision.cancelConfirm', { id: task.id }))) void run({ action: 'cancel' }, t('decision.cancelled')) }}>{t('decision.cancel')}</button>
          </div>
        </div>
      </div>
    </main>
  )
}
