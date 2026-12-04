import { HubConnectionBuilder, HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr'
import { FactoryApiError, type ApiErrorCode, type ErrorParams } from '../errors'
import type {
  AcceptanceReport,
  DailyStat,
  EvalCaseStory,
  EvalDataset,
  EvalRun,
  EvalStartOptions,
  FactoryApi,
  FileChange,
  FileContent,
  FileIssue,
  FilesImportInput,
  FilesImportPreview,
  FilesSaveResult,
  FilesSource,
  FilesVersion,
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
  ProjectCheck,
  ProjectVariable,
  VariableInput,
  ProjectNotifications,
  Project,
  ProjectFiles,
  ProjectId,
  RepositoryInfo,
  SaveFileInput,
  SkillStepsInput,
  ReviewMetrics,
  StopAction,
  Task,
  TaskId,
  TaskMemory,
} from '../types'
import { validateMemoryFact, validateProfile } from '../../domain/validation'

/**
 * The Factory API over HTTP (T-021, T-022): REST under `/api`, live events from the SignalR hub `/api/live`.
 * Failures are problem details with `code` and `params`, thrown as {@link FactoryApiError}.
 */
export class HttpFactoryApi implements FactoryApi {
  private readonly listeners = new Set<(event: LiveEvent) => void>()
  private hub: HubConnection | undefined

  private readonly base: string
  private readonly onSignedOut: () => void

  /**
   * @param onSignedOut what to do when the API answers 401 (server mode, the sign-in ended): by default the page loads
   * again, and the factory sends the browser to Entra ID and back (T-025). Local mode never answers 401.
   */
  constructor(base = '/api', onSignedOut: () => void = signInAgain) {
    this.base = base
    this.onSignedOut = onSignedOut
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

  deleteProject(projectId: ProjectId) {
    return this.request<void>('DELETE', `/projects/${encodeURIComponent(projectId)}`)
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

  // ---------- stored project files (T-036) ----------

  getProjectFiles(projectId: ProjectId, version?: number) {
    return this.get<ProjectFiles>(`${this.files(projectId)}${version === undefined ? '' : `?version=${version}`}`)
  }

  listFilesVersions(projectId: ProjectId) {
    return this.get<FilesVersion[]>(`${this.files(projectId)}/versions`)
  }

  getFilesChanges(projectId: ProjectId, version: number) {
    return this.get<FileChange[]>(`${this.files(projectId)}/versions/${version}/changes`)
  }

  getFileContent(projectId: ProjectId, path: string, version?: number) {
    const query = new URLSearchParams({ path })
    if (version !== undefined) query.set('version', String(version))
    return this.get<FileContent>(`${this.files(projectId)}/content?${query}`)
  }

  /** The new version, or the blocking issues (422) that kept it from being saved. */
  async saveFile(projectId: ProjectId, input: SaveFileInput): Promise<FilesSaveResult> {
    return this.saveResult(await this.fetch('PUT', `${this.files(projectId)}/content`, input))
  }

  async deleteFile(projectId: ProjectId, path: string, baseVersion: number): Promise<FilesSaveResult> {
    const query = new URLSearchParams({ path, baseVersion: String(baseVersion) })
    return this.saveResult(await this.fetch('DELETE', `${this.files(projectId)}?${query}`))
  }

  /** An import that cannot be applied comes back as its preview (422), without a version. */
  async importFiles(projectId: ProjectId, input: FilesImportInput): Promise<FilesImportPreview> {
    const response = await this.fetch('POST', `${this.files(projectId)}/import`, input)
    if (response.status === 422) return (await response.json()) as FilesImportPreview
    await this.check(response)
    return (await response.json()) as FilesImportPreview
  }

  async exportFilesZip(projectId: ProjectId, version?: number) {
    const response = await this.fetch('GET', `${this.files(projectId)}/export${version === undefined ? '' : `?version=${version}`}`)
    await this.check(response)
    return response.blob()
  }

  async setFilesSource(projectId: ProjectId, source: FilesSource) {
    await this.request('PUT', `${this.files(projectId)}/source`, { source })
  }

  async bindSkillSteps(projectId: ProjectId, input: SkillStepsInput): Promise<ProfileValidationError[]> {
    const response = await this.fetch('PUT', `${this.files(projectId)}/skill-steps`, input)
    if (response.status === 422) return (await response.json()) as ProfileValidationError[]
    await this.check(response)
    return []
  }

  private files(projectId: ProjectId) {
    return `/projects/${encodeURIComponent(projectId)}/files`
  }

  private async saveResult(response: Response): Promise<FilesSaveResult> {
    if (response.status === 422) return { issues: (await response.json()) as FileIssue[] }
    await this.check(response)
    return { version: (await response.json()) as FilesVersion }
  }

  // ---------- readiness check (T-035) ----------

  getProjectCheck(projectId: ProjectId) {
    return this.get<ProjectCheck>(`/projects/${encodeURIComponent(projectId)}/check`)
  }

  /** 202 without a body: the check as it stands is read after it. */
  async getProjectVariables(projectId: ProjectId) {
    return this.request<ProjectVariable[]>('GET', `/projects/${encodeURIComponent(projectId)}/variables`)
  }

  async saveProjectVariables(projectId: ProjectId, variables: VariableInput[]) {
    return this.request<ProjectVariable[]>('PUT', `/projects/${encodeURIComponent(projectId)}/variables`, { variables })
  }

  // ---------- notifications (T-014) ----------

  async getProjectNotifications(projectId: ProjectId) {
    return this.request<ProjectNotifications>('GET', `/projects/${encodeURIComponent(projectId)}/notifications`)
  }

  async saveNotificationRecipients(projectId: ProjectId, recipients: string[]) {
    return this.request<ProjectNotifications>('PUT', `/projects/${encodeURIComponent(projectId)}/notifications`, { recipients })
  }

  async runProjectCheck(projectId: ProjectId) {
    await this.request('POST', `/projects/${encodeURIComponent(projectId)}/check`)
    return this.getProjectCheck(projectId)
  }

  /** 422 when the fixed profile is not valid: its field errors become one message. */
  async applyReadinessFix(projectId: ProjectId, key: string) {
    const response = await this.fetch('POST', `/projects/${encodeURIComponent(projectId)}/check/fix`, { key })
    if (response.status === 422) {
      const errors = (await response.json()) as ProfileValidationError[]
      throw new FactoryApiError('readiness_fix_invalid', { errors: errors.map((e) => `${e.path}: ${e.code}`).join('; ') })
    }
    await this.check(response)
    return (await response.json()) as ProjectCheck
  }

  // ---------- project memory (T-031) ----------

  listMemory(projectId: ProjectId) {
    return this.get<MemoryFact[]>(`/projects/${encodeURIComponent(projectId)}/memory`)
  }

  listMemoryEvents(projectId: ProjectId) {
    return this.get<MemoryEvent[]>(`/projects/${encodeURIComponent(projectId)}/memory/events`)
  }

  getTaskMemory(taskId: TaskId) {
    return this.get<TaskMemory>(`/tasks/${encodeURIComponent(taskId)}/memory`)
  }

  validateMemoryFact(input: MemoryFactInput): ProfileValidationError[] {
    return validateMemoryFact(input)
  }

  addMemoryFact(projectId: ProjectId, input: MemoryFactInput) {
    return this.send<MemoryFact>('POST', `/projects/${encodeURIComponent(projectId)}/memory`, input)
  }

  updateMemoryFact(id: string, input: MemoryFactInput) {
    return this.send<MemoryFact>('PUT', `/memory/${encodeURIComponent(id)}`, input)
  }

  async reviewMemoryFact(id: string, action: MemoryReviewAction) {
    await this.request('POST', `/memory/${encodeURIComponent(id)}/review`, { action })
  }

  /** Checks the project memory now (T-032): flagged facts become stale and wait for review. */
  lintMemory(projectId: ProjectId) {
    return this.request<{ checked: number; flagged: number }>('POST', `/projects/${encodeURIComponent(projectId)}/memory/lint`)
  }

  async exportMemoryMarkdown(projectId: ProjectId) {
    const response = await this.fetch('GET', `/projects/${encodeURIComponent(projectId)}/memory/export`)
    await this.check(response)
    return response.text()
  }

  // ---------- evals (T-027) ----------

  listEvalRuns() {
    return this.get<EvalRun[]>('/evals')
  }

  startEvalRun(options?: EvalStartOptions) {
    return this.request<EvalRun>('POST', '/evals', options)
  }

  getEvalDataset() {
    return this.get<EvalDataset>('/evals/dataset')
  }

  cancelEvalRun(id: string) {
    return this.request<void>('POST', `/evals/${encodeURIComponent(id)}/cancel`)
  }

  pauseEvalRun(id: string) {
    return this.request<void>('POST', `/evals/${encodeURIComponent(id)}/pause`)
  }

  resumeEvalRun(id: string) {
    return this.request<void>('POST', `/evals/${encodeURIComponent(id)}/resume`)
  }

  rerunEvalCase(runId: string, caseId: string) {
    return this.request<void>('POST', `/evals/${encodeURIComponent(runId)}/cases/${encodeURIComponent(caseId)}/rerun`)
  }

  getEvalCaseStory(runId: string, caseId: string) {
    return this.get<EvalCaseStory>(`/evals/${encodeURIComponent(runId)}/cases/${encodeURIComponent(caseId)}`)
  }

  getReviewMetrics(days: number, projectId?: ProjectId) {
    const query = new URLSearchParams({ days: String(days) })
    if (projectId) query.set('projectId', projectId)
    return this.get<ReviewMetrics>(`/review-metrics?${query}`)
  }

  // ---------- not served yet: daily statistics ----------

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
    } catch (error) {
      // Negotiation refused: the server-mode sign-in ended, the page signs in again (T-025).
      if ((error as { statusCode?: number } | undefined)?.statusCode === 401) this.onSignedOut()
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

  private async fetch(method: string, path: string, body?: unknown) {
    const response = await fetch(`${this.base}${path}`, {
      method,
      headers: body === undefined ? { Accept: 'application/json' } : { Accept: 'application/json', 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body),
    })
    if (response.status === 401) {
      this.onSignedOut()
      throw new FactoryApiError('signed_out')
    }

    return response
  }

  /** A failed answer as the UI's error: the problem's code and params, or a generic code for anything else. */
  private async check(response: Response) {
    if (response.ok) return
    // The factory's sign-in lets this user in, but not into this factory (server mode: not in the allowed group).
    let code: ApiErrorCode = response.status === 403 ? 'access_denied' : 'server_error'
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

const SignInAgainKey = 'factory.signInAgainAt'

/**
 * Loads the page again so the factory signs the user in (server mode). Not more than once a minute: when the sign-in
 * does not help, the error stays on screen instead of reloading the page in a loop.
 */
export function signInAgain(now = Date.now(), storage: Storage = sessionStorage, reload: () => void = () => window.location.reload()) {
  const last = Number(storage.getItem(SignInAgainKey) ?? 0)
  if (now - last < 60_000) return
  storage.setItem(SignInAgainKey, String(now))
  reload()
}
