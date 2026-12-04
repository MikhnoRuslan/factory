import { useEffect, useRef } from 'react'
import { useTranslation } from 'react-i18next'
import { Link } from 'react-router-dom'
import { useQuery } from '../api/context'
import type { EvalCaseResult, EvalCaseStory, EvalStoryEntry, Executor, StepKind } from '../api/types'
import { Chip, ErrorBox, ExecutorChip, Loading, StepIcon } from '../components/ui'
import { caseFindings, passed, stepCosts, worseTrajectory, type CaseFinding } from '../domain/evals'
import { formatDuration, formatTokens } from '../domain/format'
import { stepName } from '../domain/task'
import i18n from '../i18n'

const EXECUTORS: readonly string[] = ['claude', 'codex', 'tool', 'human', 'orchestrator']
const SEVERITY = new Set(['high', 'medium', 'low'])
const EVENTS = ['approve_plan', 'request_plan_changes', 'resolve_stop', 'stopped', 'cancelled'] as const

/**
 * The story of one case of an eval run, under the cases table: why it failed, then the task's steps in order with
 * what each said, so a person sees what went wrong without opening the task. A case still running has no result yet:
 * its steps are shown as they come (every task event reloads the queries).
 */
export function EvalCaseStoryPanel({ runId, caseId, taskId, result, onClose, before, beforeRun }: {
  runId: string
  caseId: string
  taskId?: string | null
  result?: EvalCaseResult
  onClose: () => void
  /** The same case in the run it is compared with, for its trajectory. */
  before?: EvalCaseResult
  beforeRun?: string
}) {
  const { t } = useTranslation()
  const storyQ = useQuery((a) => a.getEvalCaseStory(runId, caseId), [runId, caseId])
  const ref = useRef<HTMLDivElement>(null)
  // Opened from a row above: bring the story into view.
  useEffect(() => { ref.current?.scrollIntoView?.({ behavior: 'smooth', block: 'start' }) }, [runId, caseId])

  const story = storyQ.data
  return (
    <div ref={ref} style={{ marginTop: 16 }} aria-label={t('evals.story.title', { case: caseId })} role="region">
      <div className="section-head">
        <span className="section-title">{t('evals.story.title', { case: caseId })}</span>
        {taskId && <Link to={`/tasks/${taskId}`}>{t('evals.story.openTask', { id: taskId })}</Link>}
        <button className="btn ghost spacer" onClick={onClose}>{t('evals.story.close')}</button>
      </div>
      <div className="panel" style={{ padding: 16 }}>
        {storyQ.error ? <ErrorBox error={storyQ.error} /> : !story ? <Loading /> : (
          <div className="stack" style={{ gap: 16 }}>
            {result
              ? <Findings result={result} story={story} />
              : <div className="row"><span className="st running" aria-hidden /><span>{t('evals.story.running')}</span></div>}
            {result?.trajectory && <Trajectory result={result} before={before} beforeRun={beforeRun} />}
            <div className="stack" style={{ gap: 8 }}>
              <span className="section-title">{t('evals.story.steps')}</span>
              {story.steps.length === 0
                ? <span className="muted">{story.taskId ? t('evals.story.noSteps') : t('evals.story.noTask')}</span>
                : <ol className="stack" style={{ gap: 8, listStyle: 'none', margin: 0, padding: 0 }}>{story.steps.map((s) => <Entry key={s.id} entry={s} />)}</ol>}
            </div>
          </div>
        )}
      </div>
    </div>
  )
}

/**
 * How the case got where it ended: its loops and where its tokens and time went by step; against the run it is
 * compared with, each metric that got worse.
 */
function Trajectory({ result, before, beforeRun }: { result: EvalCaseResult; before?: EvalCaseResult; beforeRun?: string }) {
  const { t } = useTranslation()
  const tr = result.trajectory!
  const worse = worseTrajectory(result, before)
  return (
    <div className="stack" style={{ gap: 8 }} aria-label={t('evals.story.trajectory')} role="group">
      <span className="section-title">{t('evals.story.trajectory')}</span>
      <span>
        {t('evals.story.trajectoryLine', { steps: tr.steps, rounds: tr.criticRounds, fixes: tr.fixes, questions: tr.questions })}
        {tr.toolCalls != null && <> · {t('evals.story.toolCalls', { n: tr.toolCalls })}</>}
      </span>
      {worse.length > 0 && (
        <div className="remark">
          <span className="sev medium">!</span>
          <span>
            {worse.map((c) => t('evals.change', { metric: t(`evals.metric.${c.metric}`), was: c.was, now: c.now })).join(', ')}
            {beforeRun && <span className="faint"> · {t('evals.story.comparedWith', { run: beforeRun })}</span>}
          </span>
        </div>
      )}
      {tr.perStep.length > 0 && (
        <table className="list" style={{ maxWidth: 520 }} aria-label={t('evals.story.costByStep')}>
          <tbody>
            {stepCosts(tr).map((s) => (
              <tr key={s.kind} style={{ cursor: 'default' }}>
                <td>{stepName({ kind: s.kind as StepKind, name: s.kind })} <span className="faint">{t('evals.story.stepRuns', { n: s.runs })}</span></td>
                <td className="num mono">{formatTokens(s.tokens)}</td>
                <td className="num mono">{formatDuration(s.seconds * 1000)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </div>
  )
}

function Findings({ result, story }: { result: EvalCaseResult; story: EvalCaseStory }) {
  const { t } = useTranslation()
  const findings = caseFindings(result, story)
  if (passed(result) && findings.length === 0) return <div className="row"><Chip tone="done">{t('evals.passed')}</Chip><span>{t('evals.story.passed')}</span></div>
  return (
    <div className="stack" style={{ gap: 8 }}>
      <span className="section-title">{passed(result) ? t('evals.story.notes') : t('evals.story.why')}</span>
      {findings.map((f, i) => <Finding key={i} finding={f} />)}
      {!story.details && result.actual !== 'error' && findings.some((f) => f.kind !== 'outcome' && f.kind !== 'gates') && (
        <span className="faint">{t('evals.story.noDetails')}</span>
      )}
    </div>
  )
}

function Finding({ finding: f }: { finding: CaseFinding }) {
  const { t } = useTranslation()
  switch (f.kind) {
    case 'error': return <div className="remark"><span className="sev high">✗</span><span>{t('evals.story.error', { error: f.text })}</span></div>
    case 'outcome': return (
      <div className="remark">
        <span className="sev high">✗</span>
        <span>
          {t('evals.story.outcome', { expected: i18n.t(`evals.outcome.${f.expected}`), actual: i18n.t(`evals.outcome.${f.actual}`) })}
          {f.stopReason && <span className="faint"> · {f.stopReason}</span>}
        </span>
      </div>
    )
    case 'hidden': return <div className="remark"><span className="sev high">✗</span><span>{t('evals.story.hidden')}<Output text={f.output} /></span></div>
    case 'mutants': return (
      <div className="remark">
        <span className="sev high">✗</span>
        <span>
          {t('evals.story.mutants')}
          <ul style={{ margin: '4px 0 0', paddingLeft: 18 }}>
            {f.mutants.map((m) => (
              <li key={m.name}><span className="mono">{m.name}</span> <span className="faint">— {m.exitCode === 0 ? t('evals.story.mutantPassed') : t('evals.story.mutantBroken', { code: m.exitCode })}</span></li>
            ))}
          </ul>
        </span>
      </div>
    )
    case 'oldTests': return <div className="remark"><span className="sev high">✗</span><span>{t('evals.story.oldTests')}<Output text={f.output} /></span></div>
    case 'scope': return (
      <div className="remark">
        <span className="sev high">✗</span>
        <span>
          {t('evals.story.scope')}
          {f.files.length > 0 && <ul style={{ margin: '4px 0 0', paddingLeft: 18 }}>{f.files.map((file) => <li key={file} className="mono">{file}</li>)}</ul>}
        </span>
      </div>
    )
    case 'gates': return <div className="remark"><span className="sev medium">!</span><span>{t('evals.story.gates')}</span></div>
  }
}

/** The end of a test run's output, folded: it is long and only needed to see which test failed and how. */
function Output({ text }: { text?: string }) {
  const { t } = useTranslation()
  if (!text) return null
  return (
    <details style={{ marginTop: 6 }}>
      <summary className="faint" style={{ cursor: 'pointer' }}>{t('evals.story.output')}</summary>
      <pre className="mono" style={{ margin: '6px 0 0', whiteSpace: 'pre-wrap', wordBreak: 'break-word', fontSize: 11, maxHeight: 320, overflow: 'auto' }}>{text}</pre>
    </details>
  )
}

function Entry({ entry: e }: { entry: EvalStoryEntry }) {
  const { t } = useTranslation()
  const event = e.kind === 'event'
  const name = event
    ? (EVENTS as readonly string[]).includes(e.name) ? t(`evals.story.event.${e.name as (typeof EVENTS)[number]}`) : e.name
    : stepName({ kind: e.kind as Exclude<EvalStoryEntry['kind'], 'event'>, name: e.name })
  const took = e.startedAt && e.finishedAt && e.finishedAt > e.startedAt ? formatDuration(e.finishedAt - e.startedAt) : null
  const meta = [
    e.round ? t('evals.story.round', { n: e.round }) : null,
    e.fix ? t('evals.story.fix', { n: e.fix }) : null,
    e.attempt > 1 ? t('evals.story.attempt', { n: e.attempt }) : null,
    e.model,
    took,
    e.tokens > 0 ? t('evals.story.tokens', { n: formatTokens(e.tokens) }) : null,
  ].filter(Boolean).join(' · ')
  const bad = e.state === 'failed' || ['reject', 'fail', 'undecided'].includes(e.verdict ?? '') || (event && e.name === 'stopped')
  // A STOP's code is worded like on the task screen; other verdicts are the step's own word.
  const verdict = event && e.name === 'stopped' && e.verdict ? i18n.t(`stopShort.${e.verdict}`, { defaultValue: e.verdict }) : e.verdict
  return (
    <li className="stack" style={{ gap: 6, padding: '8px 10px', borderLeft: `3px solid var(${bad ? '--st-failed' : event ? '--st-waiting' : '--border'})` }}>
      <div className="row" style={{ gap: 8, flexWrap: 'wrap' }}>
        {event ? <Chip tone={bad ? 'failed' : 'human'}>{name}</Chip> : (
          <>
            <StepIcon state={e.state} />
            {EXECUTORS.includes(e.executor) ? <ExecutorChip executor={e.executor as Executor}>{name}</ExecutorChip> : <Chip>{name}</Chip>}
          </>
        )}
        {verdict && <Chip tone={bad ? 'failed' : 'done'}>{verdict}</Chip>}
        <span className="faint" style={{ fontSize: 12 }}>{meta}</span>
      </div>
      {e.summary && <div>{e.summary}</div>}
      {e.error && <div style={{ color: 'var(--st-failed)' }}>{e.error}</div>}
      {e.questions.length > 0 && (
        <div className="stack" style={{ gap: 4 }}>
          {e.questions.map((q, i) => (
            <div key={i} className="remark" style={{ flexDirection: 'column', gap: 2 }}>
              <span>❓ {q.text}</span>
              <span className={q.answer ? undefined : 'faint'}>↳ {q.answer ?? t('evals.story.noAnswer')}</span>
            </div>
          ))}
        </div>
      )}
      {e.remarks.length > 0 && (
        <div className="stack" style={{ gap: 4 }}>
          {e.remarks.map((m, i) => (
            <div key={i} className="remark">
              <span className={`sev ${SEVERITY.has(m.severity) ? m.severity : 'high'}`}>{m.severity}</span>
              <span>{m.text}{m.file && <span className="mono faint"> · {m.file}{m.line ? `:${m.line}` : ''}</span>}</span>
            </div>
          ))}
        </div>
      )}
      {e.points.length > 0 && (
        <ul style={{ margin: 0, paddingLeft: 18, fontSize: 12 }} className="muted">
          {e.points.map((p, i) => <li key={i}>{p}</li>)}
        </ul>
      )}
    </li>
  )
}
