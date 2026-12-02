import { HubConnectionBuilder, HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr'
import { FactoryApiError, type ApiErrorCode, type ErrorParams } from '../errors'
import type {
  AcceptanceReport,
  DailyStat,
  EvalRun,
  FactoryApi,
  Limits,
  LiveEvent,
  LogLine,
  MemoryEvent,
  MemoryFact,
  MemoryFactInput,
  MemoryReviewAction,
  NewProjectInput,
  NewTaskInput,
  Profile,
  ProfileValidationError,
  Project,
  ProjectId,
  RepositoryInfo,
  StopAction,
  Task,
  TaskId,
  TaskMemory,
} from '../types'
import { validateMemoryFact, validateProfile } from '../../domain/validation'

/**
 * The Factory API over HTTP (T-021, T-022): REST under `/api`, live events from the SignalR hub `/api/live`.
 * Failures are problem details with `code` and `params`, thrown as {@link FactoryApiError}. Project memory and evals
 * are not served yet (T-031, T-027): their lists are empty and their actions answer `not_available`.
 */
export class HttpFactoryApi implements FactoryApi {
  private readonly listeners = new Set<(event: LiveEvent) => void>()
  private hub: HubConnection | undefined

  private readonly base: string

  constructor(base = '/api') {
    this.base = base
  }

  listProjects() {
    return this.get<Project[]>('/projects')
  }

  inspectRepository(repoUrl: string) {
    return this.send<RepositoryInfo>('POST', '/projects/inspect', { repoUrl })
  }

  createProject(input: NewProjectInput) {
    return this.send<Project>('POST', '/projects', input)
  }

  listTasks() {
    return this.get<Task[]>('/tasks')
  }

  async getTask(id: TaskId) {
    try {
      return await this.get<Task>(`/tasks/${encodeURIComponent(id)}`)
    } catch (e) {
      if (e instanceof FactoryApiError && e.code === 'task_unknown') return undefined
      throw e
    }
  }

  getLogs(id: TaskId) {
    return this.get<LogLine[]>(`/tasks/${encodeURIComponent(id)}/logs`)
  }

  async getAcceptance(id: TaskId) {
    const report = await this.request<AcceptanceReport | undefined>('GET', `/tasks/${encodeURIComponent(id)}/acceptance`)
    return report ?? undefined
  }

  getLimits() {
    return this.get<Limits>('/limits')
  }

  createTask(input: NewTaskInput) {
    return this.send<Task>('POST', '/tasks', input)
  }

  answerQuestions(id: TaskId, answers: Record<string, string>, stepId?: string) {
    return this.action(id, 'answers', { answers, stepId })
  }

  approvePlan(id: TaskId, stepId?: string) {
    return this.action(id, 'plan/approve', { stepId })
  }

  requestPlanChanges(id: TaskId, comment: string, stepId?: string) {
    return this.action(id, 'plan/changes', { comment, stepId })
  }

  resolveStop(id: TaskId, action: StopAction) {
    return this.action(id, 'stop', action)
  }

  pauseTask(id: TaskId) {
    return this.action(id, 'pause')
  }

  resumeTask(id: TaskId) {
    return this.action(id, 'resume')
  }

  cancelTask(id: TaskId) {
    return this.action(id, 'cancel')
  }

  getProfile(projectId: ProjectId) {
    return this.get<Profile>(`/projects/${encodeURIComponent(projectId)}/profile`)
  }

  validateProfile(profile: Profile): ProfileValidationError[] {
    return validateProfile(profile)
  }

  /** The API checks the profile again: field errors come back as a list (422), not as a failure. */
  async saveProfile(profile: Profile): Promise<ProfileValidationError[]> {
    const local = validateProfile(profile)
    if (local.length > 0) return local
    const response = await this.fetch('PUT', `/projects/${encodeURIComponent(profile.projectId)}/profile`, profile)
    if (response.status === 422) return (await response.json()) as ProfileValidationError[]
    await this.check(response)
    return []
  }

  async importProfileFromRepo(projectId: ProjectId) {
    await this.request('POST', `/projects/${encodeURIComponent(projectId)}/profile/import`)
  }

  async exportProfileYaml(projectId: ProjectId) {
    const response = await this.fetch('GET', `/projects/${encodeURIComponent(projectId)}/profile/yaml`)
    await this.check(response)
    return response.text()
  }

  // ---------- not served yet: project memory (T-031), evals (T-027), daily statistics ----------

  async listMemory(): Promise<MemoryFact[]> {
    return []
  }

  async listMemoryEvents(): Promise<MemoryEvent[]> {
    return []
  }

  async getTaskMemory(): Promise<TaskMemory> {
    return { given: [], cited: [], learned: [], dropped: [] }
  }

  validateMemoryFact(input: MemoryFactInput): ProfileValidationError[] {
    return validateMemoryFact(input)
  }

  addMemoryFact(_projectId: ProjectId, _input: MemoryFactInput): Promise<MemoryFact> {
    return Promise.reject(new FactoryApiError('not_available'))
  }

  updateMemoryFact(_id: string, _input: MemoryFactInput): Promise<MemoryFact> {
    return Promise.reject(new FactoryApiError('not_available'))
  }

  reviewMemoryFact(_id: string, _action: MemoryReviewAction): Promise<void> {
    return Promise.reject(new FactoryApiError('not_available'))
  }

  lintMemory(_projectId: ProjectId): Promise<{ checked: number; flagged: number }> {
    return Promise.reject(new FactoryApiError('not_available'))
  }

  async exportMemoryMarkdown(): Promise<string> {
    return ''
  }

  async listEvalRuns(): Promise<EvalRun[]> {
    return []
  }

  startEvalRun(): Promise<EvalRun> {
    return Promise.reject(new FactoryApiError('not_available'))
  }

  async getDailyStats(): Promise<DailyStat[]> {
    return []
  }

  // ---------- live events ----------

  /** One hub connection for all listeners, opened with the first and closed with the last. */
  subscribe(listener: (event: LiveEvent) => void): () => void {
    this.listeners.add(listener)
    if (!this.hub) {
      const hub = new HubConnectionBuilder()
        .withUrl(`${this.base}/live`)
        .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (retry) => Math.min(30_000, 1_000 * 2 ** Math.min(retry.previousRetryCount, 5)) })
        .configureLogging(LogLevel.Warning)
        .build()
      hub.on('event', (event: LiveEvent) => this.emit(event))
      // Events sent while the connection was down are lost: every query reloads.
      hub.onreconnected(() => this.emit({ type: 'limits_updated' }))
      this.hub = hub
      void this.start(hub)
    }

    clearTimeout(this.closing)
    return () => {
      this.listeners.delete(listener)
      if (this.listeners.size > 0) return
      // Closed a moment later: a listener that comes right back (React's strict mode remounts) keeps the connection.
      clearTimeout(this.closing)
      this.closing = setTimeout(() => {
        if (this.listeners.size > 0 || !this.hub) return
        const hub = this.hub
        this.hub = undefined
        void hub.stop()
      }, 1_000)
    }
  }

  private closing: ReturnType<typeof setTimeout> | undefined

  private emit(event: LiveEvent) {
    for (const listener of [...this.listeners]) listener(event)
  }

  /** The first connection retries too: the API may still be starting when the page loads. */
  private async start(hub: HubConnection, attempt = 0): Promise<void> {
    if (this.hub !== hub) return
    try {
      await hub.start()
      // What happened between the page's first reads and the connection is not on the hub: everything reloads once.
      this.emit({ type: 'limits_updated' })
    } catch {
      if (this.hub === hub && hub.state === HubConnectionState.Disconnected) {
        setTimeout(() => void this.start(hub, attempt + 1), Math.min(30_000, 1_000 * 2 ** Math.min(attempt, 5)))
      }
    }
  }

  // ---------- HTTP ----------

  private get<T>(path: string) {
    return this.request<T>('GET', path)
  }

  private send<T>(method: 'POST' | 'PUT', path: string, body: unknown) {
    return this.request<T>(method, path, body)
  }

  private async action(id: TaskId, path: string, body?: unknown) {
    await this.request('POST', `/tasks/${encodeURIComponent(id)}/${path}`, body)
  }

  private async request<T>(method: string, path: string, body?: unknown): Promise<T> {
    const response = await this.fetch(method, path, body)
    await this.check(response)
    if (response.status === 204 || response.status === 202) return undefined as T
    return (await response.json()) as T
  }

  private fetch(method: string, path: string, body?: unknown) {
    return fetch(`${this.base}${path}`, {
      method,
      headers: body === undefined ? { Accept: 'application/json' } : { Accept: 'application/json', 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body),
    })
  }

  /** A failed answer as the UI's error: the problem's code and params, or a generic code for anything else. */
  private async check(response: Response) {
    if (response.ok) return
    let code: ApiErrorCode = 'server_error'
    let params: ErrorParams = {}
    try {
      const problem = (await response.json()) as { code?: string; params?: ErrorParams }
      if (problem.code) code = (problem.code === 'internal_error' ? 'server_error' : problem.code) as ApiErrorCode
      params = problem.params ?? {}
    } catch {
      // Not a problem body (a proxy error page): the generic code stands.
    }

    throw new FactoryApiError(code, params)
  }
}
