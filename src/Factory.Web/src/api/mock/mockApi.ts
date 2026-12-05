// In-memory implementation of the Factory API contract with simulated live updates.
import type {
  AcceptanceReport,
  DailyStat,
  EvalCaseResult,
  EvalDataset,
  EvalPlanCase,
  EvalRun,
  EvalStartOptions,
  EvalSuite,
  FactoryApi,
  FileChange,
  FileContent,
  ReadinessGroup,
  FilesImportInput,
  FilesImportPreview,
  FilesSaveResult,
  FilesSource,
  FilesVersion,
  Limits,
  LiveEvent,
  LogLine,
  Evidence,
  MemoryEvent,
  MemoryFact,
  MemoryFactInput,
  MemoryFactType,
  MemoryReviewAction,
  MemorySource,
  NewProjectInput,
  NewTaskInput,
  RepositoryInfo,
  Profile,
  ProfileValidationError,
  Project,
  ProjectFiles,
  SaveFileInput,
  SkillStepsInput,
  SkillOption,
  CustomStep,
  ProjectCheck,
  ProjectVariable,
  VariableInput,
  NotificationRecipient,
  NotificationRecord,
  ProjectNotifications,
  StepKind,
  ProjectId,
  ReviewMetrics,
  StepRun,
  StopAction,
  Task,
  TaskRisk,
  TaskId,
} from '../types'
import { defaultProfile, seed } from './seed'
import { memorySeed } from './memorySeed'
import { evalCaseStory } from './evalStory'
import { EVAL_TAGS, PASS_K } from './evalPlan'
import { filesSeed, type FilesStore } from './filesSeed'
import {
  checkFiles, diffFiles, filesDigest, folderFiles, frontMatter, fromBase64, isBinary, isStoredPath, normalizeFile, normalizePath, profilePath, readZip,

  selectImport, skillFolders, skillName, textOf, toBase64, writeZip, SKILL_FILE, type StoredFile,
} from '../../domain/projectFiles'
import { readinessItems } from './readinessSeed'
import { readinessVerdict } from '../../domain/readiness'
import { validateVariables } from '../../domain/variables'
import { normalizeRecipients } from '../../domain/notifications'
import { projectNameError } from '../../domain/project'
import { FACT_MAX, validateMemoryFact, validateProfile } from '../../domain/validation'
import { FactoryApiError } from '../errors'
import { DEFAULT_BRANCH_TEMPLATE, isValidBranchName } from '../../domain/branch'
import { combineRisk, mergesItself } from '../../domain/risk'


/** Ticks (seconds in live mode) a step takes before the simulation completes it. */
/**
 * The mock's stand-in for the factory's assessment of a diff (T-041): the title's words pick the kind of change the
 * real assessment would find in the files.
 */
export function mockRisk(t: Pick<Task, 'title'>): TaskRisk {
  const title = t.title.toLowerCase()
  if (/migrat|schema|column/.test(title)) {
    return { level: 'high', size: 'full', lines: 140, files: 6, reasons: [{ code: 'migration', level: 'high', path: 'src/Data/Migrations/V12__change.sql' }] }
  }
  if (/remove|delete|drop/.test(title)) {
    return { level: 'high', size: 'full', lines: 210, files: 9, reasons: [{ code: 'deleted_file', level: 'high', path: 'src/Legacy/ExportController.cs' }] }
  }
  if (/payment|invoice|billing/.test(title)) {
    return { level: 'high', size: 'full', lines: 96, files: 4, reasons: [{ code: 'money', level: 'high', path: 'src/Billing/InvoiceService.cs' }] }
  }
  if (/config|setting|cache/.test(title)) {
    return { level: 'medium', size: 'full', lines: 64, files: 4, reasons: [{ code: 'config', level: 'medium', path: 'src/Api/appsettings.json' }] }
  }
  return { level: 'low', size: 'lite', lines: 46, files: 3, reasons: [] }
}

const STEP_TICKS: Partial<Record<StepKind, number>> = { implement: 18, write_tests: 10, critic: 9, acceptance: 22, security_review: 8, release_notes: 3, publish: 4 }

export interface MockOptions {
  /** Delay of simulated agent work in ms (refinement, planning). Tests set it to 0. */
  agentDelayMs?: number
  /** Start the background simulation (tokens, logs, limits, step progress). Tests turn it off. */
  live?: boolean
  now?: () => number
}

export class MockFactoryApi implements FactoryApi {
  private readonly projects: Project[]
  private readonly tasks: Task[]
  private readonly logs: Record<string, LogLine[]>
  private readonly acceptance: Record<string, AcceptanceReport>
  private readonly profiles: Record<string, Profile>
  /** The latest readiness check per project (T-035), and the items whose fix was applied. */
  private readonly checks: Record<string, ProjectCheck> = {}
  /** Project variables (T-045) with their values; secrets leave only without them. */
  private readonly variables: Record<string, ProjectVariable[]> = {}
  /** Who gets each project's mail about waiting tasks (T-014). */
  private readonly recipients: Record<string, NotificationRecipient[]> = {}
  private readonly fixedItems: Record<string, Set<string>> = {}
  private readonly evalRuns: EvalRun[]
  private readonly facts: MemoryFact[]
  private readonly memoryEvents: MemoryEvent[]
  /** Per project: where its files come from and the versions the factory stores (T-036). */
  private readonly storedFiles: Record<string, FilesStore>
  /**
   * Per project: the steps each skill folder is bound to, by its full profile path (`skills[].path`), as the real
   * profile keeps them; folders never bound here fall back on the seed's step skills (by name).
   */
  private readonly skillBindings: Record<string, Record<string, string[]>> = {}
  /** Per task: snapshots of the facts issued to its steps, the ids they cited, the ids it learned, dropped guesses. */
  private readonly receipts: Record<TaskId, { given: MemoryFact[]; cited: string[]; learned: string[]; dropped: string[] }>
  private memoryEventSeq: number
  /** Per project: how many candidates the simulated curator has produced, so it cycles through its list. */
  private readonly curateSeq: Record<string, number> = {}
  private readonly listeners = new Set<(e: LiveEvent) => void>()
  private readonly limits: Limits = { claude: { fiveHour: 0.38, sevenDay: 0.18, status: 'allowed' }, codex: { fiveHour: 0.12, sevenDay: 0.41, status: 'allowed', tokensToday: 1_200_000 } }
  private readonly agentDelay: number
  private readonly now: () => number
  /** Simulated agent work that must continue when a paused task is resumed. */
  private readonly pendingOnResume = new Map<TaskId, () => void>()
  private readonly timeouts = new Set<ReturnType<typeof setTimeout>>()
  private readonly stepAge = new Map<string, number>()
  private logSeq: number
  private stepSeq = 1000
  private taskSeq = 70
  private prSeq = 170
  /** High remarks of the rounds humans decided on in STOPs over rounds, and whether they overruled them (T-038). */
  private reviewDecisions: { taskId: TaskId; remarks: number; overruled: boolean }[] = []
  /** Tasks that stopped over rounds and whose STOP a human resolved (taken, restarted or cancelled). */
  private roundStopped = new Set<TaskId>()
  private timer?: ReturnType<typeof setInterval>

  constructor(options: MockOptions = {}) {
    this.now = options.now ?? (() => Date.now())
    this.agentDelay = options.agentDelayMs ?? 4000
    const data = seed(this.now())
    this.projects = data.projects
    this.tasks = data.tasks
    this.logs = data.logs
    this.logSeq = data.logSeq
    this.acceptance = data.acceptanceReports
    this.profiles = data.profiles
    this.evalRuns = data.evalRuns
    // The dataset's cases, fixed like the real dataset's folder: every case any seeded run lists, newest run first.
    const catalog = new Map<string, EvalPlanCase>()
    for (const run of this.evalRuns) for (const p of run.plan ?? []) if (!catalog.has(p.caseId)) catalog.set(p.caseId, clone(p))
    this.evalCatalog = [...catalog.values()]
    // The history the suites follow from: every try of the seeded runs, oldest run first.
    for (const run of [...this.evalRuns].reverse()) {
      for (const p of run.plan ?? []) {
        for (const t of p.tries ?? []) this.evalHistory.set(p.caseId, [...(this.evalHistory.get(p.caseId) ?? []), t.passed])
      }
    }
    this.storedFiles = filesSeed(this.now())
    // Every seeded project was checked an hour ago, against its current profile.
    // One project with somebody on its mail list, the others without (T-014).
    if (this.projects[0]) this.recipients[this.projects[0].id] = [{ address: 'lead@acme.example', updatedAt: this.now() - 86_400_000, updatedBy: 'local' }]
    for (const project of this.projects) this.finishCheck(project.id, this.now() - 3_600_000)
    const memory = memorySeed(this.now())
    this.facts = memory.facts
    this.memoryEvents = memory.events
    this.memoryEventSeq = memory.eventSeq
    // Receipts keep the version of a fact that was issued, so later edits do not rewrite history (ADR-0018).
    this.receipts = Object.fromEntries(Object.entries(memory.receipts).map(([task, r]) => [task, {
      ...r, given: r.given.map((id) => this.facts.find((f) => f.id === id)).filter((f): f is MemoryFact => !!f).map((f) => clone(f)),
    }]))
    if (options.live ?? true) {
      this.timer = setInterval(() => this.tick(), 1000)
    }
  }

  dispose() {
    if (this.timer) clearInterval(this.timer)
    this.timeouts.forEach((t) => clearTimeout(t))
    this.timeouts.clear()
    this.listeners.clear()
  }

  // ---------- queries ----------
  async listProjects(): Promise<Project[]> {
    // Capacity and release policy come from the saved profile, so settings and summaries never diverge.
    return clone(this.projects.map((p) => {
      const profile = this.profiles[p.id]
      return profile ? { ...p, maxParallel: profile.maxParallel, mergePolicy: profile.release.merge } : p
    }))
  }

  async listTasks() { return clone(this.tasks) }
  async getTask(id: TaskId) { return clone(this.tasks.find((t) => t.id === id)) }
  async getLogs(id: TaskId) { return clone(this.logs[id] ?? []) }
  async getAcceptance(id: TaskId) { return clone(this.acceptance[id]) }
  async getLimits() { return clone(this.limits) }
  async listEvalRuns() { return clone(this.evalRuns) }

  async getDailyStats(days: number): Promise<DailyStat[]> {
    const out: DailyStat[] = []
    const today = new Date(this.now())
    for (let i = days - 1; i >= 0; i--) {
      const d = new Date(today.getFullYear(), today.getMonth(), today.getDate() - i)
      const r = pseudoRandom(d.getFullYear() * 1000 + d.getMonth() * 40 + d.getDate())
      const weekend = d.getDay() === 0 || d.getDay() === 6
      const scale = weekend ? 0.35 : 1
      out.push({
        // Local calendar date, the same zone as the weekend check above.
        date: `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`,
        tokensClaude: Math.round((2_400_000 + r() * 2_200_000) * scale),
        tokensCodex: Math.round((700_000 + r() * 800_000) * scale),
        merged: Math.round((3 + r() * 4) * scale),
        prOpen: Math.round((1 + r() * 2) * scale),
        stopped: Math.round(r() * 1.6 * scale),
        branchReady: 0, // every seeded project publishes PRs; tasks finished without one would count here
      })
    }
    return out
  }

  async getReviewMetrics(days: number, projectId?: ProjectId): Promise<ReviewMetrics> {
    const window = Math.min(Math.max(Math.trunc(days) || 14, 1), 365)
    const since = this.now() - window * 86_400_000
    const tasks = this.tasks.filter((t) => t.createdAt >= since && (!projectId || t.projectId === projectId))
    const rounds = tasks
      .map((t) => t.steps.filter((s) => s.kind === 'critic' && s.state === 'done' && s.fix === undefined))
      .filter((critics) => critics.length > 0)
    const toAccept = rounds.map((critics) => critics.findIndex((s) => s.verdict === 'accept')).filter((i) => i >= 0).map((i) => i + 1)
    const ids = new Set(tasks.map((t) => t.id))
    const decisions = this.reviewDecisions.filter((d) => ids.has(d.taskId))
    const roundStop = (t: Task) => t.stopCode === 'critic_rejected' || t.stopCode === 'judge_undecided' || this.roundStopped.has(t.id)
    const average = (values: number[]) => (values.length ? values.reduce((a, b) => a + b, 0) / values.length : null)
    return {
      days: window,
      tasks: rounds.length,
      roundStops: tasks.filter(roundStop).length,
      replanned: 0, // the mock never goes back to Planning: the profile flag is off by default
      highDecided: decisions.reduce((sum, d) => sum + d.remarks, 0),
      highOverruled: decisions.filter((d) => d.overruled).reduce((sum, d) => sum + d.remarks, 0),
      roundsPerTask: average(rounds.map((critics) => critics.length)),
      roundsToAccept: average(toAccept),
    }
  }

  // ---------- projects ----------
  /**
   * Simulated repository lookup. Mock rules: names containing "private" are unreachable,
   * names containing "legacy" or "new" have no `.factory/` and no `AGENTS.md`.
   */
  async inspectRepository(repoUrl: string): Promise<RepositoryInfo> {
    // A path on this machine is a local working copy (the factory runs in local mode); never a network share.
    const path = repoUrl.trim()
    if (/^([A-Za-z]:[\\/]|\/(?!\/))/.test(path)) {
      const existingLocal = this.projects.find((p) => p.repoUrl.toLowerCase() === path.toLowerCase())
      if (existingLocal) throw new FactoryApiError('repo_already_connected', { name: existingLocal.name })
      const folder = path.replace(/[\\/]+$/, '').split(/[\\/]/).pop()!.replace(/\.git$/i, '').toLowerCase()
      return { repoUrl: path, scm: 'local', name: folder, defaultBranch: 'main', branches: ['main', 'develop'], hasFactoryProfile: false, hasAgentsMd: true }
    }
    // Two accepted forms: https://host/owner/repo[.git] and git@host:owner/repo[.git].
    const m = /^https:\/\/(?:www\.)?(github\.com|bitbucket\.org)\/([\w.-]+)\/([\w.-]+?)(?:\.git)?\/?$/i.exec(repoUrl.trim())
      ?? /^git@(github\.com|bitbucket\.org):([\w.-]+)\/([\w.-]+?)(?:\.git)?$/i.exec(repoUrl.trim())
    // Path segments made of dots only (`..`) are not repositories.
    if (!m || /^\.+$/.test(m[2]!) || /^\.+$/.test(m[3]!)) throw new FactoryApiError('repo_url_invalid')
    const [, host, owner, repo] = m as unknown as [string, string, string, string]
    const normalized = `https://${host.toLowerCase()}/${owner}/${repo}`
    const existing = this.projects.find((p) => p.repoUrl.toLowerCase() === normalized.toLowerCase())
    if (existing) throw new FactoryApiError('repo_already_connected', { name: existing.name })
    if (/private/i.test(repo)) throw new FactoryApiError('repo_unreachable')
    const bare = /legacy|new/i.test(repo)
    return {
      repoUrl: normalized,
      scm: host.toLowerCase() === 'github.com' ? 'github' : 'bitbucket',
      name: repo.toLowerCase(),
      defaultBranch: 'main',
      branches: ['main', 'develop'],
      hasFactoryProfile: !bare,
      hasAgentsMd: !bare,
    }
  }

  async createProject(input: NewProjectInput): Promise<Project> {
    const repo = await this.inspectRepository(input.repoUrl)
    const id = input.name.trim()
    const nameError = projectNameError(id)
    if (nameError) throw new FactoryApiError(nameError, { name: id })
    if (this.projects.some((p) => p.id === id)) throw new FactoryApiError('project_exists', { name: id })
    if (!repo.branches.includes(input.defaultBranch)) throw new FactoryApiError('branch_missing', { branch: input.defaultBranch })
    if (input.profileSource === 'repo' && !repo.hasFactoryProfile) throw new FactoryApiError('factory_profile_missing')
    // Re-checked after the await: two concurrent requests must not connect one repository twice.
    if (this.projects.some((p) => p.repoUrl.toLowerCase() === repo.repoUrl.toLowerCase())) throw new FactoryApiError('repo_already_connected', { name: repo.name })
    if (!Number.isInteger(input.maxParallel) || input.maxParallel < 1 || input.maxParallel > 5) throw new FactoryApiError('parallel_range', { min: 1, max: 5 })
    // An imported profile brings its own release policy and capacity; the form values apply to the default profile only.
    const fromRepo = input.profileSource === 'repo'
    const mergePolicy = fromRepo ? 'pr_only' : input.mergePolicy
    const maxParallel = fromRepo ? 2 : input.maxParallel
    const project: Project = {
      id, name: id, color: input.color, scm: repo.scm, mergePolicy, maxParallel,
      repoUrl: repo.repoUrl, defaultBranch: input.defaultBranch,
    }
    const profile = defaultProfile(id, mergePolicy, maxParallel)
    // A local working copy has no pull requests: its tasks end with a branch pushed into it.
    if (repo.scm === 'local') profile.steps = profile.steps.map((s) => (s.kind === 'publish' ? { ...s, enabled: false } : s))
    if (fromRepo) {
      // Simulated import of .factory/factory.yaml: the repository sets its own thresholds and reviewers.
      profile.thresholds.coverage = 85
      profile.release.reviewers = ['team-lead']
    }
    this.projects.push(project)
    this.profiles[id] = profile
    this.emit({ type: 'profile_updated', projectId: id })
    // A new project is checked at once (T-035).
    this.startCheck(id)
    return clone(project)
  }

  /** Like the API: everything the factory keeps about the project goes; refused while a task or the check runs. */
  async deleteProject(projectId: string): Promise<void> {
    this.requireProject(projectId)
    const active = this.tasks.filter((t) => t.projectId === projectId && !['done', 'stopped', 'cancelled'].includes(t.status)).length
    if (active > 0) throw new FactoryApiError('project_has_active_tasks', { count: active })
    if (this.checks[projectId]?.status === 'running') throw new FactoryApiError('project_check_running')
    const removeWhere = <T,>(list: T[], gone: (item: T) => boolean) => {
      for (let i = list.length - 1; i >= 0; i--) if (gone(list[i]!)) list.splice(i, 1)
    }
    for (const task of this.tasks.filter((t) => t.projectId === projectId)) {
      delete this.logs[task.id]
      delete this.acceptance[task.id]
      delete this.receipts[task.id]
      this.pendingOnResume.delete(task.id)
    }
    removeWhere(this.tasks, (t) => t.projectId === projectId)
    removeWhere(this.facts, (f) => f.projectId === projectId)
    removeWhere(this.memoryEvents, (e) => e.projectId === projectId)
    removeWhere(this.projects, (p) => p.id === projectId)
    delete this.profiles[projectId]
    delete this.checks[projectId]
    delete this.variables[projectId]
    delete this.recipients[projectId]
    delete this.fixedItems[projectId]
    delete this.storedFiles[projectId]
    delete this.skillBindings[projectId]
    delete this.curateSeq[projectId]
    this.emit({ type: 'project_deleted', projectId })
  }

  // ---------- commands ----------
  async createTask(input: NewTaskInput): Promise<Task> {
    if (!this.projects.some((p) => p.id === input.projectId)) throw new FactoryApiError('project_unknown', { id: input.projectId })
    if (input.title.trim().length === 0) throw new FactoryApiError('title_required')
    // As the API: a new branch from the default one, never the default itself, never one an unfinished task has (T-047).
    const branch = input.branch?.trim() || undefined
    if (branch !== undefined) {
      if (!isValidBranchName(branch)) throw new FactoryApiError('branch_name_invalid', { branch })
      if (branch === this.projects.find((p) => p.id === input.projectId)!.defaultBranch) throw new FactoryApiError('branch_is_default', { branch })
      if (this.tasks.some((t) => t.projectId === input.projectId && t.branch === branch && !['done', 'stopped', 'cancelled'].includes(t.status))) throw new FactoryApiError('branch_taken', { branch })
    }
    const now = this.now()
    const task: Task = {
      id: `M-${++this.taskSeq}`,
      title: input.title.trim(),
      description: input.description.trim(),
      projectId: input.projectId,
      source: 'manual',
      status: 'queued',
      queueReason: { code: 'waiting_for_slot' },
      createdAt: now,
      updatedAt: now,
      criticRound: 0,
      fixCount: 0,
      steps: [],
      // As the API: the requested name shows until the first step chooses the branch.
      ...(branch ? { branch } : {}),
    }
    if (branch) this.branchRequests.set(task.id, branch)
    this.tasks.unshift(task)
    this.admit(task.projectId)
    this.touch(task)
    return clone(task)
  }

  async answerQuestions(id: TaskId, answers: Record<string, string>) {
    const t = this.require(id)
    if (t.waiting?.kind !== 'answers') throw new FactoryApiError('invalid_state', { id })
    t.waiting.questions?.forEach((q) => (q.answer = answers[q.id] ?? ''))
    // A human answer is its own evidence: filed as a fact unless it contradicts one (ADR-0018).
    t.waiting.questions?.filter((q) => q.answer?.trim()).forEach((q) => this.learn(t, {
      type: 'decision', area: 'Answers', text: `${q.text.replace(/\?$/, '')}: ${q.answer!.trim()}`,
      evidence: [{ kind: 'human', ref: `answer in ${t.id}`, quote: q.answer!.trim() }],
    }, { kind: 'human_answer', taskId: t.id }))
    const refine = t.steps.findLast((s) => s.kind === 'refinement')
    if (refine) Object.assign(refine, { state: 'done', finishedAt: this.now(), verdict: 'answers received' })
    t.waiting = undefined
    this.resumeWork(t, () => this.startPlanning(t))
  }

  async approvePlan(id: TaskId) {
    const t = this.require(id)
    if (t.waiting?.kind !== 'plan_approval') throw new FactoryApiError('invalid_state', { id })
    const approval = t.steps.findLast((s) => s.kind === 'plan_approval')
    if (approval) Object.assign(approval, { state: 'done', finishedAt: this.now(), verdict: 'approved' })
    t.waiting = undefined
    this.resumeWork(t, () => {
      t.criticRound = 1
      this.startStep(t, 'implement', { round: 1 }, 'Round 1: implementing the approved plan')
    })
  }

  async requestPlanChanges(id: TaskId, comment: string) {
    const t = this.require(id)
    if (t.waiting?.kind !== 'plan_approval') throw new FactoryApiError('invalid_state', { id })
    if (!comment.trim()) throw new FactoryApiError('comment_required')
    const approval = t.steps.findLast((s) => s.kind === 'plan_approval')
    if (approval) Object.assign(approval, { state: 'done', finishedAt: this.now(), verdict: `changes: ${comment}` })
    t.waiting = undefined
    this.resumeWork(t, () => this.startPlanning(t))
  }

  async resolveStop(id: TaskId, action: StopAction) {
    const t = this.require(id)
    if (t.waiting?.kind !== 'stop') throw new FactoryApiError('invalid_state', { id })
    const rounds = t.waiting.decision?.rounds.map((r) => r.round) ?? []
    if (action.action === 'take_round' && !rounds.includes(action.round)) throw new FactoryApiError('round_unknown', { round: action.round })
    if (action.action === 'restart' && !action.hint.trim()) throw new FactoryApiError('hint_required')
    const now = this.now()
    const refused = t.stopCode === 'task_blocked'
    const reason = action.action === 'take_round' ? action.reason?.split(/\s+/).filter(Boolean).join(' ').slice(0, 300) || undefined : undefined
    if (t.stopCode === 'critic_rejected' || t.stopCode === 'judge_undecided') this.roundStopped.add(t.id)
    this.learnFromRounds(t, action, reason)
    t.waiting = undefined
    t.stopCode = undefined
    t.stopReason = undefined
    if (action.action === 'cancel') {
      this.finish(t, 'cancelled', 'cancelled', 'cancelled by a human after STOP')
      return
    }
    // A STOP decision is knowledge about the project, backed by the human who made it (ADR-0018).
    this.learn(t, {
      type: 'decision', area: 'Decisions',
      text: action.action === 'take_round'
        ? `After STOP on “${t.title}” a human chose round ${action.round}.`
        : `After STOP on “${t.title}” a human asked to restart: ${action.hint.trim()}`,
      evidence: [{ kind: 'human', ref: `STOP decision in ${t.id}` }],
    }, { kind: 'human_decision', taskId: t.id })
    t.steps.push({ ...this.newStep('judge', 'Human decision', 'human'), state: 'done', finishedAt: now,
      verdict: action.action === 'take_round' ? `took round ${action.round}` : 'restart with a hint' })
    if (action.action === 'take_round') {
      t.criticRound = action.round
      this.resumeWork(t, () => this.startStep(t, 'acceptance', {}, `Acceptance of round ${action.round}`))
    } else if (refused) {
      // A task Refinement refused has no plan: like the real API, it starts again from Refinement with the hint (T-037).
      this.resumeWork(t, () => {
        t.criticRound = 0
        t.fixCount = 0
        this.startRefinement(t)
      })
    } else {
      this.resumeWork(t, () => {
        t.criticRound = 1
        this.startStep(t, 'implement', { round: 1 }, `Restart with a human hint: ${action.hint}`)
      })
    }
  }

  async pauseTask(id: TaskId) {
    const t = this.require(id)
    if (t.status !== 'running' && t.status !== 'queued') throw new FactoryApiError('invalid_state', { id })
    t.status = 'paused'
    this.touch(t)
    this.admit(t.projectId)
  }

  async resumeTask(id: TaskId) {
    const t = this.require(id)
    if (t.status !== 'paused') throw new FactoryApiError('invalid_state', { id })
    t.status = 'queued'
    t.queueReason = { code: 'waiting_for_slot' }
    this.touch(t)
    this.admit(t.projectId)
  }

  async cancelTask(id: TaskId) {
    const t = this.require(id)
    if (t.status === 'done' || t.status === 'cancelled') throw new FactoryApiError('invalid_state', { id })
    t.waiting = undefined
    t.steps.forEach((s) => { if (s.state === 'running' || s.state === 'waiting') s.state = 'skipped' })
    this.finish(t, 'cancelled', 'cancelled')
  }

  // ---------- profiles ----------
  async getProfile(projectId: string) {
    const p = this.profiles[projectId]
    if (!p) throw new FactoryApiError('project_unknown', { id: projectId })
    const profile = clone(p)
    // Like the API (T-046): a custom step lists the skills bound to it, and the profile the skills it can choose.
    const bindings = this.skillBindings[projectId] ?? {}
    for (const step of profile.customSteps) {
      step.skills = Object.entries(bindings).filter(([, steps]) => steps.includes(step.name)).map(([path]) => path)
    }
    profile.skillOptions = this.skillOptions(projectId)
    return profile
  }

  /** The stored skills when files come from the factory, and every skill the profile already lists, by name. */
  private skillOptions(projectId: string): SkillOption[] {
    const options: SkillOption[] = []
    const store = this.storedFiles[projectId]
    const files = store?.source === 'factory' ? (store.versions.at(-1)?.files ?? []) : []
    for (const folder of skillFolders(files)) {
      const main = files.find((f) => f.path === `${folder}/${SKILL_FILE}`)
      const front = main ? frontMatter(textOf(main)) : undefined
      options.push({ path: profilePath(folder), name: skillName(folder), description: front?.description ?? null, allowedTools: !!front && 'allowed-tools' in front })
    }
    const listed = [
      ...Object.keys(this.skillBindings[projectId] ?? {}),
      ...(this.profiles[projectId]?.steps ?? []).flatMap((s) => (s.skills ?? []).filter((k) => k.source === 'project').map((k) => `skills/${k.name}`)),
    ]
    for (const path of listed) {
      if (!options.some((o) => o.path === path)) options.push({ path, name: skillName(path), description: null, allowedTools: false })
    }
    return options.sort((a, b) => a.name.localeCompare(b.name) || a.path.localeCompare(b.path))
  }

  validateProfile(profile: Profile): ProfileValidationError[] {
    return validateProfile(profile)
  }

  async saveProfile(profile: Profile): Promise<ProfileValidationError[]> {
    const errors = this.validateProfile(profile)
    if (errors.length > 0) return errors
    const current = this.profiles[profile.projectId]
    if (!current) return [{ path: 'projectId', code: 'project_unknown' }]
    // Skills are not editable: the factory's ship with it, the project's come from the repository (ADR-0014).
    const saved = clone(profile)
    // Like the API: left out, the forbidden paths stay; sent, they are stored trimmed.
    saved.forbiddenPaths = profile.forbiddenPaths?.map((p) => p.trim()) ?? current.forbiddenPaths
    for (const step of saved.steps) step.skills = current.steps.find((s) => s.kind === step.kind)?.skills
    this.bindCustomSteps(profile.projectId, current.customSteps, saved.customSteps)
    // The bindings live in `skillBindings`, as the real profile keeps them in `skills[]`; the screen's copy is derived.
    for (const step of saved.customSteps) delete step.skills
    delete saved.skillOptions
    this.profiles[profile.projectId] = { ...saved, version: current.version + 1, repoChange: current.repoChange }
    this.emit({ type: 'profile_updated', projectId: profile.projectId })
    this.admit(profile.projectId)
    return []
  }

  async importProfileFromRepo(projectId: string) {
    const p = this.profiles[projectId]
    if (!p?.repoChange) return
    p.thresholds.mutation = 55
    const judge = p.steps.find((s) => s.kind === 'judge')
    if (judge) judge.effort = 'high'
    p.repoChange = undefined
    p.version += 1
    this.emit({ type: 'profile_updated', projectId })
    this.startCheck(projectId)
  }

  async exportProfileYaml(projectId: string) {
    return toYaml(await this.getProfile(projectId))
  }

  // ---------- stored project files (T-036) ----------
  async getProjectFiles(projectId: string, version?: number): Promise<ProjectFiles> {
    const store = this.filesOf(projectId)
    const found = version === undefined ? store.versions.at(-1) : store.versions.find((v) => v.info.number === version)
    if (version !== undefined && !found) throw new FactoryApiError('files_version_unknown', { id: String(version) })
    const files = found?.files ?? []
    const profile = this.profiles[projectId]
    if (!profile) throw new FactoryApiError('project_unknown', { id: projectId })
    return clone({
      projectId,
      source: store.source,
      profileVersion: profile.version,
      version: found?.info,
      files: files.map((f) => ({ path: f.path, size: f.content.length, executable: f.executable, binary: isBinary(f.content) })),
      skills: skillFolders(files).map((folder) => {
        const content = [...folderFiles(files, folder).values()]
        const main = content.find((f) => f.path === `${folder}/${SKILL_FILE}`)
        return {
          name: skillName(folder),
          folder,
          profilePath: profilePath(folder),
          steps: this.skillSteps(projectId, folder),
          files: content.length,
          bytes: content.reduce((s, f) => s + f.content.length, 0),
          allowedTools: !!main && 'allowed-tools' in (frontMatter(textOf(main)) ?? {}),
        }
      }),
      issues: checkFiles(files),
    })
  }

  async listFilesVersions(projectId: string): Promise<FilesVersion[]> {
    return clone(this.filesOf(projectId).versions.map((v) => v.info).reverse())
  }

  async getFilesChanges(projectId: string, version: number): Promise<FileChange[]> {
    const versions = this.filesOf(projectId).versions
    const found = versions.find((v) => v.info.number === version)
    if (!found) throw new FactoryApiError('files_version_unknown', { id: String(version) })
    return diffFiles(versions.find((v) => v.info.number === version - 1)?.files ?? [], found.files)
  }

  async getFileContent(projectId: string, path: string, version?: number): Promise<FileContent> {
    const versions = this.filesOf(projectId).versions
    const found = version === undefined ? versions.at(-1) : versions.find((v) => v.info.number === version)
    const file = found?.files.find((f) => f.path === path)
    if (!found || !file) throw new FactoryApiError('file_unknown', { id: path })
    return isBinary(file.content)
      ? { path, version: found.info.number, executable: file.executable, binary: true, base64: toBase64(file.content) }
      : { path, version: found.info.number, executable: file.executable, binary: false, text: textOf(file) }
  }

  async saveFile(projectId: string, input: SaveFileInput): Promise<FilesSaveResult> {
    const path = normalizePath(input.path)
    if (!path || !isStoredPath(path)) throw new FactoryApiError('file_path_invalid', { path: input.path })
    let content: Uint8Array
    try {
      content = input.base64 !== undefined ? fromBase64(input.base64) : new TextEncoder().encode(input.text ?? '')
    } catch {
      throw new FactoryApiError('file_content_invalid')
    }
    const current = this.filesAt(projectId, input.baseVersion)
    const executable = input.executable ?? current.find((f) => f.path === path)?.executable ?? false
    const next = [...current.filter((f) => f.path !== path), normalizeFile({ path, content, executable })]
    return this.saveFiles(projectId, next, 'ui')
  }

  async deleteFile(projectId: string, path: string, baseVersion: number): Promise<FilesSaveResult> {
    const current = this.filesAt(projectId, baseVersion)
    const target = path.replace(/\/+$/, '')
    const next = current.filter((f) => f.path !== target && !f.path.startsWith(`${target}/`))
    if (next.length === current.length) throw new FactoryApiError('file_unknown', { id: path })
    return this.saveFiles(projectId, next, 'ui')
  }

  async importFiles(projectId: string, input: FilesImportInput): Promise<FilesImportPreview> {
    let entries: StoredFile[]
    if (input.zip !== undefined) {
      try {
        entries = await readZip(fromBase64(input.zip))
      } catch {
        throw new FactoryApiError('files_archive_invalid')
      }
    } else if (input.serverPath?.trim()) {
      // The mock has no server disk: every folder is missing.
      throw new FactoryApiError('files_path_missing', { path: input.serverPath })
    } else {
      throw new FactoryApiError('files_import_empty')
    }
    const current = this.filesAt(projectId, input.baseVersion)
    const { files, issues } = selectImport(entries)
    if (files.length === 0) throw new FactoryApiError('files_import_nothing')
    issues.push(...checkFiles(files))
    // A file with a secret is listed without its diff, so the secret is not shown back.
    const secrets = new Set(issues.filter((i) => i.code === 'secret_found').map((i) => i.path))
    const changes = diffFiles(current, files).map((c) => (secrets.has(c.path) ? { path: c.path, change: c.change } : c))
    const preview: FilesImportPreview = { changes, issues, digest: await filesDigest(files) }
    if (!input.apply || issues.some((i) => i.blocking)) return preview
    if (input.digest !== undefined && input.digest !== preview.digest) throw new FactoryApiError('files_import_changed')
    const saved = this.saveFiles(projectId, files, 'import')
    return { ...preview, version: saved.version }
  }

  async exportFilesZip(projectId: string, version?: number): Promise<Blob> {
    const versions = this.filesOf(projectId).versions
    const found = version === undefined ? versions.at(-1) : versions.find((v) => v.info.number === version)
    return new Blob([writeZip(found?.files ?? []) as BlobPart], { type: 'application/zip' })
  }

  async setFilesSource(projectId: string, source: FilesSource) {
    if (source !== 'repo' && source !== 'factory') throw new FactoryApiError('files_source_invalid', { source })
    this.filesOf(projectId).source = source
    this.emit({ type: 'profile_updated', projectId })
  }

  async bindSkillSteps(projectId: string, input: SkillStepsInput): Promise<ProfileValidationError[]> {
    const profile = this.profiles[projectId]
    if (!profile) throw new FactoryApiError('project_unknown', { id: projectId })
    if (profile.version !== input.profileVersion) throw new FactoryApiError('profile_outdated', { version: profile.version })
    const builtin = new Set(profile.steps.map((s) => s.kind as string))
    const custom = new Set(profile.customSteps.map((c) => c.name))
    const errors: ProfileValidationError[] = []
    input.steps.forEach((step, j) => {
      if (step === 'plan_approval') errors.push({ path: `skills.steps[${j}]`, code: 'human_gate', params: { step } })
      else if (!builtin.has(step) && !custom.has(step)) errors.push({ path: `skills.steps[${j}]`, code: 'unknown_step', params: { step } })
    })
    if (errors.length > 0) return errors

    const name = skillName(input.folder)
    const bindings = (this.skillBindings[projectId] ??= {})
    bindings[profilePath(input.folder)] = [...new Set(input.steps)]
    // The step's skill list shows names; another folder with the same name keeps its own bindings.
    for (const step of profile.steps) {
      const others = (step.skills ?? []).filter((s) => !(s.source === 'project' && s.name === name))
      const bound = Object.entries(bindings).some(([p, steps]) => skillName(p) === name && steps.includes(step.kind))
      step.skills = bound ? [...others, { name, source: 'project' }] : others
    }
    profile.version += 1
    this.emit({ type: 'profile_updated', projectId })
    return []
  }

  /**
   * Like the API's save (T-046): a renamed custom step keeps its skills, a removed one takes them along, one that became
   * a command drops them, and an agent step sent with `skills` is bound to exactly those.
   */
  private bindCustomSteps(projectId: string, before: CustomStep[], after: CustomStep[]) {
    const bindings = (this.skillBindings[projectId] ??= {})
    const map = (name: string): string | null => {
      const old = before.find((c) => c.name === name)
      if (!old) return name
      return after.find((c) => c.id === old.id)?.name ?? null
    }
    for (const path of Object.keys(bindings)) {
      const steps = [...new Set(bindings[path]!.map(map).filter((s): s is string => s !== null))]
      // A binding whose only steps were removed goes away with them, as in the API.
      if (steps.length === 0 && bindings[path]!.length > 0) delete bindings[path]
      else bindings[path] = steps
    }
    for (const step of after) {
      const wasAgent = before.find((c) => c.id === step.id)?.kind === 'agent'
      const wanted = (step.kind === 'agent' ? step.skills : wasAgent ? [] : undefined)?.map(skillPath).filter(Boolean)
      if (!wanted) continue
      for (const path of new Set([...Object.keys(bindings), ...wanted])) {
        // A skill never bound here starts from the steps the seed gives it, so binding it keeps those.
        const current = bindings[path] ?? this.skillSteps(projectId, path)
        const steps = current.filter((s) => s !== step.name)
        const had = current.includes(step.name)
        if (wanted.includes(path)) steps.push(step.name)
        if (had && steps.length === 0) delete bindings[path]
        else bindings[path] = steps
      }
    }
  }

  private filesOf(projectId: string): FilesStore {
    this.requireProject(projectId)
    return (this.storedFiles[projectId] ??= { source: 'repo', versions: [] })
  }

  /** The files of `baseVersion`, which must be the current version: a change is made on what the user saw. */
  private filesAt(projectId: string, baseVersion: number): StoredFile[] {
    const latest = this.filesOf(projectId).versions.at(-1)
    if ((latest?.info.number ?? 0) !== baseVersion) throw new FactoryApiError('files_outdated', { version: latest?.info.number ?? 0 })
    return latest?.files ?? []
  }

  private saveFiles(projectId: string, files: StoredFile[], origin: FilesVersion['origin']): FilesSaveResult {
    const issues = checkFiles(files)
    if (issues.some((i) => i.blocking)) return { issues }
    const store = this.filesOf(projectId)
    const sorted = [...files].sort((a, b) => (a.path < b.path ? -1 : 1))
    const info: FilesVersion = {
      number: (store.versions.at(-1)?.info.number ?? 0) + 1, origin, createdAt: this.now(),
      files: sorted.length, bytes: sorted.reduce((s, f) => s + f.content.length, 0),
    }
    store.versions.push({ info, files: sorted })
    this.emit({ type: 'profile_updated', projectId })
    return { version: clone(info) }
  }

  /** Steps a skill folder is bound to, by its full path; a folder never bound in the mock takes the seed's by name. */
  private skillSteps(projectId: string, folder: string): string[] {
    const bound = this.skillBindings[projectId]?.[profilePath(folder)]
    if (bound) return [...bound]
    const name = skillName(folder)
    return (this.profiles[projectId]?.steps ?? [])
      .filter((s) => s.skills?.some((k) => k.source === 'project' && k.name === name))
      .map((s) => s.kind as string)
  }

  /** The stored file version an agent step of the project works with, when it reads its files from the factory. */
  private filesVersionFor(projectId: string): number | undefined {
    const store = this.storedFiles[projectId]
    return store?.source === 'factory' ? (store.versions.at(-1)?.info.number ?? 0) : undefined
  }

  // ---------- readiness check (T-035) ----------
  async getProjectCheck(projectId: string): Promise<ProjectCheck> {
    this.requireProject(projectId)
    return clone(this.checkView(projectId))
  }

  async runProjectCheck(projectId: string): Promise<ProjectCheck> {
    this.requireProject(projectId)
    this.startCheck(projectId)
    return clone(this.checkView(projectId))
  }

  /** Like the API: the fix becomes a new profile version, and the project is checked again. */
  async getProjectVariables(projectId: string): Promise<ProjectVariable[]> {
    this.requireProject(projectId)
    return (this.variables[projectId] ?? []).map((v) => ({ ...v, value: v.secret ? null : v.value }))
  }

  /** Like the API: a null value keeps the stored one; a variable that did not change keeps its time and author. */
  async saveProjectVariables(projectId: string, input: VariableInput[]): Promise<ProjectVariable[]> {
    this.requireProject(projectId)
    const stored = new Map((this.variables[projectId] ?? []).map((v) => [v.name, v]))
    if (!Array.isArray(input) || input.some((v) => v == null)) throw new FactoryApiError('variables_invalid')
    const next = input.map((item) => {
      const name = item.name
      let value = item.value
      if (value === null) {
        const old = stored.get(item.previous ?? name)
        if (!old || (old.secret && !item.secret)) throw new FactoryApiError('variable_value_missing', { name })
        value = old.value ?? ''
      }
      return { name, value, secret: item.secret, forAgents: item.forAgents }
    })
    const problem = validateVariables(next)
    if (problem) throw new FactoryApiError(problem.code, { name: problem.name })
    this.variables[projectId] = next
      .map((v) => {
        const old = stored.get(v.name)
        const same = old && old.value === v.value && old.secret === v.secret && old.forAgents === v.forAgents
        return same ? old : { ...v, updatedAt: Date.now(), updatedBy: 'local' }
      })
      .sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0))
    return this.getProjectVariables(projectId)
  }

  async getProjectNotifications(projectId: string): Promise<ProjectNotifications> {
    this.requireProject(projectId)
    return clone(this.notificationsView(projectId))
  }

  /** Like the API: the list is validated as a whole; an address that stays keeps who added it. */
  async saveNotificationRecipients(projectId: string, recipients: string[]): Promise<ProjectNotifications> {
    this.requireProject(projectId)
    if (!Array.isArray(recipients) || recipients.some((r) => typeof r !== 'string')) throw new FactoryApiError('recipients_invalid')
    const result = normalizeRecipients(recipients)
    if ('code' in result) throw new FactoryApiError(result.code, result.code === 'recipient_invalid' ? { address: result.address } : {})
    const stored = new Map((this.recipients[projectId] ?? []).map((r) => [r.address, r]))
    this.recipients[projectId] = result.addresses
      .map((address) => stored.get(address) ?? { address, updatedAt: this.now(), updatedBy: 'local' })
      .sort((a, b) => a.address.toLowerCase().localeCompare(b.address.toLowerCase()))
    return this.getProjectNotifications(projectId)
  }

  /** The mock sends mail from an invented mailbox: every task waiting now got its mail, if anybody is on the list. */
  private notificationsView(projectId: string): ProjectNotifications {
    const recipients = this.recipients[projectId] ?? []
    const recent: NotificationRecord[] = this.tasks
      .filter((t) => t.projectId === projectId && t.waiting)
      .sort((a, b) => b.waiting!.since - a.waiting!.since)
      .slice(0, 10)
      .map((t) => ({
        id: `n-${t.id}`,
        taskId: t.id,
        taskTitle: t.title,
        kind: t.waiting!.kind,
        status: recipients.length > 0 ? 'sent' : 'skipped',
        reason: recipients.length > 0 ? null : 'no_recipients',
        attempts: recipients.length > 0 ? 1 : 0,
        recipients: recipients.map((r) => r.address),
        createdAt: t.waiting!.since,
        finishedAt: t.waiting!.since + 15_000,
      }))
    return { enabled: true, sender: 'factory@acme.example', recipients, fallback: [], notifyTaskAuthor: true, recent }
  }

  async applyReadinessFix(projectId: string, key: string): Promise<ProjectCheck> {
    this.requireProject(projectId)
    const profile = this.profiles[projectId]
    // Only a finished check of this very profile: an older report's fix could undo a newer edit.
    const check = this.checks[projectId]
    const usable = check?.status === 'done' && check.profileVersion === profile?.version
    if (!profile || !usable || !check.items.some((i) => i.key === key && i.fix)) throw new FactoryApiError('readiness_fix_unknown', { key })
    ;(this.fixedItems[projectId] ??= new Set()).add(key)
    profile.version += 1
    this.emit({ type: 'profile_updated', projectId })
    this.startCheck(projectId)
    return clone(this.checkView(projectId))
  }

  /** The stored check with what changed since: the profile's version now, and whether the check is older. */
  private checkView(projectId: string): ProjectCheck {
    const currentVersion = this.profiles[projectId]?.version ?? 1
    const check = this.checks[projectId]
    if (!check) {
      return {
        projectId, status: 'none', verdict: null, stale: false, profileVersion: null, currentVersion, commit: null, error: null,
        requestedAt: null, startedAt: null, finishedAt: null, items: [],
      }
    }
    const ended = check.status === 'done' || check.status === 'failed'
    return { ...check, currentVersion, stale: ended && check.profileVersion !== currentVersion }
  }

  /**
   * A check already asked for or running is not asked for again: it reads the profile when it finishes. Like the API,
   * a new check starts from nothing and fills in group by group in the order the parts run.
   */
  private startCheck(projectId: string) {
    const check = this.checks[projectId]
    if (check && (check.status === 'requested' || check.status === 'running')) return
    const now = this.now()
    this.checks[projectId] = {
      ...this.checkView(projectId), status: 'running', verdict: null, stale: false, error: null,
      requestedAt: now, startedAt: now, finishedAt: null, items: [], running: CHECK_ORDER[0], checked: [],
    }
    this.emit({ type: 'project_checked', projectId })
    this.advanceCheck(projectId, 0)
  }

  /** The check finishes the group at `index` after a while and goes on with the next, then ends. */
  private advanceCheck(projectId: string, index: number) {
    this.later(() => {
      const check = this.checks[projectId]
      const profile = this.profiles[projectId]
      if (check?.status !== 'running' || !profile) return
      if (index + 1 >= CHECK_ORDER.length) {
        this.finishCheck(projectId, this.now())
        return
      }
      const group = CHECK_ORDER[index]!
      const found = readinessItems(profile, this.fixedItems[projectId] ?? new Set(), (this.recipients[projectId] ?? []).length).filter((i) => i.group === group)
      this.checks[projectId] = {
        ...check, items: [...check.items, ...found], running: CHECK_ORDER[index + 1], checked: [...(check.checked ?? []), group],
      }
      this.emit({ type: 'project_checked', projectId })
      this.advanceCheck(projectId, index + 1)
    }, this.agentDelay / CHECK_ORDER.length)
  }

  private finishCheck(projectId: string, at: number) {
    const profile = this.profiles[projectId]
    if (!profile) return
    const items = readinessItems(profile, this.fixedItems[projectId] ?? new Set(), (this.recipients[projectId] ?? []).length)
    this.checks[projectId] = {
      projectId, status: 'done', verdict: readinessVerdict(items), stale: false, profileVersion: profile.version,
      currentVersion: profile.version, commit: '4f2a9c1e07b3', error: null,
      requestedAt: at - 240_000, startedAt: at - 240_000, finishedAt: at, items,
    }
    this.emit({ type: 'project_checked', projectId })
  }

  // ---------- memory (ADR-0018) ----------
  async listMemory(projectId: string) {
    this.requireProject(projectId)
    return clone(this.facts.filter((f) => f.projectId === projectId))
  }

  async listMemoryEvents(projectId: string) {
    this.requireProject(projectId)
    return clone(this.memoryEvents.filter((e) => e.projectId === projectId).reverse())
  }

  async getTaskMemory(taskId: TaskId) {
    this.require(taskId)
    const r = this.receipts[taskId] ?? { given: [], cited: [], learned: [], dropped: [] }
    const current = (id: string) => this.facts.find((f) => f.id === id)
    const given = r.given.map((snapshot) => ({ ...snapshot, status: current(snapshot.id)?.status ?? 'retired' }))
    const learned = r.learned.map(current).filter((f): f is MemoryFact => !!f)
    return clone({ given, cited: r.cited, learned, dropped: r.dropped })
  }

  validateMemoryFact(input: MemoryFactInput): ProfileValidationError[] {
    return validateMemoryFact(input)
  }

  async addMemoryFact(projectId: string, input: MemoryFactInput) {
    this.requireProject(projectId)
    if (this.validateMemoryFact(input).length > 0) throw new FactoryApiError('fact_invalid')
    // A human adding a fact is its evidence; a link or file they give is kept next to it.
    const fact = this.newFact(projectId, input, { kind: 'manual' }, 'active', [{ kind: 'human', ref: 'added by hand' }, ...cleanEvidence(input.evidence)])
    this.logMemory({ projectId, kind: 'added', actor: 'human', factId: fact.id })
    return clone(fact)
  }

  async updateMemoryFact(id: string, input: MemoryFactInput) {
    const fact = this.requireFact(id)
    if (fact.status === 'retired') throw new FactoryApiError('fact_invalid_state', { id })
    if (this.validateMemoryFact(input).length > 0) throw new FactoryApiError('fact_invalid')
    Object.assign(fact, cleanInput(input), { updatedAt: this.now(), confirmedAt: this.now() })
    // The form sends the full evidence list: references the human removed are gone; the editor is evidence too.
    if (input.evidence) fact.evidence = mergeEvidence(cleanEvidence(input.evidence), [{ kind: 'human', ref: 'edited by hand' }])
    // A conflict against this fact was judged on the old text: flag it so the human compares again.
    this.facts.filter((f) => f.status === 'conflict' && f.conflict?.factId === id).forEach((c) => {
      c.conflict = { ...c.conflict!, change: 'target_edited' }
    })
    this.logMemory({ projectId: fact.projectId, kind: 'edited', actor: 'human', factId: id })
    return clone(fact)
  }

  async reviewMemoryFact(id: string, action: MemoryReviewAction) {
    const fact = this.requireFact(id)
    const allowed: Record<MemoryReviewAction, MemoryFact['status'][]> = {
      accept: ['conflict'], keep_existing: ['conflict'], keep_both: ['conflict'],
      confirm: ['stale'], retire: ['active', 'stale'], restore: ['retired'],
    }
    if (!allowed[action].includes(fact.status)) throw new FactoryApiError('fact_invalid_state', { id })
    const now = this.now()
    fact.updatedAt = now
    if (action === 'accept' || action === 'keep_existing' || action === 'keep_both') {
      const other = fact.conflict?.factId
      fact.conflict = undefined
      if (action === 'keep_existing') {
        fact.status = 'retired'
      } else {
        fact.status = 'active'
        fact.confirmedAt = now
      }
      this.logMemory({ projectId: fact.projectId, kind: 'resolved', actor: 'human', factId: id, resolution: action })
      // Accepting the new fact retires the one it contradicted; the new one records what it replaced.
      if (action === 'accept' && other) {
        fact.supersedes = other
        const old = this.facts.find((f) => f.id === other)
        if (old && old.status !== 'retired') {
          Object.assign(old, { status: 'retired', updatedAt: now })
          this.logMemory({ projectId: old.projectId, kind: 'retired', actor: 'human', factId: old.id })
          this.afterRetired(old, fact)
        }
      }
      return
    }
    fact.status = action === 'retire' ? 'retired' : 'active'
    if (action !== 'retire') {
      fact.staleReason = undefined
      fact.confirmedAt = now
    }
    const kinds = { confirm: 'confirmed', retire: 'retired', restore: 'restored' } as const
    this.logMemory({ projectId: fact.projectId, kind: kinds[action], actor: 'human', factId: id })
    // Restoring a replaced fact must not leave two active versions: its replacement becomes a conflict again,
    // so a human decides between them with the same three choices.
    if (action === 'restore') {
      this.facts.filter((f) => f.supersedes === fact.id && f.status === 'active').forEach((replacement) => {
        Object.assign(replacement, { status: 'conflict', supersedes: undefined, updatedAt: now,
          conflict: { factId: fact.id, note: '', change: 'target_restored' } })
        this.logMemory({ projectId: replacement.projectId, kind: 'conflict', actor: 'curator', factId: replacement.id })
      })
    }
    if (action === 'retire') this.afterRetired(fact)
  }

  async lintMemory(projectId: string) {
    this.requireProject(projectId)
    const active = this.facts.filter((f) => f.projectId === projectId && f.status === 'active')
    // Deterministic check: a fact nobody was given for half a year is suggested for removal.
    const unusedSince = (f: MemoryFact) => Math.max(f.lastGivenAt ?? 0, f.confirmedAt ?? 0, f.createdAt)
    const flagged = active.filter((f) => this.now() - unusedSince(f) > 180 * DAY_MS)
    flagged.forEach((f) => {
      f.status = 'stale'
      f.staleReason = { code: 'unused', days: Math.floor((this.now() - unusedSince(f)) / DAY_MS) }
      f.updatedAt = this.now()
      this.logMemory({ projectId, kind: 'flagged', actor: 'lint', factId: f.id })
    })
    const result = { checked: active.length, flagged: flagged.length }
    this.logMemory({ projectId, kind: 'lint', actor: 'lint', counts: result })
    return result
  }

  async exportMemoryMarkdown(projectId: string) {
    const project = this.requireProject(projectId)
    const active = this.facts.filter((f) => f.projectId === projectId && f.status === 'active')
    const areas = [...new Set(active.map((f) => f.area))].sort()
    this.logMemory({ projectId, kind: 'exported', actor: 'human' })
    return `# Memory · ${project.name}\n\n` + areas.map((area) =>
      `## ${area}\n\n` + active.filter((f) => f.area === area)
        .map((f) => `- **${f.type}** ${f.text}${f.scope.length ? ` _(${f.scope.join(', ')})_` : ''}\n  based on: ${f.evidence.map((e) => e.ref).join('; ')} <!-- ${f.id} -->`).join('\n')).join('\n\n') + '\n'
  }

  // ---------- evals ----------
  /** Every finished try of each case, oldest first, across runs: two passes in a row make a case regression. */
  private readonly evalHistory = new Map<string, boolean[]>()

  private suiteNow(caseId: string): EvalSuite {
    const history = this.evalHistory.get(caseId) ?? []
    return history.length >= 2 && history.slice(-2).every((p) => p) ? 'regression' : 'capability'
  }

  /** The dataset's cases; a run of a few of them leaves the others in it. */
  private evalCatalog: EvalPlanCase[] = []

  private evalCases(): EvalPlanCase[] {
    return this.evalCatalog
  }

  async getEvalDataset(): Promise<EvalDataset> {
    return clone({
      version: 'v1',
      tags: EVAL_TAGS,
      passK: PASS_K.k,
      cases: this.evalCases().map((c) => ({
        caseId: c.caseId, title: c.title ?? c.caseId, category: c.category, expected: c.expected, tags: c.tags ?? [],
        suite: this.suiteNow(c.caseId), passK: PASS_K.cases.includes(c.caseId), history: (this.evalHistory.get(c.caseId) ?? []).slice(-6),
      })),
    })
  }

  async startEvalRun(options: EvalStartOptions = {}): Promise<EvalRun> {
    if (options.suite && options.suite !== 'regression' && options.suite !== 'capability') throw new FactoryApiError('eval_suite_unknown', { suite: options.suite })
    const unknownTag = options.tags?.find((t) => typeof t !== 'string' || !EVAL_TAGS.includes(t))
    if (unknownTag !== undefined) throw new FactoryApiError('eval_tag_unknown', { tag: String(unknownTag) })
    if (this.evalRuns.some((r) => r.status === 'running' || r.status === 'paused')) throw new FactoryApiError('eval_running')
    const tags = options.tags?.length ? options.tags : undefined
    const chosen = this.evalCases()
      .filter((c) => !options.suite || this.suiteNow(c.caseId) === options.suite)
      .filter((c) => !tags || (c.tags ?? []).some((t) => tags.includes(t)))
    if (chosen.length === 0) throw new FactoryApiError('eval_no_cases')
    const run: EvalRun = {
      id: `run-${this.evalRuns.length + 1}`,
      datasetVersion: 'v1',
      startedAt: this.now(),
      status: 'running',
      config: 'Current factory configuration',
      cases: [],
      total: chosen.length,
      // Every case is listed from the start, pending until its turn, in the suite it is in now.
      plan: clone(chosen).map((c) => ({
        ...c, status: 'pending' as const, attempt: 1, suite: this.suiteNow(c.caseId), suiteAfter: null, tries: [],
        trials: options.passK && PASS_K.cases.includes(c.caseId) ? PASS_K.k : 1,
      })),
      suite: options.suite ?? null,
      tags: tags ?? null,
      passK: options.passK ? PASS_K.k : null,
    }
    this.evalRuns.unshift(run)
    this.emit({ type: 'eval_updated', runId: run.id })
    this.advanceEval(run)
    return clone(run)
  }

  /**
   * Adds a finished try to the case's history and series; a pass^k case that passed with tries left goes back in line
   * at once as its next attempt. True when it did.
   */
  private finishTry(run: EvalRun, planned: EvalPlanCase, result: EvalCaseResult): boolean {
    const ok = result.actual === result.expected && result.hiddenTestsPassed && result.oldTestsPassed !== false && result.mustNotChangeKept !== false
    this.evalHistory.set(planned.caseId, [...(this.evalHistory.get(planned.caseId) ?? []), ok])
    planned.tries = [...(planned.tries ?? []), { attempt: planned.attempt, actual: result.actual, passed: ok, tokens: result.tokens, minutes: result.minutes }]
    planned.suiteAfter = this.suiteNow(planned.caseId)
    if (!ok || planned.tries.length >= (planned.trials ?? 1)) return false
    planned.status = 'pending'
    planned.attempt += 1
    run.cases = run.cases.filter((c) => c.caseId !== planned.caseId)
    return true
  }

  /** A run reopened for a rerun: the cases it takes and the status it returns to. */
  private readonly evalReopened = new Map<string, { from: EvalRun['status']; only: string[] }>()
  /** The simulated run goes case by case; a pause or stop ends the chain, a resume starts a new one. */
  private readonly evalTimers = new Map<string, number>()

  /** Starts the next case of a running run now, and ends it a moment later with the previous run's result. */
  private advanceEval(run: EvalRun) {
    const generation = (this.evalTimers.get(run.id) ?? 0) + 1
    this.evalTimers.set(run.id, generation)
    const plan = run.plan ?? []
    const reopened = this.evalReopened.get(run.id)
    // A pass^k series goes on before anything else in line: its tries go in a row.
    const takes = (c: EvalPlanCase) => c.status === 'pending' && (!reopened || reopened.only.includes(c.caseId))
    const next = plan.find((c) => c.status === 'running')
      ?? plan.find((c) => takes(c) && (c.tries?.length ?? 0) > 0)
      ?? plan.find(takes)
    if (!next) {
      run.status = reopened?.from ?? 'done'
      this.evalReopened.delete(run.id)
      this.emit({ type: 'eval_updated', runId: run.id })
      return
    }
    next.status = 'running'
    this.emit({ type: 'eval_updated', runId: run.id })
    // A whole run takes about as long as before: the cases share the time.
    this.later(() => {
      if (run.status !== 'running' || this.evalTimers.get(run.id) !== generation) return
      const prev = this.evalRuns.find((r) => r.id !== run.id && r.status === 'done' && r.cases.some((c) => c.caseId === next.caseId))
      const replayed = clone(prev?.cases.find((c) => c.caseId === next.caseId))
      const result: EvalCaseResult = replayed
        ? { ...replayed, tokens: Math.round(replayed.tokens * 0.95) }
        : {
          caseId: next.caseId, category: next.category, expected: next.expected, actual: 'error', hiddenTestsPassed: false,
          tokens: 0, minutes: 0, error: 'No earlier result to replay in the mock',
        }
      run.cases = [...run.cases.filter((c) => c.caseId !== next.caseId), result]
      next.status = result.actual === 'error' ? 'error' : 'done'
      this.finishTry(run, next, result)
      this.advanceEval(run)
    }, (this.agentDelay * 1.5) / Math.max(1, plan.length))
  }

  async rerunEvalCase(runId: string, caseId: string) {
    const run = this.evalRuns.find((r) => r.id === runId)
    if (!run) throw new FactoryApiError('eval_unknown', { id: runId })
    const planned = run.plan?.find((c) => c.caseId === caseId)
    if (!planned) throw new FactoryApiError('eval_case_unknown', { id: caseId })
    const going = run.status === 'running' || run.status === 'paused'
    if (going && planned.status === 'running') throw new FactoryApiError('eval_case_running')
    if (!going && this.evalRuns.some((r) => r.status === 'running' || r.status === 'paused')) throw new FactoryApiError('eval_running')
    if (!going || planned.status !== 'pending') {
      planned.status = 'pending'
      planned.attempt += 1
      // A new series of tries: pass^k counts from here on.
      planned.tries = []
      run.cases = run.cases.filter((c) => c.caseId !== caseId)
    }
    const reopened = this.evalReopened.get(run.id)
    if (going) {
      if (reopened && !reopened.only.includes(caseId)) reopened.only.push(caseId)
      this.emit({ type: 'eval_updated', runId: run.id })
      return
    }
    // The case a stop left halfway is not going on: it starts afresh when rerun too.
    for (const stale of run.plan ?? []) {
      if (stale.status === 'running') { stale.status = 'pending'; stale.attempt += 1; stale.tries = [] }
    }
    this.evalReopened.set(run.id, { from: run.status, only: [caseId] })
    run.status = 'running'
    this.advanceEval(run)
  }

  async getEvalCaseStory(runId: string, caseId: string) {
    const run = this.evalRuns.find((r) => r.id === runId)
    if (!run) throw new FactoryApiError('eval_unknown', { id: runId })
    const result = run.cases.find((c) => c.caseId === caseId)
    if (!result) throw new FactoryApiError('eval_case_unknown', { id: caseId })
    return evalCaseStory(run.id, result)
  }

  async cancelEvalRun(id: string) {
    const run = this.evalRuns.find((r) => r.id === id)
    if (!run) throw new FactoryApiError('eval_unknown', { id })
    if (run.status !== 'running' && run.status !== 'paused') throw new FactoryApiError('eval_not_running')
    // A run reopened for a rerun gets its old status back.
    run.status = this.evalReopened.get(run.id)?.from ?? 'cancelled'
    this.evalReopened.delete(run.id)
    this.emit({ type: 'eval_updated', runId: run.id })
  }

  async pauseEvalRun(id: string) {
    const run = this.evalRuns.find((r) => r.id === id)
    if (!run) throw new FactoryApiError('eval_unknown', { id })
    if (run.status !== 'running') throw new FactoryApiError('eval_not_running')
    run.status = 'paused'
    this.emit({ type: 'eval_updated', runId: run.id })
  }

  async resumeEvalRun(id: string) {
    const run = this.evalRuns.find((r) => r.id === id)
    if (!run) throw new FactoryApiError('eval_unknown', { id })
    if (run.status !== 'paused') throw new FactoryApiError('eval_not_paused')
    run.status = 'running'
    this.advanceEval(run)
  }

  subscribe(listener: (e: LiveEvent) => void) {
    this.listeners.add(listener)
    return () => { this.listeners.delete(listener) }
  }

  // ---------- admission (ADR-0001: waiting tasks do not hold a slot) ----------
  private capacity(projectId: string) {
    return this.profiles[projectId]?.maxParallel ?? this.projects.find((p) => p.id === projectId)?.maxParallel ?? 1
  }

  private admitting = false
  private admitAgain = false
  private branchRequests = new Map<TaskId, string>()

  /**
   * The branch of a manual task at its first step, as `StepWorkspaces` chooses it (T-047): the requested name or
   * `factory/<task>`, with the first free suffix when another task of the project has it.
   */
  private chooseBranch(t: Task) {
    if (t.source !== 'manual') return
    const desired = this.branchRequests.get(t.id) ?? `factory/${t.id}`
    this.branchRequests.delete(t.id)
    const others = new Set(this.tasks.filter((x) => x !== t && x.projectId === t.projectId && x.branch).map((x) => x.branch!))
    let n = 1
    while (others.has(n === 1 ? desired : `${desired}-${n}`)) n++
    t.branch = n === 1 ? desired : `${desired}-${n}`
  }

  /**
   * Fills free slots FIFO. Re-entrant calls (pending work may itself wait or finish) are deferred
   * and replayed, so a task is never admitted from a stale snapshot.
   */
  private admit(projectId: string) {
    if (this.admitting) { this.admitAgain = true; return }
    this.admitting = true
    try {
      do {
        this.admitAgain = false
        this.admitOnce(projectId)
      } while (this.admitAgain)
    } finally {
      this.admitting = false
    }
  }

  private admitOnce(projectId: string) {
    // Tasks are prepended on creation, so reverse first: the stable sort then keeps submission order for equal timestamps.
    const queued = this.tasks.filter((t) => t.projectId === projectId && t.status === 'queued').reverse().sort((a, b) => a.createdAt - b.createdAt)
    for (const t of queued) {
      if (t.status !== 'queued') continue
      const running = this.tasks.filter((x) => x.projectId === projectId && x.status === 'running').length
      if (running >= this.capacity(projectId)) {
        const capacity = this.capacity(projectId)
        const r = t.queueReason
        if (r?.code !== 'no_free_slot' || r.running !== running || r.capacity !== capacity) {
          t.queueReason = { code: 'no_free_slot', running, capacity }
          this.touch(t)
        }
        continue
      }
      t.status = 'running'
      t.queueReason = undefined
      const pending = this.pendingOnResume.get(t.id)
      this.pendingOnResume.delete(t.id)
      if (pending) pending()
      else if (t.steps.length === 0) { this.chooseBranch(t); this.startRefinement(t) }
      else if (!t.steps.some((s) => s.state === 'running')) this.continueAfter(t, t.steps.at(-1)!)
      this.touch(t)
    }
  }

  /** A human action finished; the task needs a slot again before the agent continues. */
  private resumeWork(t: Task, work: () => void) {
    t.status = 'queued'
    t.queueReason = { code: 'waiting_for_slot' }
    this.pendingOnResume.set(t.id, work)
    this.touch(t)
    this.admit(t.projectId)
  }

  /** Runs simulated agent completion now, or keeps it for when the paused task is resumed. */
  private whenActive(taskId: TaskId, work: (t: Task) => void) {
    const t = this.find(taskId)
    if (!t || t.status === 'cancelled' || t.status === 'done') return
    if (t.status === 'running') work(t)
    else if (t.status === 'paused' || t.status === 'queued') this.pendingOnResume.set(taskId, () => work(t))
  }

  // ---------- simulated agent flows ----------
  private startRefinement(t: Task) {
    this.startStep(t, 'refinement', {}, 'Reading the task and the project code, drafting questions')
    this.later(() => this.whenActive(t.id, (cur) => {
      const s = cur.steps.findLast((x) => x.kind === 'refinement')!
      Object.assign(s, { state: 'waiting', verdict: '2 questions', tokens: 17_000 })
      this.wait(cur, {
        kind: 'answers',
        since: this.now(),
        summary: 'The agent needs clarifications before planning.',
        questions: [
          { id: 'q1', text: 'Which user roles should see the result?' },
          { id: 'q2', text: 'Is backward compatibility with the current API required?' },
        ],
      })
    }))
  }

  private startPlanning(t: Task) {
    const planning = this.startStep(t, 'planning', {}, 'Claude and Codex write a plan each; the synthesis merges them')
    this.later(() => this.whenActive(t.id, (cur) => {
      Object.assign(planning, { state: 'done', finishedAt: this.now(), tokens: 88_000, verdict: '3-step plan' })
      // ADR-0012: only manual (free-text) tasks need a human to approve the plan.
      if (cur.source !== 'manual') {
        cur.criticRound = Math.max(1, cur.criticRound)
        this.startStep(cur, 'implement', { round: cur.criticRound }, `Round ${cur.criticRound}: implementing the plan`)
        return
      }
      cur.steps.push({ ...this.newStep('plan_approval', 'Plan approval', 'human'), state: 'waiting' })
      const plan = {
        summary: `Implement “${cur.title}” with a minimal change to the existing module.`,
        steps: ['Change the model and the service', 'Add an endpoint or a parameter', 'Tests for the main and edge cases'],
        files: ['src/Domain/…', 'src/Api/…', 'tests/…'],
        risks: ['Touches the public API contract'],
      }
      // Two plans and a synthesis only when the project's profile has the second plan on (T-034).
      const settings = this.profiles[cur.projectId]?.steps.find((s) => s.kind === 'planning')
      const merged = settings?.secondPlan?.enabled
        ? {
            ...plan,
            rationale: 'Both plans change the same module; plan 2 adds the edge-case tests.',
            sources: [{ part: 'Tests for the main and edge cases', from: 'second' as const, why: 'plan 1 tested the main case only' }],
            drafts: [
              { author: 'first' as const, model: settings.model ?? '—', plan: { summary: 'Change the service and add a parameter.', steps: ['Change the model and the service', 'Add a parameter'], files: ['src/Domain/…', 'src/Api/…'], risks: [] } },
              { author: 'second' as const, model: settings.secondPlan.model, plan: { summary: 'Change the service, add a parameter and test the edges.', steps: ['Change the service', 'Add an endpoint', 'Edge-case tests'], files: ['src/Domain/…', 'tests/…'], risks: ['Touches the public API contract'] } },
            ],
          }
        : plan
      this.wait(cur, { kind: 'plan_approval', since: this.now(), summary: 'The plan is ready and waiting for approval.', plan: merged })
    }))
  }

  /** Live progression of agent and tool steps: implement → write tests → critic → acceptance → publish → done. */
  private advance(t: Task, s: StepRun) {
    const age = (this.stepAge.get(s.id) ?? 0) + 1
    this.stepAge.set(s.id, age)
    const ticks = STEP_TICKS[s.kind]
    if (!ticks || age < ticks) return
    this.stepAge.delete(s.id)
    const verdicts: Partial<Record<StepKind, string>> = { critic: 'accept', acceptance: 'all gates green', publish: 'PR opened' }
    Object.assign(s, { state: 'done', finishedAt: this.now(), verdict: verdicts[s.kind] ?? s.verdict })
    if (s.kind === 'acceptance') this.markAcceptancePassed(t.id)
    this.continueAfter(t, s)
  }

  /** The simulated retry passes: the report shows the new iteration with every gate green. */
  private markAcceptancePassed(id: TaskId) {
    const r = this.acceptance[id]
    if (!r) return
    r.iteration += 1
    const profile = this.profiles[this.find(id)?.projectId ?? '']
    const on = (kind: string) => profile?.gates.find((g) => g.kind === kind)?.enabled ?? true
    // Gates switched off in the profile are skipped, not turned green.
    r.gates = r.gates.map((g) => (!on(g.kind) ? { ...g, status: 'skipped' } : g.status === 'fail' ? { ...g, status: 'pass' } : g))
    if (on('mutation')) {
      r.escapedMutants = []
      r.mutationScore = Math.max(r.mutationScore, profile?.thresholds.mutation ?? 50)
    }
    if (on('coverage')) r.newLineCoverage = Math.max(r.newLineCoverage, profile?.thresholds.coverage ?? 80)
  }

  private continueAfter(t: Task, s: StepRun) {
    const enabled = (kind: StepKind) => this.profiles[t.projectId]?.steps.find((x) => x.kind === kind)?.enabled ?? true
    switch (s.kind) {
      case 'refinement':
        this.startPlanning(t)
        break
      case 'plan_approval':
        t.criticRound = Math.max(1, t.criticRound)
        this.startStep(t, 'implement', { round: t.criticRound }, `Round ${t.criticRound}: implementing the approved plan`)
        break
      case 'implement':
        // The factory assesses the change's risk after every step that writes code; the highest level stays (T-041).
        t.risk = combineRisk(t.risk, mockRisk(t))
        if (enabled('write_tests')) this.startStep(t, 'write_tests', { round: s.round, fix: s.fix })
        else if (enabled('critic')) this.startStep(t, 'critic', { round: s.round, fix: s.fix })
        else this.startStep(t, 'acceptance', { fix: s.fix })
        break
      case 'write_tests':
        if (enabled('critic')) this.startStep(t, 'critic', { round: s.round, fix: s.fix })
        else this.startStep(t, 'acceptance', { fix: s.fix })
        break
      case 'critic':
      case 'judge':
        this.startStep(t, 'acceptance', { fix: s.fix })
        break
      case 'acceptance':
        this.startStep(t, 'security_review', {})
        break
      case 'security_review':
        if (enabled('publish')) this.startStep(t, 'release_notes', {})
        else this.finish(t, 'done', 'branch_ready') // no PR: the branch is pushed for a human to take over
        break
      case 'release_notes':
        this.startStep(t, 'publish', {})
        break
      case 'publish': {
        const merge = this.profiles[t.projectId]?.release.merge ?? 'pr_only'
        t.prUrl = `https://example.com/${t.projectId}/pull/${++this.prSeq}`
        // A high-risk change waits for a person even under auto-merge (T-041).
        this.finish(t, 'done', mergesItself(merge, t.risk) ? 'merged' : 'pr_open')
        break
      }
      default:
        break
    }
    this.touch(t)
  }

  private startStep(t: Task, kind: StepKind, extra: { round?: number; fix?: number }, message?: string) {
    const names: Record<StepKind, string> = {
      refinement: 'Refinement', planning: 'Planning', plan_approval: 'Plan approval', implement: 'Implement', write_tests: 'Write tests',
      critic: 'Critic', judge: 'Judge', acceptance: 'Acceptance', security_review: 'Security review', release_notes: 'Release notes', publish: 'Publish PR', custom: 'Custom step',
    }
    const executor: Record<StepKind, StepRun['executor']> = {
      refinement: 'claude', planning: 'claude', plan_approval: 'human', implement: 'claude', write_tests: 'claude',
      critic: 'codex', judge: 'codex', acceptance: 'tool', security_review: 'codex', release_notes: 'claude', publish: 'tool', custom: 'claude',
    }
    const model = this.profiles[t.projectId]?.steps.find((x) => x.kind === kind)?.model
    const step: StepRun = { ...this.newStep(kind, names[kind], executor[kind], model), ...extra }
    const filesVersion = executor[kind] === 'claude' || executor[kind] === 'codex' ? this.filesVersionFor(t.projectId) : undefined
    if (filesVersion !== undefined) step.filesVersion = filesVersion

    t.steps.push(step)
    if (message) this.addLog(t.id, step.id, 'message', message)
    this.touch(t)
    return step
  }

  private wait(t: Task, waiting: NonNullable<Task['waiting']>) {
    t.status = 'waiting_human'
    t.waiting = waiting
    this.touch(t)
    this.admit(t.projectId)
  }

  private finish(t: Task, status: 'done' | 'cancelled', outcome: Task['outcome'], stopReason?: string) {
    t.status = status
    t.outcome = outcome
    // Like the real API, finishing replaces whatever STOP the task was waiting on.
    t.stopCode = undefined
    t.stopReason = stopReason
    this.pendingOnResume.delete(t.id)
    if (status === 'done') this.curate(t)
    this.touch(t)
    this.admit(t.projectId)
  }

  private tick() {
    for (const t of [...this.tasks]) {
      if (t.status !== 'running') continue
      const s = t.steps.findLast((x) => x.state === 'running')
      if (!s) continue
      s.tokens += 300 + Math.floor(Math.random() * 900)
      if (Math.random() < 0.25) this.addLog(t.id, s.id, 'tool', randomToolLine(s.kind))
      this.advance(t, s)
      this.emit({ type: 'task_updated', taskId: t.id })
    }
    this.limits.claude.fiveHour = Math.min(0.99, this.limits.claude.fiveHour + 0.0004)
    this.limits.codex.tokensToday += 400
    this.limits.claude.status = this.limits.claude.fiveHour > 0.8 ? 'near_limit' : 'allowed'
    this.emit({ type: 'limits_updated' })
  }

  private newStep(kind: StepKind, name: string, executor: StepRun['executor'], model?: string): StepRun {
    return { id: `s${++this.stepSeq}`, kind, name, executor, model, state: 'running', startedAt: this.now(), tokens: 0 }
  }

  private addLog(taskId: string, stepId: string, kind: LogLine['kind'], text: string) {
    const line: LogLine = { id: ++this.logSeq, at: this.now(), stepId, kind, text }
    ;(this.logs[taskId] ??= []).push(line)
    this.emit({ type: 'log_line', taskId, line: clone(line) })
  }

  /** Simulated agent work always finishes in a later macrotask, so callers can observe the intermediate state. */
  private later(fn: () => void, ms = this.agentDelay) {
    const handle = setTimeout(() => {
      this.timeouts.delete(handle)
      fn()
    }, Math.max(0, ms))
    this.timeouts.add(handle)
  }

  private touch(t: Task) {
    t.updatedAt = this.now()
    this.emit({ type: 'task_updated', taskId: t.id })
  }

  private find(id: TaskId) { return this.tasks.find((t) => t.id === id) }

  /** The simulated curator files the learnings of a finished task; one of them is a guess and gets dropped. */
  private curate(t: Task) {
    const n = this.curateSeq[t.projectId] = (this.curateSeq[t.projectId] ?? -1) + 1
    const pick = CURATED[n % CURATED.length]!
    this.learn(t, pick, { kind: 'agent', taskId: t.id, step: 'implement' })
  }

  /**
   * The curator's rules (ADR-0018): no evidence → dropped (a guess is not a fact); same text as an active fact →
   * merged into it; contradicts an active fact → waits for a human; otherwise applied at once.
   */
  /**
   * A STOP decision over rounds calibrates the reviewer (T-038), like the real harvest: a taken round overrules its
   * high remarks (pitfalls), a restart after the critic or the judge stopped upholds those of the last round
   * (conventions). Facts go to area Review, scoped to the remark's file.
   */
  private learnFromRounds(t: Task, action: StopAction, reason: string | undefined) {
    const rounds = t.waiting?.decision?.rounds ?? []
    const overruled = action.action === 'take_round'
    const round = overruled
      ? rounds.find((r) => r.round === action.round)
      : action.action === 'restart' && (t.stopCode === 'critic_rejected' || t.stopCode === 'judge_undecided') ? rounds.at(-1) : undefined
    if (!round) return
    const remarks = round.critic.remarks.filter((m, i, all) => m.severity === 'high' && all.findIndex((o) => o.severity === 'high' && o.text === m.text && o.file === m.file) === i)
    this.reviewDecisions.push({ taskId: t.id, remarks: remarks.length, overruled })
    for (const m of remarks.slice(0, 5)) {
      const where = m.file ? ` (\`${m.file}${m.line ? `:${m.line}` : ''}\`)` : ''
      this.learn(t, {
        type: overruled ? 'pitfall' : 'convention', area: 'Review',
        text: overruled
          ? `The reviewer rejected round ${round.round} of “${t.title}” with a high remark, and a human took that round anyway, so here it was not a defect: “${m.text}”${where}.${reason ? ` The human's reason: ${reason}` : ''}`
          : `A human rejected every round of “${t.title}” and restarted it, agreeing with the reviewer's high remark on round ${round.round}: “${m.text}”${where}.`,
        scope: m.file ? [m.file] : [],
        evidence: [{ kind: 'human', ref: `STOP decision in ${t.id}`, quote: reason ?? (action.action === 'restart' ? action.hint.trim() : m.text) }],
      }, { kind: 'human_decision', taskId: t.id })
    }
  }

  private learn(t: Task, candidate: Candidate, source: MemorySource) {
    const receipt = (this.receipts[t.id] ??= { given: [], cited: [], learned: [], dropped: [] })
    const evidence = cleanEvidence(candidate.evidence)
    // The curator keeps facts within the limit, so every stored fact can be edited and saved as is.
    const text = candidate.text.length > FACT_MAX ? `${candidate.text.slice(0, FACT_MAX - 1)}…` : candidate.text
    if (evidence.length === 0) {
      receipt.dropped.push(text)
      this.logMemory({ projectId: t.projectId, kind: 'dropped', actor: 'curator', taskId: t.id, note: text })
      return
    }
    // A contradiction outranks a duplicate: the human must see it even when a same-text fact exists elsewhere.
    const conflict = this.findConflict(t.projectId, { ...candidate, text })
    const scope = candidate.scope ?? []
    const same = !conflict && this.facts.find((f) => f.projectId === t.projectId && f.status === 'active'
      && normalize(f.text) === normalize(text) && sameScope(f.scope, scope))
    if (same) {
      Object.assign(same, { evidence: mergeEvidence(same.evidence, evidence), confirmedAt: this.now(), updatedAt: this.now() })
      receipt.learned.push(same.id)
      this.logMemory({ projectId: t.projectId, kind: 'merged', actor: 'curator', factId: same.id, taskId: t.id })
      return
    }
    const fact = this.newFact(t.projectId, { type: candidate.type, area: candidate.area, text, scope }, source, conflict ? 'conflict' : 'active', evidence)
    if (conflict) fact.conflict = conflict
    receipt.learned.push(fact.id)
    this.logMemory({ projectId: t.projectId, kind: conflict ? 'conflict' : 'learned', actor: 'curator', factId: fact.id, taskId: t.id })
  }

  /**
   * The simulated curator's contradiction check: the target named by the curator, if it is an active fact of the same
   * project; otherwise a different answer to the same question (text before “: ”) already in memory.
   */
  private findConflict(projectId: string, candidate: Candidate): MemoryFact['conflict'] {
    const active = (f: MemoryFact) => f.projectId === projectId && f.status === 'active'
    if (candidate.conflict) {
      const target = this.facts.find((f) => f.id === candidate.conflict!.factId && active(f))
      return target ? { factId: target.id, note: candidate.conflict.note } : undefined
    }
    const sep = candidate.text.indexOf(': ')
    if (sep < 0) return undefined
    const question = normalize(candidate.text.slice(0, sep))
    const other = this.facts.find((f) => active(f) && f.text.includes(': ')
      && normalize(f.text.slice(0, f.text.indexOf(': '))) === question && normalize(f.text) !== normalize(candidate.text))
    return other ? { factId: other.id, note: 'A different answer to the same question.' } : undefined
  }

  /**
   * A fact left memory: conflicts against it move to its replacement, or, with no replacement,
   * there is nothing left to contradict and the waiting fact applies.
   */
  private afterRetired(old: MemoryFact, replacement?: MemoryFact) {
    this.facts.filter((f) => f.status === 'conflict' && f.conflict?.factId === old.id && f.id !== replacement?.id).forEach((c) => {
      if (replacement) {
        c.conflict = { factId: replacement.id, note: c.conflict!.note, change: 'target_replaced', from: old.id }
        return
      }
      Object.assign(c, { status: 'active', conflict: undefined, confirmedAt: this.now(), updatedAt: this.now() })
      this.logMemory({ projectId: c.projectId, kind: 'learned', actor: 'curator', factId: c.id })
    })
  }

  private newFact(projectId: string, input: MemoryFactInput, source: MemorySource, status: MemoryFact['status'], evidence: Evidence[]): MemoryFact {
    // Own keys only: a project named `constructor` must not pick up Object.prototype members.
    const prefix = (Object.hasOwn(FACT_PREFIX, projectId) ? FACT_PREFIX[projectId] : undefined) ?? `M${projectId.replace(/[^a-z0-9]/g, '').slice(0, 2).toUpperCase()}`
    const next = Math.max(0, ...this.facts.filter((f) => f.id.startsWith(`${prefix}-`)).map((f) => Number(f.id.slice(prefix.length + 1)) || 0)) + 1
    const now = this.now()
    const fact: MemoryFact = {
      id: `${prefix}-${next}`, projectId, ...cleanInput(input), evidence, source, status,
      createdAt: now, updatedAt: now, given: 0, cited: 0,
    }
    this.facts.push(fact)
    return fact
  }

  private logMemory(e: Omit<MemoryEvent, 'id' | 'at'>) {
    this.memoryEvents.push({ id: ++this.memoryEventSeq, at: this.now(), ...e })
    this.emit({ type: 'memory_updated', projectId: e.projectId })
  }

  private requireFact(id: string) {
    const fact = this.facts.find((f) => f.id === id)
    if (!fact) throw new FactoryApiError('fact_unknown', { id })
    return fact
  }

  private requireProject(id: string) {
    const project = this.projects.find((p) => p.id === id)
    if (!project) throw new FactoryApiError('project_unknown', { id })
    return project
  }

  private require(id: TaskId) {
    const t = this.find(id)
    if (!t) throw new FactoryApiError('task_unknown', { id })
    return t
  }

  private emit(e: LiveEvent) { this.listeners.forEach((l) => l(e)) }
}

const DAY_MS = 24 * 60 * 60_000
/** The groups in the order the API's check parts run them (access, agents, then the gates' part). */
const CHECK_ORDER: readonly ReadinessGroup[] = ['access', 'notifications', 'agents', 'profile', 'security', 'build', 'gates']

const FACT_PREFIX: Record<string, string> = { 'orders-api': 'MF', 'billing-service': 'MB', 'docs-portal': 'MD' }

/** A learning a step or a human produced, before the curator decides what to do with it. */
interface Candidate {
  type: MemoryFactType
  area: string
  text: string
  scope?: string[]
  evidence: Evidence[]
  /** Set by the curator when the candidate contradicts an active fact. */
  conflict?: { factId: string; note: string }
}

/** Learnings the simulated curator files when a task finishes; the last one is a guess with nothing behind it. */
const CURATED: Candidate[] = [
  { type: 'command', area: 'Build', text: 'A clean build needs `dotnet restore --locked-mode`; without it the lock file drifts and the build gate fails.',
    evidence: [{ kind: 'log', ref: 'acceptance · build', quote: 'NU1004: The packages lock file is inconsistent' }] },
  { type: 'pitfall', area: 'Tests', text: 'Tests that touch the clock must use the injected `TimeProvider`; `DateTime.UtcNow` makes them flaky.',
    evidence: [{ kind: 'pr_comment', ref: 'review comment', quote: 'please inject TimeProvider here' }] },
  { type: 'convention', area: 'API', text: 'List endpoints return an empty array, never 404, when nothing matches the filter.',
    evidence: [{ kind: 'doc', ref: 'docs/api-guidelines.md', quote: 'An empty result is 200 with []' }] },
  { type: 'pitfall', area: 'Build', text: 'The build probably runs faster without analyzers.', evidence: [] },
]

function cleanInput(input: MemoryFactInput): Omit<MemoryFactInput, 'evidence'> {
  return { type: input.type, area: input.area.trim(), text: input.text.trim(), scope: input.scope.map((s) => s.trim()).filter(Boolean) }
}

function cleanEvidence(evidence: Evidence[] = []): Evidence[] {
  return evidence.map((e) => ({ ...e, ref: e.ref.trim(), quote: e.quote?.trim() || undefined })).filter((e) => e.ref)
}

/** Adds new evidence to a fact, skipping references it already has. */
function mergeEvidence(current: Evidence[], extra: Evidence[]): Evidence[] {
  const key = (e: Evidence) => `${e.kind}:${e.ref}`
  return [...current, ...extra.filter((e) => !current.some((c) => key(c) === key(e)))]
}

const sameScope = (a: string[], b: string[]) => [...a].sort().join('|') === [...b].sort().join('|')

const normalize = (text: string) => text.toLowerCase().replace(/[`.\s]+/g, ' ').trim()

function clone<T>(v: T): T {
  return v === undefined ? v : structuredClone(v)
}

function pseudoRandom(seedValue: number) {
  let s = seedValue % 2147483647
  if (s <= 0) s += 2147483646
  return () => (s = (s * 16807) % 2147483647) / 2147483647
}

function randomToolLine(kind: StepKind) {
  const lines: Partial<Record<StepKind, string[]>> = {
    implement: ['Read src/…/Service.cs', 'Edit src/…/Service.cs', 'Bash dotnet build', 'Bash dotnet test --filter Unit', 'Grep "TODO" src'],
    write_tests: ['Write tests/…/ServiceTests.cs', 'Bash dotnet test --filter New'],
    critic: ['exec git diff base..HEAD', 'exec rg "public" src', 'checking item 2 against the plan'],
    acceptance: ['stryker: 12/79 mutants checked', 'integration: 140/386', 'semgrep ci: 0 findings'],
    security_review: ['Read .factory-run/context/scanners.json', 'exec rg "FromSqlRaw" src', 'tracing the request body to the query'],
    release_notes: ['Read .factory-run/context/diff.patch', 'Skill factory:commit-and-pr'],
    publish: ['push the task branch', 'opening the PR'],
    refinement: ['Read README.md', 'Grep "Controller" src'],
    planning: ['Read src/Program.cs', 'Glob **/*Options.cs'],
  }
  const list = lines[kind] ?? ['…']
  return list[Math.floor(Math.random() * list.length)]!
}

/** YAML scalar: JSON strings are valid YAML and quote everything that could break the document. */
function q(v: string) {
  return JSON.stringify(v)
}

/** A skill's profile path as the profile keeps it: relative to `.factory/`, no slashes at the ends. */
const skillPath = (path: string) => profilePath(path.replace(/\\/g, '/').replace(/^\/+|\/+$/g, '')).replace(/^\/+|\/+$/g, '')

export function toYaml(p: Profile): string {
  const steps = p.steps
    .map((s) => `  ${s.kind}: { enabled: ${s.enabled}${s.model ? `, model: ${q(s.model)}` : ''}${s.effort ? `, effort: ${s.effort}` : ''}${s.kind === 'critic' ? `, max_rounds: ${p.thresholds.maxRounds}` : ''}` +
      (s.secondPlan ? `, second_plan: { enabled: ${s.secondPlan.enabled}, model: ${q(s.secondPlan.model)}${s.secondPlan.effort ? `, effort: ${s.secondPlan.effort}` : ''} }` : '') +
      (s.synthesis ? `, synthesis: { model: ${q(s.synthesis.model)}${s.synthesis.effort ? `, effort: ${s.synthesis.effort}` : ''} }` : '') + ' }')
    .join('\n')
  const custom = p.customSteps.length === 0
    ? 'custom_steps: []'
    : 'custom_steps:\n' + p.customSteps
      .map((c) => `  - name: ${q(c.name)}\n    stage: ${c.stage}\n    after: ${c.after}\n    kind: ${c.kind}\n    enabled: ${c.enabled}` +
        (c.description ? `\n    description: ${q(c.description)}` : '') +
        (c.kind === 'agent' ? `\n    model: ${q(c.model ?? 'sonnet-5.5')}\n    prompt: ${q(c.prompt ?? '')}` : `\n    run: ${q(c.run ?? '')}`))
      .join('\n')
  // Project skills are bound to steps in the repository (`.factory/skills/<name>`); the factory's own are not listed.
  const bound = new Map<string, string[]>()
  for (const s of p.steps) for (const k of s.skills ?? []) if (k.source === 'project') bound.set(`skills/${k.name}`, [...(bound.get(`skills/${k.name}`) ?? []), s.kind])
  for (const c of p.customSteps) for (const path of c.skills ?? []) bound.set(path, [...(bound.get(path) ?? []), c.name])
  const skills = bound.size === 0
    ? ''
    : 'skills:\n' + [...bound].map(([path, steps]) => `  - { path: ${q(path)}, steps: [${steps.join(', ')}] }`).join('\n') + '\n'
  // Same layout as the backend's factory.yaml (T-006): critic rounds under steps, parallelism under tasks.
  return `version: 5
tasks:
  max_parallel: ${p.maxParallel}
steps:
${steps}
acceptance:
  max_fixes: ${p.thresholds.maxFixes}
  tests:
${p.gates.filter((g) => g.group === 'tests').map((g) => `    ${g.kind}: { enabled: ${g.enabled}${g.kind === 'mutation' ? `, min_score: ${p.thresholds.mutation}` : ''}${g.kind === 'coverage' ? `, min_new_lines: ${p.thresholds.coverage}` : ''} }`).join('\n')}
  security:
${p.gates.filter((g) => g.group === 'security').map((g) => `    ${g.kind}: { enabled: ${g.enabled}${g.model ? `, model: ${q(g.model)}` : ''}${g.kind === 'policies' ? `, forbidden_paths: [${(p.forbiddenPaths ?? []).map(q).join(', ')}]` : ''} }`).join('\n')}
memory:
  budget_tokens: ${p.memory.budgetTokens}
  lint: ${p.memory.lint}
release:
  merge: ${p.release.merge}
  reviewers: [${p.release.reviewers.map(q).join(', ')}]
  branch: ${q(p.release.branch ?? DEFAULT_BRANCH_TEMPLATE)}
${custom}
${skills}`
}
