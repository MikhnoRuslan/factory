import { useEffect, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useNavigate, useParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import { DiffView } from '../components/DiffView'
import { StopReason } from '../components/HumanActions'
import { usePageTitle } from '../hooks/usePageTitle'
import { useToast } from '../components/toast-context'
import { Chip, ErrorBox, Loading } from '../components/ui'
import { CloseIcon, ExpandIcon } from '../components/icons'
import type { RoundSummary } from '../api/types'
import { errorText } from '../i18n'
import { taskKey } from '../domain/task'

const SEVERITY: Record<string, string> = { high: 'high', medium: 'medium', low: 'low' }

/** The API keeps at most this much of the reason for a taken round. */
const REASON_MAX = 300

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
  const [reason, setReason] = useState('')
  const [busy, setBusy] = useState(false)
  const [expanded, setExpanded] = useState<number | null>(null)
  const task = taskQ.data
  usePageTitle(t('decision.title'), { label: task ? taskKey(task) : id, to: `/tasks/${id}` })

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
      toast.success(message)
      navigate(`/tasks/${task.id}`)
    } catch (e) {
      toast.error(errorText(e))
    } finally {
      setBusy(false)
    }
  }

  return (
    <main className="main">
      <div className="page-head">
        <span className="st failed" aria-hidden />
        <h1><span className="mono faint">{taskKey(task)}</span> {task.title}</h1>
        <Chip tone="failed">{t('decision.needsDecision')}</Chip>
      </div>

      <div className="banner stop" style={{ marginBottom: 12 }}>
        <div>
          <div className="banner-title">{t('decision.whyStopped')}</div>
          <StopReason task={task} />
        </div>
      </div>

      <div className="rounds" role="radiogroup" aria-label={t('decision.rounds')}>
        {decision.rounds.map((r) => (
          // The expand button sits next to the radio, not inside it: a control nested in role="radio" is not
          // announced by every screen reader, and clicking it must not choose the round.
          <div key={r.round} className="round-wrap">
            <div
              className={`round${round === r.round ? ' selected' : ''}${decision.judge.preferredRound === r.round ? ' preferred' : ''}`}
              role="radio"
              aria-checked={round === r.round}
              tabIndex={0}
              onClick={() => setRound(r.round)}
              onKeyDown={(e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); setRound(r.round) } }}
            >
              <RoundHead round={r} />
              <RoundBody round={r} maxHeight={260} />
            </div>
            <button type="button" className="btn ghost icon-btn round-expand" aria-label={t('decision.fullScreen', { n: r.round })}
              onClick={() => setExpanded(r.round)}><ExpandIcon /></button>
          </div>
        ))}
      </div>

      {expanded !== null && (
        <RoundDialog
          round={decision.rounds.find((r) => r.round === expanded)!}
          selected={round === expanded}
          onChoose={() => setRound(expanded)}
          onClose={() => setExpanded(null)}
        />
      )}

      <div className="card" style={{ marginTop: 12 }}>
        <div className="card-head"><span className="chip codex"><span className="dot" />{t('decision.judge')}</span> {decision.judge.verdict === 'undecided' ? t('decision.judgeUndecided') : t('decision.judgePrefers', { n: decision.judge.preferredRound })}</div>
        <div className="card-body">{decision.judge.rationale}</div>
      </div>

      <div className="card" style={{ marginTop: 12 }}>
        <div className="card-head">{t('decision.yourDecision')}</div>
        <div className="card-body stack">
          <div className="row wrap">
            <button className="btn primary" disabled={busy || round === null} onClick={() => round !== null && run({ action: 'take_round', round, ...(reason.trim() ? { reason: reason.trim() } : {}) }, t('decision.tookRound', { n: round }))}>
              {round === null ? t('decision.chooseRound') : t('decision.takeRound', { n: round })}
            </button>
            <span className="faint">{t('decision.takeRoundHint')}</span>
          </div>
          <div className="field">
            <label htmlFor="reason">{t('decision.reason')}</label>
            <input id="reason" className="input" maxLength={REASON_MAX} placeholder={t('decision.reasonPlaceholder')} value={reason} onChange={(e) => setReason(e.target.value)} />
          </div>
          <div className="field">
            <label htmlFor="hint">{t('decision.hint')}</label>
            <textarea id="hint" className="textarea" style={{ minHeight: 60 }} placeholder={t('decision.hintPlaceholder')} value={hint} onChange={(e) => setHint(e.target.value)} />
          </div>
          <div className="row">
            <button className="btn" disabled={busy || !hint.trim()} onClick={() => run({ action: 'restart', hint: hint.trim() }, t('decision.restarted'))}>{t('decision.restart')}</button>
            <button className="btn danger spacer" disabled={busy} onClick={() => { if (window.confirm(t('decision.cancelConfirm', { id: taskKey(task) }))) void run({ action: 'cancel' }, t('decision.cancelled')) }}>{t('decision.cancel')}</button>
          </div>
        </div>
      </div>
    </main>
  )
}

function RoundHead({ round: r, children }: { round: RoundSummary; children?: React.ReactNode }) {
  const { t } = useTranslation()
  return (
    <div className="row">
      <strong>{t('decision.round', { n: r.round })}</strong>
      <span className="mono faint">{r.commit.slice(0, 8)}</span>
      <span className="spacer mono" style={{ fontSize: 12 }}>
        <span style={{ color: 'var(--st-done)' }}>+{r.added}</span> <span style={{ color: 'var(--st-failed)' }}>−{r.removed}</span>
      </span>
      {children}
    </div>
  )
}

function RoundBody({ round: r, maxHeight }: { round: RoundSummary; maxHeight?: number }) {
  const { t } = useTranslation()
  return (
    <>
      <DiffView diff={r.diff} maxHeight={maxHeight} />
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
    </>
  )
}

/** One round over the whole screen: a native modal dialog (focus trap, Escape, backdrop) with the full diff. */
function RoundDialog({ round: r, selected, onChoose, onClose }: { round: RoundSummary; selected: boolean; onChoose: () => void; onClose: () => void }) {
  const { t } = useTranslation()
  const ref = useRef<HTMLDialogElement>(null)
  // No close() in a cleanup: React's dev double-run would fire onClose and unmount the dialog at once;
  // removing the element closes it anyway.
  useEffect(() => {
    const dialog = ref.current
    if (dialog && !dialog.open) dialog.showModal()
  }, [])
  // Every way out goes through the native close(), which returns focus to the button that opened the dialog;
  // the dialog's close event then unmounts it.
  const close = () => ref.current?.close()
  return (
    <dialog
      ref={ref}
      className="round-dialog"
      aria-label={t('decision.round', { n: r.round })}
      onClose={onClose}
      // A click on the backdrop lands on the dialog element itself.
      onClick={(e) => { if (e.target === e.currentTarget) close() }}
    >
      <div className="round-dialog-inner">
        <RoundHead round={r}>
          <button type="button" className="btn primary sm" disabled={selected} onClick={() => { onChoose(); close() }}>
            {selected ? t('decision.chosen', { n: r.round }) : t('decision.chooseThis', { n: r.round })}
          </button>
          <button type="button" className="btn ghost icon-btn" aria-label={t('decision.close')} onClick={close}><CloseIcon /></button>
        </RoundHead>
        <RoundBody round={r} />
      </div>
    </dialog>
  )
}
