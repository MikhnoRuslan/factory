import { useState } from 'react'
import { Link, useParams } from 'react-router-dom'
import { useApi, useQuery } from '../api/context'
import type { AcceptanceReport, Task } from '../api/types'
import { WaitingPanel } from '../components/HumanActions'
import { usePageTitle } from '../hooks/usePageTitle'
import { LogView } from '../components/LogView'
import { useToast } from '../components/toast-context'
import { Chip, ErrorBox, ExecutorChip, Loading, StatusIcon, StepIcon } from '../components/ui'
import { formatAgo, formatDuration, formatTokens } from '../domain/format'
import { STATUS_LABEL, WAITING_LABEL, isFinished, tokensBy, totalTokens } from '../domain/task'
import { useNow } from '../hooks/useNow'

export function TaskPage() {
  const { id = '' } = useParams()
  const api = useApi()
  const toast = useToast()
  const taskQ = useQuery((a) => a.getTask(id), [id])
  const logsQ = useQuery((a) => a.getLogs(id), [id])
  const accQ = useQuery((a) => a.getAcceptance(id), [id])
  const projectsQ = useQuery((a) => a.listProjects())
  const profileQ = useQuery((a) => (taskQ.data ? a.getProfile(taskQ.data.projectId) : Promise.resolve(undefined)), [taskQ.data?.projectId])
  const [selectedStep, setSelectedStep] = useState<string | null>(null)
  const now = useNow()
  const task = taskQ.data
  usePageTitle(task ? `${task.id} · ${task.title}` : id, { label: 'Задачи', to: '/tasks' })

  if (taskQ.error) return <main className="main"><ErrorBox error={taskQ.error} /></main>
  if (taskQ.loading && !task) return <main className="main"><Loading /></main>
  if (!task) return <main className="main"><div className="empty">Задача {id} не найдена. <Link to="/tasks">Все задачи</Link></div></main>

  const project = projectsQ.data?.find((p) => p.id === task.projectId)
  const limits = profileQ.data?.thresholds
  const logs = (logsQ.data ?? []).filter((l) => !selectedStep || l.stepId === selectedStep)
  const act = async (fn: () => Promise<void>, message: string) => {
    try { await fn(); toast(message) } catch (e) { toast(e instanceof Error ? e.message : String(e)) }
  }

  return (
    <main className="main">
      <div className="page-head">
        <StatusIcon status={task.status} />
        <h1><span className="mono faint">{task.id}</span> {task.title}</h1>
        <Chip tone={task.status === 'done' ? 'done' : task.status === 'cancelled' ? 'failed' : task.status === 'waiting_human' ? 'human' : 'neutral'}>{STATUS_LABEL[task.status]}</Chip>
        <div className="actions">
          {(task.status === 'running' || task.status === 'queued') && <button className="btn" onClick={() => act(() => api.pauseTask(task.id), 'Пауза: текущий шаг дойдёт до конца')}>Пауза</button>}
          {task.status === 'paused' && <button className="btn" onClick={() => act(() => api.resumeTask(task.id), 'Задача продолжена')}>Продолжить</button>}
          {!isFinished(task) && (
            <button className="btn danger" onClick={() => { if (window.confirm(`Отменить задачу ${task.id}?`)) void act(() => api.cancelTask(task.id), 'Задача отменена') }}>Отменить</button>
          )}
          {task.prUrl && <a className="btn primary" href={task.prUrl}>Открыть PR</a>}
        </div>
      </div>

      {task.waiting && (
        <div className={`banner ${task.waiting.kind === 'stop' ? 'stop' : 'waiting'}`} style={{ marginBottom: 16 }}>
          <div className="grow">
            <div className="banner-title" style={{ marginBottom: 8 }}>Ждёт вас: {WAITING_LABEL[task.waiting.kind]}</div>
            <WaitingPanel key={`${task.id}-${task.waiting.since}`} task={task} />
          </div>
        </div>
      )}
      {task.stopReason && <div className="banner stop" style={{ marginBottom: 16 }}><div>{task.stopReason}</div></div>}

      <div className="task-layout">
        <div className="stack">
          <div className="card">
            <div className="card-head">Шаги <span className="spacer faint">клик по шагу фильтрует лог</span></div>
            <div className="card-body timeline" style={{ padding: 6 }}>
              {task.steps.length === 0 && <div className="empty">Задача ещё не начата{task.queueReason ? `: ${task.queueReason}` : ''}</div>}
              {task.steps.map((s) => {
                const duration = s.startedAt ? (s.finishedAt ?? (s.state === 'running' ? now : s.startedAt)) - s.startedAt : 0
                return (
                  <div
                    key={s.id}
                    className={`tl-item${selectedStep === s.id ? ' selected' : ''}`}
                    role="button"
                    tabIndex={0}
                    onClick={() => setSelectedStep((cur) => (cur === s.id ? null : s.id))}
                    onKeyDown={(e) => { if (e.key === 'Enter') setSelectedStep((cur) => (cur === s.id ? null : s.id)) }}
                  >
                    <StepIcon state={s.state} />
                    <div className="tl-name">
                      <ExecutorChip executor={s.executor}>{s.name}</ExecutorChip>
                      {s.round && !s.fix && <span className="faint">раунд {s.round}</span>}
                      {s.fix && <span className="faint">фикс {s.fix}</span>}
                      {s.verdict && <span className="tl-verdict">{s.verdict}</span>}
                    </div>
                    <div className="tl-meta">
                      {s.model && <span className="mono">{s.model}</span>}
                      <span className="mono">{duration > 0 ? formatDuration(duration) : '—'}</span>
                      <span className="mono" style={{ minWidth: 48, textAlign: 'right' }}>{s.tokens > 0 ? formatTokens(s.tokens) : '—'}</span>
                    </div>
                  </div>
                )
              })}
            </div>
          </div>

          <div className="card">
            <div className="card-head">
              Лог агента {selectedStep && <span className="chip neutral">только выбранный шаг</span>}
              {selectedStep && <button className="btn ghost spacer" onClick={() => setSelectedStep(null)}>Показать всё</button>}
            </div>
            <div className="card-body"><LogView lines={logs} /></div>
          </div>

          {accQ.data && <AcceptanceCard report={accQ.data} />}
        </div>

        <div className="stack">
          <div className="card">
            <div className="card-head">Сводка</div>
            <div className="card-body stack" style={{ gap: 8 }}>
              <Row label="Проект">{project ? <Link to={`/projects/${project.id}`}>{project.name}</Link> : task.projectId}</Row>
              <Row label="Источник">{task.source === 'manual' ? 'ручная' : task.source === 'jira' ? 'Jira' : 'GitHub'}</Row>
              <Row label="Создана">{formatAgo(task.createdAt, now)} назад</Row>
              <Row label="Раунд критика">{task.criticRound > 0 ? `${task.criticRound}${limits ? ` из ${limits.maxRounds}` : ''}` : '—'}</Row>
              <Row label="Фиксы">{task.fixCount > 0 ? `${task.fixCount}${limits ? ` из ${limits.maxFixes}` : ''}` : '—'}</Row>
              <Row label="Токены"><span className="mono">{formatTokens(totalTokens(task))}</span></Row>
              <Row label="· Claude"><span className="mono">{formatTokens(tokensBy(task, 'claude'))}</span></Row>
              <Row label="· Codex"><span className="mono">{formatTokens(tokensBy(task, 'codex'))}</span></Row>
            </div>
          </div>
          <RoundsCard task={task} />
          <div className="card">
            <div className="card-head">Описание</div>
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

function RoundsCard({ task }: { task: Task }) {
  const critics = task.steps.filter((s) => s.kind === 'critic' && s.state !== 'running')
  if (critics.length === 0) return null
  return (
    <div className="card">
      <div className="card-head">Раунды критика</div>
      <div className="card-body stack" style={{ gap: 6 }}>
        {critics.map((c) => {
          const accepted = c.verdict?.startsWith('accept')
          return (
            <div key={c.id} className="row">
              <span className={`st ${accepted ? 'done' : 'failed'}`} aria-hidden />
              <span>{c.fix ? `фикс ${c.fix}` : `round-${c.round ?? '?'}`}</span>
              <span className="faint">{c.verdict}</span>
            </div>
          )
        })}
      </div>
    </div>
  )
}

/** Badge colour comes from the recorded gate result, not from thresholds guessed in the UI. */
function gateTone(report: AcceptanceReport, namePrefix: string): 'done' | 'failed' | 'neutral' {
  const gate = report.gates.find((g) => g.name.startsWith(namePrefix))
  return gate?.status === 'pass' ? 'done' : gate?.status === 'fail' ? 'failed' : 'neutral'
}

function AcceptanceCard({ report }: { report: AcceptanceReport }) {
  const tone = { pass: 'done', fail: 'failed', skipped: 'neutral', baseline: 'neutral' } as const
  const label = { pass: 'прошёл', fail: 'не прошёл', skipped: 'выключен', baseline: 'как на main' }
  return (
    <div className="card">
      <div className="card-head">
        Отчёт приёмки · итерация {report.iteration}
        <span className="spacer row">
          <Chip tone={gateTone(report, 'Покрытие')}>покрытие новых строк {report.newLineCoverage}%</Chip>
          <Chip tone={gateTone(report, 'Mutation')}>mutation {report.mutationScore}%</Chip>
        </span>
      </div>
      <table className="list">
        <thead><tr><th>Гейт</th><th>Группа</th><th>Результат</th><th>Детали</th><th className="num">Время</th></tr></thead>
        <tbody>
          {report.gates.map((g) => (
            <tr key={g.name} style={{ cursor: 'default' }}>
              <td>{g.name}</td>
              <td className="muted">{g.group === 'security' ? 'security' : g.group === 'build' ? 'сборка' : 'тесты'}</td>
              <td><Chip tone={tone[g.status]}>{label[g.status]}</Chip></td>
              <td className="muted">{g.detail}</td>
              <td className="num mono">{g.durationSec > 0 ? formatDuration(g.durationSec * 1000) : '—'}</td>
            </tr>
          ))}
        </tbody>
      </table>
      {report.escapedMutants.length > 0 && (
        <div className="card-body">
          <div className="label" style={{ marginBottom: 6 }}>Выжившие мутанты — уходят в контекст фикса</div>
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
