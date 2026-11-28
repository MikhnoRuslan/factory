// In-memory implementation of the Factory API contract with simulated live updates.
import type {
  AcceptanceReport,
  CustomStep,
  DailyStat,
  EvalRun,
  FactoryApi,
  Limits,
  LiveEvent,
  LogLine,
  NewProjectInput,
  NewTaskInput,
  RepositoryInfo,
  Profile,
  ProfileValidationError,
  Project,
  StepKind,
  StepRun,
  StopAction,
  Task,
  TaskId,
} from '../types'
import { defaultProfile, seed } from './seed'
import { projectNameError } from '../../domain/project'
import { anchorsOf } from '../../domain/profile'
import { FactoryApiError } from '../errors'

const STEP_KINDS: StepKind[] = ['refinement', 'planning', 'plan_approval', 'implement', 'write_tests', 'critic', 'judge', 'acceptance', 'publish', 'custom']

/** Ticks (seconds in live mode) a step takes before the simulation completes it. */
const STEP_TICKS: Partial<Record<StepKind, number>> = { implement: 18, write_tests: 10, critic: 9, acceptance: 22, publish: 4 }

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
  private readonly evalRuns: EvalRun[]
  private readonly listeners = new Set<(e: LiveEvent) => void>()
  private readonly limits: Limits = { claude: { fiveHour: 0.38, sevenDay: 0.18, status: 'allowed' }, codex: { tokensToday: 1_200_000 } }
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

  // ---------- projects ----------
  /**
   * Simulated repository lookup. Mock rules: names containing "private" are unreachable,
   * names containing "legacy" or "new" have no `.factory/` and no `AGENTS.md`.
   */
  async inspectRepository(repoUrl: string): Promise<RepositoryInfo> {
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
    if (fromRepo) {
      // Simulated import of .factory/factory.yaml: the repository sets its own thresholds and reviewers.
      profile.thresholds.coverage = 85
      profile.release.reviewers = ['team-lead']
    }
    this.projects.push(project)
    this.profiles[id] = profile
    this.emit({ type: 'profile_updated', projectId: id })
    return clone(project)
  }

  // ---------- commands ----------
  async createTask(input: NewTaskInput): Promise<Task> {
    if (!this.projects.some((p) => p.id === input.projectId)) throw new FactoryApiError('project_unknown', { id: input.projectId })
    if (input.title.trim().length === 0) throw new FactoryApiError('title_required')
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
    }
    this.tasks.unshift(task)
    this.admit(task.projectId)
    this.touch(task)
    return clone(task)
  }

  async answerQuestions(id: TaskId, answers: Record<string, string>) {
    const t = this.require(id)
    if (t.waiting?.kind !== 'answers') throw new FactoryApiError('invalid_state', { id })
    t.waiting.questions?.forEach((q) => (q.answer = answers[q.id] ?? ''))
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
    t.waiting = undefined
    if (action.action === 'cancel') {
      this.finish(t, 'cancelled', 'cancelled', 'cancelled by a human after STOP')
      return
    }
    t.steps.push({ ...this.newStep('judge', 'Human decision', 'human'), state: 'done', finishedAt: now,
      verdict: action.action === 'take_round' ? `took round ${action.round}` : 'restart with a hint' })
    if (action.action === 'take_round') {
      t.criticRound = action.round
      this.resumeWork(t, () => this.startStep(t, 'acceptance', {}, `Acceptance of round ${action.round}`))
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
    return clone(p)
  }

  validateProfile(profile: Profile): ProfileValidationError[] {
    const errors: ProfileValidationError[] = []
    const range = (path: string, v: number, min: number, max: number) => {
      if (!Number.isFinite(v) || v < min || v > max) errors.push({ path, code: 'range', params: { min, max } })
    }
    // A threshold of a disabled gate is not used, so it must not block saving.
    const gateOn = (kind: string) => profile.gates.find((g) => g.kind === kind)?.enabled ?? true
    if (gateOn('mutation')) range('thresholds.mutation', profile.thresholds.mutation, 0, 100)
    if (gateOn('coverage')) range('thresholds.coverage', profile.thresholds.coverage, 0, 100)
    range('thresholds.maxRounds', profile.thresholds.maxRounds, 1, 5)
    range('thresholds.maxFixes', profile.thresholds.maxFixes, 0, 5)
    range('maxParallel', profile.maxParallel, 1, 5)
    profile.gates.forEach((g, i) => {
      if ((g.mandatory || g.group === 'security') && !g.enabled) errors.push({ path: `gates[${i}].enabled`, code: 'gate_mandatory', params: { gate: g.kind } })
    })
    profile.steps.forEach((s, i) => {
      if (s.fundamental && !s.enabled) errors.push({ path: `steps[${i}].enabled`, code: 'fundamental_step', params: { step: s.name } })
    })
    // Reviewers only matter when the PR is published.
    const publishOn = profile.steps.find((s) => s.kind === 'publish')?.enabled ?? true
    if (publishOn) profile.release.reviewers.forEach((r, i) => {
      if (!/^[A-Za-z0-9][A-Za-z0-9_.-]*$/.test(r)) errors.push({ path: `release.reviewers[${i}]`, code: 'reviewer_login', params: { login: r } })
    })
    const names = new Set<string>()
    profile.customSteps.forEach((c: CustomStep, i) => {
      const at = `customSteps[${i}]`
      if (!c.name.trim()) errors.push({ path: `${at}.name`, code: 'name_required' })
      else if (!/^[a-z0-9][a-z0-9-]*$/.test(c.name)) errors.push({ path: `${at}.name`, code: 'name_format' })
      else if (names.has(c.name)) errors.push({ path: `${at}.name`, code: 'name_unique' })
      names.add(c.name)
      if (!STEP_KINDS.includes(c.after) || c.after === 'custom') errors.push({ path: `${at}.after`, code: 'unknown_step' })
      else if (!anchorsOf(c.stage).includes(c.after)) errors.push({ path: `${at}.after`, code: 'after_outside_stage' })
      if (c.kind === 'agent' && !c.prompt?.trim()) errors.push({ path: `${at}.prompt`, code: 'prompt_required' })
      if (c.kind === 'command' && !c.run?.trim()) errors.push({ path: `${at}.run`, code: 'command_required' })
    })
    return errors
  }

  async saveProfile(profile: Profile): Promise<ProfileValidationError[]> {
    const errors = this.validateProfile(profile)
    if (errors.length > 0) return errors
    const current = this.profiles[profile.projectId]
    if (!current) return [{ path: 'projectId', code: 'project_unknown' }]
    this.profiles[profile.projectId] = { ...clone(profile), version: current.version + 1, repoChange: current.repoChange }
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
  }

  async exportProfileYaml(projectId: string) {
    return toYaml(await this.getProfile(projectId))
  }

  // ---------- evals ----------
  async startEvalRun(): Promise<EvalRun> {
    if (this.evalRuns.some((r) => r.status === 'running')) throw new FactoryApiError('eval_running')
    const prev = this.evalRuns.find((r) => r.status === 'done')
    const run: EvalRun = {
      id: `run-${this.evalRuns.length + 1}`,
      datasetVersion: 'v1',
      startedAt: this.now(),
      status: 'running',
      config: 'Current factory configuration',
      cases: [],
    }
    this.evalRuns.unshift(run)
    this.emit({ type: 'eval_updated', runId: run.id })
    this.later(() => {
      run.status = 'done'
      run.cases = clone(prev?.cases ?? []).map((c) => ({ ...c, tokens: Math.round(c.tokens * 0.95) }))
      this.emit({ type: 'eval_updated', runId: run.id })
    }, this.agentDelay * 1.5)
    return clone(run)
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
      else if (t.steps.length === 0) this.startRefinement(t)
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
    const planning = this.startStep(t, 'planning', {}, 'Drafting the plan; Codex prepares an alternative')
    this.later(() => this.whenActive(t.id, (cur) => {
      Object.assign(planning, { state: 'done', finishedAt: this.now(), tokens: 88_000, verdict: '3-step plan' })
      // ADR-0012: only manual (free-text) tasks need a human to approve the plan.
      if (cur.source !== 'manual') {
        cur.criticRound = Math.max(1, cur.criticRound)
        this.startStep(cur, 'implement', { round: cur.criticRound }, `Round ${cur.criticRound}: implementing the plan`)
        return
      }
      cur.steps.push({ ...this.newStep('plan_approval', 'Plan approval', 'human'), state: 'waiting' })
      this.wait(cur, {
        kind: 'plan_approval',
        since: this.now(),
        summary: 'The plan is ready and waiting for approval.',
        plan: {
          summary: `Implement “${cur.title}” with a minimal change to the existing module.`,
          steps: ['Change the model and the service', 'Add an endpoint or a parameter', 'Tests for the main and edge cases'],
          files: ['src/Domain/…', 'src/Api/…', 'tests/…'],
          risks: ['Touches the public API contract'],
        },
      })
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
        if (enabled('publish')) this.startStep(t, 'publish', {})
        else this.finish(t, 'done', 'branch_ready') // no PR: the branch is pushed for a human to take over
        break
      case 'publish': {
        const merge = this.profiles[t.projectId]?.release.merge ?? 'pr_only'
        t.prUrl = `https://example.com/${t.projectId}/pull/${++this.prSeq}`
        this.finish(t, 'done', merge === 'auto_merge' ? 'merged' : 'pr_open')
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
      critic: 'Critic', judge: 'Judge', acceptance: 'Acceptance', publish: 'Publish PR', custom: 'Custom step',
    }
    const executor: Record<StepKind, StepRun['executor']> = {
      refinement: 'claude', planning: 'claude', plan_approval: 'human', implement: 'claude', write_tests: 'claude',
      critic: 'codex', judge: 'codex', acceptance: 'tool', publish: 'tool', custom: 'claude',
    }
    const model = this.profiles[t.projectId]?.steps.find((x) => x.kind === kind)?.model
    const step: StepRun = { ...this.newStep(kind, names[kind], executor[kind], model), ...extra }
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
    if (stopReason) t.stopReason = stopReason
    this.pendingOnResume.delete(t.id)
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

  private require(id: TaskId) {
    const t = this.find(id)
    if (!t) throw new FactoryApiError('task_unknown', { id })
    return t
  }

  private emit(e: LiveEvent) { this.listeners.forEach((l) => l(e)) }
}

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
    publish: ['push factory/<task>', 'opening the PR'],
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

export function toYaml(p: Profile): string {
  const steps = p.steps
    .map((s) => `  ${s.kind}: { enabled: ${s.enabled}${s.model ? `, model: ${q(s.model)}` : ''}${s.effort ? `, effort: ${s.effort}` : ''} }`)
    .join('\n')
  const custom = p.customSteps.length === 0
    ? 'custom_steps: []'
    : 'custom_steps:\n' + p.customSteps
      .map((c) => `  - name: ${q(c.name)}\n    stage: ${c.stage}\n    after: ${c.after}\n    kind: ${c.kind}\n    enabled: ${c.enabled}` +
        (c.description ? `\n    description: ${q(c.description)}` : '') +
        (c.kind === 'agent' ? `\n    model: ${q(c.model ?? 'sonnet-5.5')}\n    prompt: ${q(c.prompt ?? '')}` : `\n    run: ${q(c.run ?? '')}`))
      .join('\n')
  return `version: 1
steps:
${steps}
acceptance:
  max_fixes: ${p.thresholds.maxFixes}
  tests:
${p.gates.filter((g) => g.group === 'tests').map((g) => `    ${g.kind}: { enabled: ${g.enabled}${g.kind === 'mutation' ? `, min_score: ${p.thresholds.mutation}` : ''}${g.kind === 'coverage' ? `, min_new_lines: ${p.thresholds.coverage}` : ''} }`).join('\n')}
  security:
${p.gates.filter((g) => g.group === 'security').map((g) => `    ${g.kind}: { enabled: ${g.enabled}${g.model ? `, model: ${q(g.model)}` : ''} }`).join('\n')}
critic:
  max_rounds: ${p.thresholds.maxRounds}
tasks:
  max_parallel: ${p.maxParallel}
release:
  merge: ${p.release.merge}
  reviewers: [${p.release.reviewers.map(q).join(', ')}]
${custom}
`
}
