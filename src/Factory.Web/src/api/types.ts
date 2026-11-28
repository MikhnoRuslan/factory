// Factory API contract. The mock implements it today; the real Factory API (T-021) will serve the same shapes.

export type ProjectId = string
export type TaskId = string

export type Scm = 'github' | 'bitbucket'
export type MergePolicy = 'pr_only' | 'auto_merge'
export type TaskSource = 'manual' | 'jira' | 'github'
export type Executor = 'claude' | 'codex' | 'tool' | 'human' | 'orchestrator'

export interface Project {
  id: ProjectId
  name: string
  color: string
  scm: Scm
  mergePolicy: MergePolicy
  maxParallel: number
  repoUrl: string
  defaultBranch: string
}

/** What the factory found in a repository before connecting it (ADR-0009, ADR-0013). */
export interface RepositoryInfo {
  repoUrl: string
  scm: Scm
  /** Suggested project name: the repository name. */
  name: string
  defaultBranch: string
  branches: string[]
  /** `.factory/factory.yaml` exists: its profile is imported instead of the default one. */
  hasFactoryProfile: boolean
  /** `AGENTS.md` in the repository root, passed to agents as rules (ADR-0010). */
  hasAgentsMd: boolean
}

export interface NewProjectInput {
  repoUrl: string
  name: string
  color: string
  defaultBranch: string
  /** `repo` imports `.factory/` from the repository; `default` creates the factory's default profile. */
  profileSource: 'repo' | 'default'
  mergePolicy: MergePolicy
  maxParallel: number
}

/** Why a task waits in the queue; the UI renders it in the current language. */
export type QueueReason = { code: 'no_free_slot'; running: number; capacity: number } | { code: 'waiting_for_slot' }

export type TaskStatus = 'queued' | 'running' | 'waiting_human' | 'paused' | 'done' | 'stopped' | 'cancelled'

export type StepKind =
  | 'refinement'
  | 'planning'
  | 'plan_approval'
  | 'implement'
  | 'write_tests'
  | 'critic'
  | 'judge'
  | 'acceptance'
  | 'publish'
  | 'custom'

export type StepState = 'todo' | 'running' | 'done' | 'waiting' | 'failed' | 'skipped'

export interface StepRun {
  id: string
  kind: StepKind
  name: string
  executor: Executor
  model?: string
  state: StepState
  round?: number
  fix?: number
  startedAt?: number
  finishedAt?: number
  tokens: number
  verdict?: string
}

export type WaitingKind = 'answers' | 'plan_approval' | 'stop' | 'pr_review'

export interface Question {
  id: string
  text: string
  answer?: string
}

export interface Plan {
  summary: string
  steps: string[]
  files: string[]
  risks: string[]
  alternative?: { summary: string; differences: string[] }
}

export interface Remark {
  severity: 'high' | 'medium' | 'low'
  text: string
  file?: string
  line?: number
}

export interface RoundSummary {
  round: number
  commit: string
  added: number
  removed: number
  diff: string
  critic: { verdict: 'accept' | 'reject'; remarks: Remark[] }
}

export interface DecisionContext {
  reason: string
  rounds: RoundSummary[]
  judge: { verdict: 'decided' | 'undecided'; rationale: string; preferredRound?: number }
}

export interface WaitingInfo {
  kind: WaitingKind
  since: number
  summary: string
  questions?: Question[]
  plan?: Plan
  decision?: DecisionContext
}

/** `branch_ready`: acceptance passed and the branch is pushed, but Publish PR is off in the profile. */
export type TaskOutcome = 'merged' | 'pr_open' | 'branch_ready' | 'stopped' | 'cancelled'

export interface Task {
  id: TaskId
  title: string
  description: string
  projectId: ProjectId
  source: TaskSource
  status: TaskStatus
  createdAt: number
  updatedAt: number
  criticRound: number
  fixCount: number
  steps: StepRun[]
  waiting?: WaitingInfo
  queueReason?: QueueReason
  outcome?: TaskOutcome
  stopReason?: string
  prUrl?: string
}

export interface LogLine {
  id: number
  at: number
  stepId: string
  kind: 'tool' | 'message' | 'result' | 'error'
  text: string
}

export type GateStatus = 'pass' | 'fail' | 'skipped' | 'baseline'

/** Stable gate id: the UI keys on it, while `name` is display data. */
export type GateKind =
  | 'build' | 'unit' | 'integration' | 'property' | 'mutation' | 'coverage' | 'lint'
  | 'sast' | 'sca' | 'secrets' | 'security_review' | 'policies'

/** Acceptance gate in the profile: test gates can be disabled, security gates are mandatory (ADR-0011). */
export interface GateSetting {
  kind: GateKind
  group: 'tests' | 'security'
  enabled: boolean
  mandatory: boolean
  /** Only the agent gate (security review) runs on a model. */
  model?: string
}

export interface Gate {
  kind: GateKind
  name: string
  group: 'build' | 'tests' | 'security'
  status: GateStatus
  durationSec: number
  detail: string
}

export interface EscapedMutant {
  file: string
  line: number
  mutator: string
  replacement: string
}

export interface AcceptanceReport {
  taskId: TaskId
  iteration: number
  gates: Gate[]
  newLineCoverage: number
  mutationScore: number
  escapedMutants: EscapedMutant[]
}

export interface Limits {
  claude: { fiveHour: number; sevenDay: number; status: 'allowed' | 'near_limit' | 'blocked' }
  codex: { tokensToday: number }
}

export interface StepSetting {
  kind: StepKind
  name: string
  fundamental: boolean
  enabled: boolean
  executor: Executor
  model?: string
  effort?: 'low' | 'medium' | 'high' | 'xhigh'
}

/** Pipeline stage a step belongs to (the zones of the "How the factory works" diagram). */
export type Stage = 'preparation' | 'production' | 'acceptance' | 'release'

export interface CustomStep {
  id: string
  name: string
  kind: 'agent' | 'command'
  stage: Stage
  /** A built-in step of the same stage; the custom step runs right after it. */
  after: StepKind
  model?: string
  prompt?: string
  run?: string
  /** Shown on hover; when empty the UI shows a generic text for custom steps. */
  description?: string
  enabled: boolean
}

export interface Profile {
  projectId: ProjectId
  version: number
  steps: StepSetting[]
  customSteps: CustomStep[]
  thresholds: { mutation: number; coverage: number; maxRounds: number; maxFixes: number }
  gates: GateSetting[]
  release: { merge: MergePolicy; reviewers: string[] }
  maxParallel: number
  repoChange?: { detectedAt: number; diff: string }
}

export interface EvalCaseResult {
  caseId: string
  category: string
  expected: 'pr' | 'question' | 'stop'
  actual: 'pr' | 'question' | 'stop' | 'error'
  hiddenTestsPassed: boolean
  tokens: number
  minutes: number
}

export interface EvalRun {
  id: string
  datasetVersion: string
  startedAt: number
  status: 'running' | 'done'
  config: string
  cases: EvalCaseResult[]
}

export interface DailyStat {
  date: string
  tokensClaude: number
  tokensCodex: number
  merged: number
  prOpen: number
  /** Finished without a PR because Publish PR is off. */
  branchReady: number
  stopped: number
}

export type StopAction =
  | { action: 'take_round'; round: number }
  | { action: 'restart'; hint: string }
  | { action: 'cancel' }

export interface NewTaskInput {
  projectId: ProjectId
  title: string
  description: string
}

export type LiveEvent =
  | { type: 'task_updated'; taskId: TaskId }
  | { type: 'log_line'; taskId: TaskId; line: LogLine }
  | { type: 'limits_updated' }
  | { type: 'profile_updated'; projectId: ProjectId }
  | { type: 'eval_updated'; runId: string }

export type ValidationCode =
  | 'range'
  | 'fundamental_step'
  | 'reviewer_login'
  | 'name_required'
  | 'name_format'
  | 'name_unique'
  | 'unknown_step'
  | 'after_outside_stage'
  | 'gate_mandatory'
  | 'prompt_required'
  | 'command_required'
  | 'project_unknown'

/** A profile field error as a code; the UI renders it in the current language. */
export interface ProfileValidationError {
  path: string
  code: ValidationCode
  params?: Record<string, string | number>
}

export interface FactoryApi {
  listProjects(): Promise<Project[]>
  /** Reads the repository through the SCM token configured on the server; throws when it is unreachable. */
  inspectRepository(repoUrl: string): Promise<RepositoryInfo>
  createProject(input: NewProjectInput): Promise<Project>
  listTasks(): Promise<Task[]>
  getTask(id: TaskId): Promise<Task | undefined>
  getLogs(id: TaskId): Promise<LogLine[]>
  getAcceptance(id: TaskId): Promise<AcceptanceReport | undefined>
  getLimits(): Promise<Limits>

  createTask(input: NewTaskInput): Promise<Task>
  answerQuestions(id: TaskId, answers: Record<string, string>): Promise<void>
  approvePlan(id: TaskId): Promise<void>
  requestPlanChanges(id: TaskId, comment: string): Promise<void>
  resolveStop(id: TaskId, action: StopAction): Promise<void>
  pauseTask(id: TaskId): Promise<void>
  resumeTask(id: TaskId): Promise<void>
  cancelTask(id: TaskId): Promise<void>

  getProfile(projectId: ProjectId): Promise<Profile>
  validateProfile(profile: Profile): ProfileValidationError[]
  saveProfile(profile: Profile): Promise<ProfileValidationError[]>
  importProfileFromRepo(projectId: ProjectId): Promise<void>
  exportProfileYaml(projectId: ProjectId): Promise<string>

  listEvalRuns(): Promise<EvalRun[]>
  startEvalRun(): Promise<EvalRun>
  getDailyStats(days: number): Promise<DailyStat[]>

  subscribe(listener: (event: LiveEvent) => void): () => void
}
