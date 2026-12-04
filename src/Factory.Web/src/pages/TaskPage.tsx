import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import { useTaskLogs } from '../hooks/useTaskLogs'
import type { AcceptanceReport, GateKind, RiskLevel, Task, TaskRisk } from '../api/types'
import { StopReason, WaitingPanel } from '../components/HumanActions'
import { usePageTitle } from '../hooks/usePageTitle'
import { LogView } from '../components/LogView'
import { useToast } from '../components/toast-context'
import { Chip, ErrorBox, ExecutorChip, Loading, StatusIcon, StepIcon } from '../components/ui'
import { formatAgoPhrase, formatDuration, formatTokens } from '../domain/format'
import { statusLabel, stepDetail, waitingLabel, isFinished, tokensBy, totalTokens, stepName, stepDescription, taskKey } from '../domain/task'
import { Hint, TipRow } from '../components/Tooltip'
import i18n, { errorText } from '../i18n'
import { useNow } from '../hooks/useNow'
import { TaskMemoryCard } from '../components/TaskMemoryCard'

export function TaskPage() {
  const { t } = useTranslation()
  const { id = '' } = useParams()
  const api = useApi()
  const toast = useToast()
  const taskQ = useQuery((a) => a.getTask(id), [id])
  const logsQ = useTaskLogs(id)
  const accQ = useQuery((a) => a.getAcceptance(id), [id])
  const projectsQ = useQuery((a) => a.listProjects())
  const profileQ = useQuery((a) => (taskQ.data ? a.getProfile(taskQ.data.projectId) : Promise.resolve(undefined)), [taskQ.data?.projectId])
  const [selectedStep, setSelectedStep] = useState<string | null>(null)
  const now = useNow()
  const task = taskQ.data
  usePageTitle(task ? `${taskKey(task)} · ${task.title}` : id, { label: t('task.crumb'), to: '/tasks' })

  if (taskQ.error) return <main className="main"><ErrorBox error={taskQ.error} /></main>
  if (taskQ.loading && !task) return <main className="main"><Loading /></main>
  if (!task) return <main className="main"><div className="empty">{t('task.notFound', { id })} <Link to="/tasks">{t('task.allTasks')}</Link></div></main>

  const project = projectsQ.data?.find((p) => p.id === task.projectId)
  const limits = profileQ.data?.thresholds
  const logs = (logsQ.data ?? []).filter((l) => !selectedStep || l.stepId === selectedStep)
  const act = async (fn: () => Promise<void>, message: string) => {
    try { await fn(); toast.success(message) } catch (e) { toast.error(errorText(e)) }
  }

  return (
    <main className="main">
      <div className="page-head">
        <StatusIcon status={task.status} />
        <h1><span className="mono faint">{taskKey(task)}</span> {task.title}</h1>
        <Chip tone={task.status === 'done' ? 'done' : task.status === 'cancelled' ? 'failed' : task.status === 'waiting_human' ? 'human' : 'neutral'}>{statusLabel(task.status)}</Chip>
        <div className="actions">
          {(task.status === 'running' || task.status === 'queued') && <button className="btn" onClick={() => act(() => api.pauseTask(task.id), t('task.paused'))}>{t('task.pause')}</button>}
          {task.status === 'paused' && <button className="btn" onClick={() => act(() => api.resumeTask(task.id), t('task.resumed'))}>{t('task.resume')}</button>}
          {!isFinished(task) && (
            <button className="btn danger" onClick={() => { if (window.confirm(t('task.cancelConfirm', { id: taskKey(task) }))) void act(() => api.cancelTask(task.id), t('task.cancelled')) }}>{t('task.cancel')}</button>
          )}
          {task.prUrl && <a className="btn primary" href={task.prUrl}>{t('task.openPr')}</a>}
        </div>
      </div>

      {task.waiting && (
        <div className={`banner ${task.waiting.kind === 'stop' ? 'stop' : 'waiting'}`} style={{ marginBottom: 16 }}>
          <div className="grow">
            <div className="banner-title" style={{ marginBottom: 8 }}>{t('task.waitingForYou', { kind: waitingLabel(task.waiting.kind) })}</div>
            <WaitingPanel key={`${task.id}-${task.waiting.since}`} task={task} />
          </div>
        </div>
      )}
      {(task.stopReason || task.stopCode) && task.waiting?.kind !== 'stop' && <div className="banner stop" style={{ marginBottom: 16 }}><StopReason task={task} /></div>}

      <div className="task-layout">
        <div className="stack">
          <div className="card">
            <div className="card-head">{t('task.steps')} <span className="spacer faint">{t('task.stepsHint')}</span></div>
            <div className="card-body timeline" style={{ padding: 6 }}>
              {task.steps.length === 0 && <div className="empty">{task.queueReason ? t('task.notStartedReason', { reason: queueReasonText(task.queueReason) }) : t('task.notStarted')}</div>}
              {task.steps.map((s) => {
                const duration = s.startedAt ? (s.finishedAt ?? (s.state === 'running' ? now : s.startedAt)) - s.startedAt : 0
                return (
                  <TipRow
                    key={s.id}
                    text={stepDescription(s)}
                    className={`tl-item${selectedStep === s.id ? ' selected' : ''}`}
                    role="button"
                    tabIndex={0}
                    onClick={() => setSelectedStep((cur) => (cur === s.id ? null : s.id))}
                    onKeyDown={(e) => { if (e.key === 'Enter') setSelectedStep((cur) => (cur === s.id ? null : s.id)) }}
                  >
                    <StepIcon state={s.state} />
                    <div className="tl-name">
                      <ExecutorChip executor={s.executor}>{stepName(s)}</ExecutorChip>
                      {(s.round || s.fix) && <span className="faint">{stepDetail(s)}</span>}
                      {s.verdict && <span className="tl-verdict">{s.verdict}</span>}
                    </div>
                    <div className="tl-meta">
                      {s.filesVersion !== undefined && <span className="mono faint">{t('task.filesVersion', { n: s.filesVersion })}</span>}
                      {s.model && <span className="mono">{s.model}</span>}
                      <span className="mono">{duration > 0 ? formatDuration(duration) : '—'}</span>
                      <span className="mono" style={{ minWidth: 48, textAlign: 'right' }}>{s.tokens > 0 ? formatTokens(s.tokens) : '—'}</span>
                    </div>
                  </TipRow>
                )
              })}
            </div>
          </div>

          <div className="card">
            <div className="card-head">
              {t('task.log')} {selectedStep && <span className="chip neutral">{t('task.selectedStepOnly')}</span>}
              {selectedStep && <button className="btn ghost spacer" onClick={() => setSelectedStep(null)}>{t('task.showAll')}</button>}
            </div>
            <div className="card-body"><LogView lines={logs} /></div>
          </div>

          {accQ.data && <AcceptanceCard report={accQ.data} />}
        </div>

        <div className="stack">
          <div className="card">
            <div className="card-head">{t('task.summary')}</div>
            <div className="card-body stack" style={{ gap: 8 }}>
              <Row label={t('task.project')}>{project ? <Link to={`/projects/${project.id}`}>{project.name}</Link> : task.projectId}</Row>
              <Row label={t('task.source')}>{t(`source.${task.source}`)}</Row>
              {task.branch && <Row label={t('task.branch')}><span className="mono">{task.branch}</span></Row>}
              {task.risk && <Row label={t('task.risk.label')}><Chip tone={riskTone[task.risk.level]}>{t(`task.risk.levels.${task.risk.level}`)}</Chip></Row>}
              <Row label={t('task.created')}>{formatAgoPhrase(task.createdAt, now)}</Row>
              <Row label={t('task.criticRound')}>{task.criticRound > 0 ? (limits ? t('task.nOfMax', { n: task.criticRound, max: limits.maxRounds }) : task.criticRound) : '—'}</Row>
              <Row label={t('task.fixes')}>{task.fixCount > 0 ? (limits ? t('task.nOfMax', { n: task.fixCount, max: limits.maxFixes }) : task.fixCount) : '—'}</Row>
              <Row label={t('task.tokens')}><span className="mono">{formatTokens(totalTokens(task))}</span></Row>
              <Row label="· Claude"><span className="mono">{formatTokens(tokensBy(task, 'claude'))}</span></Row>
              <Row label="· Codex"><span className="mono">{formatTokens(tokensBy(task, 'codex'))}</span></Row>
            </div>
          </div>
          {task.risk && <RiskCard risk={task.risk} />}
          <RoundsCard task={task} />
          <TaskMemoryCard task={task} />
          <div className="card">
            <div className="card-head">{t('task.description')}</div>
            <div className="card-body muted">{task.description}</div>
          </div>
        </div>
      </div>
    </main>
  )
}

function Row({ label, children }: { label: string; children: React.ReactNode }) {
  return <div className="row"><span className="faint" style={{ width: 110 }}>{label}</span><span>{children}</span></div>
}

const riskTone: Record<RiskLevel, 'done' | 'human' | 'failed'> = { low: 'done', medium: 'human', high: 'failed' }

/** Paths named per reason at most; the rest are counted. */
const PATHS_PER_REASON = 3

/** The risk of the change (T-041): level, size and what set it, grouped by reason. */
function RiskCard({ risk }: { risk: TaskRisk }) {
  const { t } = useTranslation()
  const groups = new Map<string, { code: TaskRisk['reasons'][number]['code']; rule?: string | null; paths: string[] }>()
  for (const r of risk.reasons) {
    const key = `${r.code}|${r.rule ?? ''}`
    const group = groups.get(key) ?? { code: r.code, rule: r.rule, paths: [] }
    if (r.path && !group.paths.includes(r.path)) group.paths.push(r.path)
    groups.set(key, group)
  }
  return (
    <div className="card">
      <div className="card-head">
        <Hint text={t('task.risk.hint')}><span>{t('task.risk.title')}</span></Hint>
        <span className="spacer"><Chip tone={riskTone[risk.level]}>{t(`task.risk.levels.${risk.level}`)}</Chip></span>
      </div>
      <div className="card-body stack" style={{ gap: 6 }}>
        <div className="muted">{t('task.risk.size', { size: t(`task.risk.sizes.${risk.size}`), lines: risk.lines, files: risk.files })}</div>
        <div className="muted">{t(`task.risk.${risk.level}`)}</div>
        {groups.size === 0 && <div className="faint">{t('task.risk.none')}</div>}
        {[...groups.values()].map((g) => (
          <div key={`${g.code}|${g.rule ?? ''}`} style={{ fontSize: 12 }}>
            <div>{t(`task.risk.reasons.${g.code}`, { rule: g.rule ?? '' })}</div>
            {g.paths.length > 0 && (
              <div className="mono faint" style={{ overflowWrap: 'anywhere' }}>
                {g.paths.slice(0, PATHS_PER_REASON).join(', ')}{g.paths.length > PATHS_PER_REASON ? ` +${g.paths.length - PATHS_PER_REASON}` : ''}
              </div>
            )}
          </div>
        ))}
      </div>
    </div>
  )
}

function RoundsCard({ task }: { task: Task }) {
  const { t } = useTranslation()
  const critics = task.steps.filter((s) => s.kind === 'critic' && s.state !== 'running')
  if (critics.length === 0) return null
  return (
    <div className="card">
      <div className="card-head">{t('task.rounds')}</div>
      <div className="card-body stack" style={{ gap: 6 }}>
        {critics.map((c) => {
          const accepted = c.verdict?.startsWith('accept')
          return (
            <div key={c.id} className="row">
              <span className={`st ${accepted ? 'done' : 'failed'}`} aria-hidden />
              <span>{c.fix ? t('step.fix', { n: c.fix }) : t('step.round', { n: c.round ?? '?' })}</span>
              <span className="faint">{c.verdict}</span>
            </div>
          )
        })}
      </div>
    </div>
  )
}

/** Queue reasons arrive as codes; the text follows the interface language. */
function queueReasonText(reason: NonNullable<Task['queueReason']>): string {
  return reason.code === 'no_free_slot'
    ? i18n.t('queue.no_free_slot', { running: reason.running, capacity: reason.capacity })
    : i18n.t('queue.waiting_for_slot')
}

/** Badge colour comes from the recorded gate result (found by its stable kind, not its display name). */
function gateTone(report: AcceptanceReport, kind: GateKind): 'done' | 'failed' | 'neutral' {
  const gate = report.gates.find((g) => g.kind === kind)
  return gate?.status === 'pass' ? 'done' : gate?.status === 'fail' ? 'failed' : 'neutral'
}

/** Findings of the security gates, blocking ones first; a finding from before the change is marked, it does not block. */
function FindingList({ report }: { report: AcceptanceReport }) {
  const { t } = useTranslation()
  const findings = report.gates.flatMap((g) => (g.findings ?? []).map((f) => ({ gate: g.name, ...f })))
  if (findings.length === 0) return null
  const order = { critical: 0, high: 1, medium: 2, low: 3 } as const
  findings.sort((a, b) => Number(b.blocking) - Number(a.blocking) || Number(b.needsDecision ?? false) - Number(a.needsDecision ?? false) || order[a.severity] - order[b.severity])
  const tone = { critical: 'failed', high: 'failed', medium: 'human', low: 'neutral' } as const
  return (
    <div className="card-body">
      <div className="label" style={{ marginBottom: 6 }}>{t('task.acceptance.findings')}</div>
      {findings.map((f, i) => (
        <div key={i} className="row" style={{ fontSize: 12, gap: 8, alignItems: 'baseline' }}>
          <Chip tone={tone[f.severity]}>{f.severity}</Chip>
          {f.blocking && <Chip tone="failed">{t('task.acceptance.blocking')}</Chip>}
          {f.needsDecision && <Hint text={t('task.acceptance.needsDecisionHint')}><Chip tone="human">{t('task.acceptance.needsDecision')}</Chip></Hint>}
          {f.known && <span className="faint">{t('task.acceptance.known')}</span>}
          <span className="muted" style={{ whiteSpace: 'nowrap' }}>{f.gate}</span>
          <span className="mono faint">{f.file ? `${f.file}${f.line ? `:${f.line}` : ''}` : (f.package ?? '')}</span>
          <span>{f.rule && <span className="mono">{f.rule}</span>} {f.message}</span>
        </div>
      ))}
    </div>
  )
}

function AcceptanceCard({ report }: { report: AcceptanceReport }) {
  const { t } = useTranslation()
  const tone = { pass: 'done', fail: 'failed', skipped: 'neutral', baseline: 'neutral' } as const
  return (
    <div className="card">
      <div className="card-head">
        {t('task.acceptance.title', { n: report.iteration })}
        <span className="spacer row">
          <Chip tone={gateTone(report, 'coverage')}>{t('task.acceptance.coverage', { v: `${report.newLineCoverage}%` })}</Chip>
          <Chip tone={gateTone(report, 'mutation')}>{t('task.acceptance.mutation', { v: `${report.mutationScore}%` })}</Chip>
        </span>
      </div>
      <table className="list">
        <thead><tr><th>{t('task.acceptance.gate')}</th><th>{t('task.acceptance.group')}</th><th>{t('task.acceptance.result')}</th><th>{t('task.acceptance.details')}</th><th className="num">{t('task.acceptance.time')}</th></tr></thead>
        <tbody>
          {report.gates.map((g) => (
            <tr key={g.name} style={{ cursor: 'default' }}>
              <td>{g.name}</td>
              <td className="muted">{t(`task.acceptance.groups.${g.group}`)}</td>
              <td><Chip tone={tone[g.status]}>{t(`task.acceptance.results.${g.status}`)}</Chip></td>
              <td className="muted">{g.detail}</td>
              <td className="num mono">{g.durationSec > 0 ? formatDuration(g.durationSec * 1000) : '—'}</td>
            </tr>
          ))}
        </tbody>
      </table>
      <FindingList report={report} />
      {report.escapedMutants.length > 0 && (
        <div className="card-body">
          <div className="label" style={{ marginBottom: 6 }}>{t('task.acceptance.escapedMutants')}</div>
          {report.escapedMutants.map((m) => (
            <div key={`${m.file}:${m.line}:${m.mutator}`} className="mono" style={{ fontSize: 12 }}>
              <span className="faint">{m.file}:{m.line}</span> {m.mutator} → {m.replacement}
            </div>
          ))}
        </div>
      )}
    </div>
  )
}
