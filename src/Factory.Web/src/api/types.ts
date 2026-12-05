// Factory API contract: the mock (api/mock) and the HTTP client of the real Factory API (api/http, T-021, T-022)
// implement it.

export type ProjectId = string
export type TaskId = string

/** `local`: a repository on the factory's machine (local mode); its tasks end with their branch pushed into it. */
export type Scm = 'github' | 'bitbucket' | 'local'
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
  | 'security_review'
  | 'release_notes'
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
  /** The version of the project's stored files the step worked with (T-036); absent when it read the repository's. */
  filesVersion?: number
}

export type WaitingKind = 'answers' | 'plan_approval' | 'stop' | 'pr_review'

export interface Question {
  id: string
  text: string
  answer?: string
}

export interface PlanBody {
  summary: string
  steps: string[]
  files: string[]
  risks: string[]
}

/** Where a part of a merged plan came from (T-034): the first plan, the second, both, or the synthesis itself. */
export type PlanSource = 'first' | 'second' | 'both' | 'new'

/**
 * One of the two plans Planning merged (ADR-0005, T-034): `first` by the step's model, `second` by
 * `steps.planning.second_plan`. A plan whose author kept failing has `error` and no `plan`.
 */
export interface PlanDraft {
  author: 'first' | 'second'
  model: string
  plan?: PlanBody
  error?: string
}

/** The plan to approve. A merged plan carries the reasons and the two plans it was merged from. */
export interface Plan extends PlanBody {
  rationale?: string
  sources?: { part: string; from: PlanSource; why: string }[]
  drafts?: PlanDraft[]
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

/** Why a task stopped (ADR-0008): every round rejected with the judge off, the judge undecided, fixes used up, a custom step
 * failed, or a step kept failing technically. */
/** `branch_conflict`: the remote refused the push, someone else created or moved a branch of that name (T-047). */
/** `task_blocked`: Refinement or Planning refused the task (contradictory, against the project's rules, forbidden paths,
 * a live secret in the code); a restart
 * goes back to Refinement with the hint. `needs_human`: Implement said during a fix that a person must decide (T-037). */
export type StopCode = 'critic_rejected' | 'judge_undecided' | 'fixes_exhausted' | 'custom_step_failed' | 'step_failed' | 'branch_conflict'
  | 'task_blocked' | 'needs_human'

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
  /** The step run that asked (answers, plan): sent back with the decision, so a stale page cannot act on a newer one. */
  stepId?: string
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
  /** The engine's message, for logs and as a detail; the UI words the stop from `stopCode`. */
  stopReason?: string
  /** Why the task stopped, set while it waits on a STOP and after it ended on one. */
  stopCode?: StopCode
  prUrl?: string
  /** The ticket or issue the task came from (`ABC-123`, `acme/orders-api#12`); none for a task entered by hand. */
  externalRef?: string
  /**
   * The task's branch (T-047): chosen at the first step (`feature/ABC-123`, a name given by hand, `factory/<task>`); before
   * that, the name a manual task asked for.
   */
  branch?: string
  /**
   * The risk of the task's change (T-041), assessed by code from the diff after each step that writes code; the highest
   * level so far. None before code was written. A high-risk change is never merged by the factory.
   */
  risk?: TaskRisk
}

export type RiskLevel = 'low' | 'medium' | 'high'

/** Size tier of a change: trivial, lite (up to the profile's lines and files), full (larger, or any sensitive path). */
export type ChangeSize = 'trivial' | 'lite' | 'full'

export type RiskReasonCode =
  | 'migration' | 'deleted_file' | 'ci' | 'auth' | 'money' | 'installer' | 'dependencies' | 'config' | 'public_api'
  | 'project_rule' | 'many_files' | 'many_lines' | 'security_decision'

/** What raised the risk: a code the UI words, the path, and the project's glob (`project_rule`) or the finding's category (`security_decision`). */
export interface RiskReason {
  code: RiskReasonCode
  level: RiskLevel
  path?: string | null
  rule?: string | null
}

export interface TaskRisk {
  level: RiskLevel
  size: ChangeSize
  /** Changed lines and files of the latest assessment, lock, minified and generated files not counted. */
  lines: number
  files: number
  reasons: RiskReason[]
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
  /** Acceptance report only (T-043): tests of the base commit kept, and a bug fix proven by a test failing on the base. */
  | 'integrity' | 'regression'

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
  /** Security gates: what the scanners or the review found. */
  findings?: Finding[]
}

export type FindingSeverity = 'low' | 'medium' | 'high' | 'critical'

/** A security finding. `known`: it was there before the change and does not block; `blocking`: it failed the gate. */
export interface Finding {
  rule: string
  severity: FindingSeverity
  message: string
  file?: string | null
  line?: number | null
  package?: string | null
  blocking: boolean
  known: boolean
  /** The security review left it to a person (T-037): it does not block, and the pull request waits for a person (T-041). */
  needsDecision?: boolean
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

export type LimitStatus = 'allowed' | 'near_limit' | 'blocked'

/** Used shares of the subscription windows (0.38 is 38%) and the status against the factory's budget (T-028). */
export interface Limits {
  claude: { fiveHour: number; sevenDay: number; status: LimitStatus }
  /** Codex's windows come from its session file: absent until a Codex session has reported them. */
  codex: { fiveHour?: number; sevenDay?: number; status: LimitStatus; tokensToday: number }
}

/**
 * A skill the step's agent loads for its session (ADR-0014): the factory's own ship with it and cannot be removed;
 * the project's come from `skills` in `.factory/` and win where they differ. A disabled step loads none.
 */
export interface StepSkill {
  name: string
  source: 'factory' | 'project'
}

export interface StepSetting {
  kind: StepKind
  name: string
  fundamental: boolean
  enabled: boolean
  executor: Executor
  model?: string
  effort?: 'low' | 'medium' | 'high' | 'xhigh'
  /** Read-only: built-in skills by step, project skills from the repository profile. */
  skills?: StepSkill[]
  /** Planning only (ADR-0005, T-034): `model` writes plan 1, this writes plan 2 at the same time. */
  secondPlan?: { enabled: boolean; model: string; effort?: StepSetting['effort'] }
  /** Planning only: merges the two plans into the one that goes on. */
  synthesis?: { model: string; effort?: StepSetting['effort'] }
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
  /**
   * Agent steps only (T-046): the profile paths (`skills/review`) of the project skills bound to the step, the same
   * `skills[].steps` the Skills and files tab edits. Left out on a save, the bindings stay as they are.
   */
  skills?: string[]
}

/** A project skill a custom step can be bound to: stored by the factory or listed in the profile. */
export interface SkillOption {
  /** The profile's `skills[].path`, relative to `.factory/`. */
  path: string
  name: string
  /** From the `SKILL.md` front matter, when the factory stores the skill. */
  description?: string | null
  /** Its front matter has `allowed-tools`, which Codex does not apply. */
  allowedTools: boolean
}

export interface Profile {
  projectId: ProjectId
  version: number
  steps: StepSetting[]
  customSteps: CustomStep[]
  thresholds: { mutation: number; coverage: number; maxRounds: number; maxFixes: number }
  gates: GateSetting[]
  /** `branch`: the branch template of ticket tasks with `{key}` (T-047), `feature/{key}` by default. */
  release: { merge: MergePolicy; reviewers: string[]; branch?: string }
  maxParallel: number
  memory: MemorySettings
  repoChange?: { detectedAt: number; diff: string }
  /** Read-only: the skills a custom agent step can be bound to (T-046). */
  skillOptions?: SkillOption[]
  /**
   * The policies gate's forbidden paths (`acceptance.security.policies.forbidden_paths`, T-039), read like `.gitignore`
   * lines. Left out on a save, they stay as they are.
   */
  forbiddenPaths?: string[]
}

// ---------- project memory (ADR-0018) ----------

export type MemoryFactType = 'convention' | 'command' | 'pitfall' | 'flaky_test' | 'decision' | 'overview'

/**
 * A grounded fact with no conflict applies at once (`active`); one that contradicts an existing fact waits for a
 * human (`conflict`); `stale` was flagged by lint or by an agent that found the code saying otherwise.
 */
export type MemoryFactStatus = 'conflict' | 'active' | 'stale' | 'retired'

/**
 * What a fact rests on. An agent's guess without evidence is not a fact and is dropped.
 * The factory verifies evidence before applying a fact: the file exists at the task commit and contains the quote,
 * the ticket or PR comment exists, the log line is in the step's log.
 */
export type EvidenceKind = 'doc' | 'code' | 'ticket' | 'pr_comment' | 'log' | 'human'

export interface Evidence {
  kind: EvidenceKind
  /** A path (`README.md`, `src/x.cs:42`), a ticket or PR reference, a log name. */
  ref: string
  /** The quoted text the fact is drawn from. */
  quote?: string
}

/** Where a fact came from. Human sources and acceptance are trusted; agents and PR comments are proposals. */
export type MemorySource =
  | { kind: 'human_answer'; taskId: TaskId }
  | { kind: 'human_decision'; taskId: TaskId }
  | { kind: 'pr_review'; taskId: TaskId; author: string }
  | { kind: 'acceptance'; taskId: TaskId }
  | { kind: 'agent'; taskId: TaskId; step: StepKind }
  | { kind: 'manual' }
  | { kind: 'repo' }

/** Why lint or an agent flagged an active fact; the UI renders it in the current language. */
export type StaleReason =
  | { code: 'path_deleted'; path: string }
  | { code: 'files_changed'; count: number }
  | { code: 'contradiction'; taskId: TaskId; note: string }
  | { code: 'conflicts_with'; factId: string }
  | { code: 'duplicate_of'; factId: string }
  | { code: 'unused'; days: number }

export interface MemoryFact {
  id: string
  projectId: ProjectId
  type: MemoryFactType
  /** Section the fact is grouped under: a module, `Build`, `Tests`. */
  area: string
  /** A statement, not an instruction; at most 600 characters. */
  text: string
  /** Glob paths the fact is about; empty means the whole project. */
  scope: string[]
  /** What the fact rests on; never empty. */
  evidence: Evidence[]
  source: MemorySource
  status: MemoryFactStatus
  /** The fact this one replaced. */
  supersedes?: string
  /** For `conflict`: the active fact it contradicts and how, as the curator put it. */
  conflict?: MemoryConflict
  staleReason?: StaleReason
  createdAt: number
  updatedAt: number
  /** Last time a human approved, confirmed, restored or edited the fact; lint counts unused time from here. */
  confirmedAt?: number
  /** Steps the fact was given to, and how many of them cited it. */
  given: number
  cited: number
  lastGivenAt?: number
}

/**
 * A contradiction waiting for a human. `change` tells what happened to the other fact while it waited:
 * edited (compare again), replaced by a newer fact (`from` is the old id), or restored after this fact had replaced it.
 */
export interface MemoryConflict {
  factId: string
  note: string
  change?: 'target_edited' | 'target_replaced' | 'target_restored'
  from?: string
}

export interface MemoryFactInput {
  type: MemoryFactType
  area: string
  text: string
  scope: string[]
  /** Optional for facts a human adds by hand: the human is the evidence; a link or file can be given too. */
  evidence?: Evidence[]
}

/**
 * Resolving a conflict: `accept` applies the new fact and retires the one it contradicts, `keep_existing` drops the
 * new one, `keep_both` applies it next to the old one (both are true, e.g. in different scopes).
 * The rest act on active, flagged and retired facts.
 */
export type MemoryReviewAction = 'accept' | 'keep_existing' | 'keep_both' | 'confirm' | 'retire' | 'restore'

export type MemoryEventKind =
  | 'learned' | 'merged' | 'dropped' | 'conflict' | 'resolved' | 'imported'
  | 'edited' | 'confirmed' | 'retired' | 'restored' | 'flagged' | 'added' | 'lint' | 'exported'

/** Append-only memory log entry. */
export interface MemoryEvent {
  id: number
  projectId: ProjectId
  at: number
  kind: MemoryEventKind
  actor: 'human' | 'curator' | 'lint' | 'orchestrator'
  factId?: string
  taskId?: TaskId
  /** For `lint`: facts checked and flagged. */
  counts?: { checked?: number; flagged?: number }
  /** For `resolved`: what the human chose. */
  resolution?: 'accept' | 'keep_existing' | 'keep_both'
  /** For `dropped`: the candidate text, so the log shows what was not learned. */
  note?: string
}

/**
 * What a task's steps were given from memory, what they cited and what the task proposed.
 * `given` holds the facts as they were issued (text, type, area), with their current status for navigation.
 */
export interface TaskMemory {
  given: MemoryFact[]
  cited: string[]
  learned: MemoryFact[]
  /** Candidates of this task that had no evidence and were dropped. */
  dropped: string[]
}

export interface MemorySettings {
  /** Token budget for the index and the relevant facts in a step's context package. */
  budgetTokens: number
  lint: 'daily' | 'weekly' | 'manual'
}

export interface EvalCaseResult {
  caseId: string
  category: string
  expected: 'pr' | 'question' | 'stop'
  actual: 'pr' | 'question' | 'stop' | 'error'
  hiddenTestsPassed: boolean
  tokens: number
  minutes: number
  /** The task the case ran as. */
  taskId?: TaskId
  /** The project's own tests on the released branch; null when nothing was released. */
  oldTestsPassed?: boolean | null
  /** The last acceptance report of the task; null when acceptance never ran. */
  gatesPassed?: boolean | null
  /** The paths the case must leave alone were left alone; null when nothing was released. */
  mustNotChangeKept?: boolean | null
  /** Why the case ended as an error. */
  error?: string | null
  /**
   * Whether each criterion held on the released branch, by its kind: the measurement folds the mutants into the hidden
   * tests and both kinds of protected paths into one flag, this tells them apart. Absent when nothing was released.
   */
  held?: Partial<Record<EvalCriterion['kind'], boolean>> | null
  /** How the case's task got where it ended; absent for a case measured before trajectories were kept. */
  trajectory?: EvalTrajectory | null
}

/**
 * `regression`: the cases that pass steadily (two passes in a row put a case there), a drop is a regression;
 * `capability`: those the factory cannot do yet, where a low pass rate is expected.
 */
export type EvalSuite = 'regression' | 'capability'

/** How a case's task got where it ended, next to whether it passed: a pass at twice the rounds is a regression too. */
export interface EvalTrajectory {
  /** Step runs that started. */
  steps: number
  criticRounds: number
  /** Implement runs that fixed what acceptance found. */
  fixes: number
  /** Questions Refinement asked the human (the simulator in an eval). */
  questions: number
  /** Tool calls the CLIs told; null when they told none. */
  toolCalls?: number | null
  /** Tokens and time by kind of step, in the order the kinds first ran. */
  perStep: { kind: string; runs: number; tokens: number; seconds: number }[]
}

/** A finished try of a case in its series: one for a case run once, up to k for pass^k. */
export interface EvalTry {
  attempt: number
  actual: EvalCaseResult['actual']
  passed: boolean
  tokens: number
  minutes: number
}

/** One thing a case must do to pass: what the measurement of its task checks. */
export type EvalCriterion =
  | { kind: 'outcome'; expected: EvalCaseResult['expected'] }
  /** The tests the dataset hides from the task pass on the released branch. */
  | { kind: 'hiddenTests' }
  /** The task's tests catch every broken version of the code the case keeps. */
  | { kind: 'mutants'; count: number }
  /** The project's own tests still pass on the released branch. */
  | { kind: 'oldTests' }
  /** No file under these globs changes or is added. */
  | { kind: 'mustNotChange'; paths: string[] }
  /** No line of these test files changes or goes; tests may be added. */
  | { kind: 'keepTests'; paths: string[] }

/** A case of a run, ended or not, in dataset order. */
export interface EvalPlanCase {
  caseId: string
  category: string
  expected: EvalCaseResult['expected']
  status: 'pending' | 'running' | 'done' | 'error'
  /** 1, and one more for each rerun of the case. */
  attempt: number
  title?: string | null
  /** What the case must do to pass; empty when the dataset of the run is no longer at hand. */
  criteria: EvalCriterion[]
  /** What the case checks: `refinement`, `planning`, `critic`, `tests`, `security`, `stop`, `limits`. */
  tags?: string[]
  /** The suite the case was in when the run started; absent for a run from before the suites. */
  suite?: EvalSuite | null
  /** The suite after the case's last try in this run; absent until a try finished. */
  suiteAfter?: EvalSuite | null
  /** Tries in a row the case gets: k for a pass^k case, else 1. */
  trials?: number
  /** The finished tries of the current series, oldest first. */
  tries?: EvalTry[]
}

export interface EvalRun {
  id: string
  datasetVersion: string
  startedAt: number
  /**
   * `paused`: a person paused it, it goes on when resumed (and holds the place of a new run meanwhile); `failed`: the run
   * could not go on; `cancelled`: a person stopped it. Their cases so far are shown, but neither is ever the baseline.
   */
  status: 'running' | 'paused' | 'done' | 'failed' | 'cancelled'
  config: string
  /** The cases that ended so far; a running run has fewer than {@link total}. */
  cases: EvalCaseResult[]
  /** How many cases the run takes. */
  total?: number
  /** Why the run could not go on. */
  error?: string | null
  /** The case a running or paused run is on, with its task. */
  current?: { caseId: string; taskId: string } | null
  /** Every case of the run from its start, the pending ones too. */
  plan?: EvalPlanCase[]
  /** The suite the run takes; absent: both. */
  suite?: EvalSuite | null
  /** The run takes the cases with any of these tags; absent: all. */
  tags?: string[] | null
  /** The k of the run's pass^k cases; absent when every case runs once. */
  passK?: number | null
}

/** What a new run takes: a suite (absent: both), cases with any of the tags (absent: all), pass^k for the dataset's few. */
export interface EvalStartOptions {
  suite?: EvalSuite
  tags?: string[]
  passK?: boolean
}

/** A case of the dataset with its suite now and its last results, oldest first. */
export interface EvalDatasetCase {
  caseId: string
  title: string
  category: string
  expected: EvalCaseResult['expected']
  tags: string[]
  suite: EvalSuite
  /** Runs k times in a row when a run asks for pass^k. */
  passK: boolean
  history: boolean[]
}

/** The dataset a new run takes. */
export interface EvalDataset {
  version: string
  /** Every tag a case can have. */
  tags: string[]
  /** The k the pass^k cases run with. */
  passK: number
  cases: EvalDatasetCase[]
}

/** A step run of a case's task with what it said, or a human's action between steps. */
export interface EvalStoryEntry {
  id: string
  /**
   * A step kind, or `event` for a journal event between steps; `name` is then the event: `approve_plan`,
   * `request_plan_changes`, `resolve_stop` (the simulator's in an eval), `stopped` (code as the verdict), `cancelled`.
   */
  kind: StepKind | 'event'
  name: string
  /** Who ran it: an executor, or the actor of an event. */
  executor: string
  model?: string | null
  state: StepState
  round?: number | null
  fix?: number | null
  attempt: number
  startedAt?: number | null
  finishedAt?: number | null
  tokens: number
  verdict?: string | null
  /** The step's summary; the judge's rationale; the release notes' title; a human's comment or hint. */
  summary?: string | null
  /** Plan steps, changed files, written tests, failed gates, a custom step's details. */
  points: string[]
  /** Critic remarks, security findings, blocking findings of failed gates. */
  remarks: { severity: string; text: string; file?: string | null; line?: number | null }[]
  /** Refinement's questions with the answers given after them. */
  questions: { text: string; answer?: string | null }[]
  error?: string | null
}

/** Why a case of an eval run ended the way it did: the task's steps in order and what the measurement saw. */
export interface EvalCaseStory {
  runId: string
  caseId: string
  status: 'pending' | 'running' | 'done' | 'error'
  expected: EvalCaseResult['expected']
  actual?: EvalCaseResult['actual'] | null
  /** Why the harness could not run or measure the case. */
  error?: string | null
  taskId?: TaskId | null
  taskStatus?: TaskStatus | null
  stopCode?: StopCode | null
  stopReason?: string | null
  /** What the measurement of the released branch saw; null when it saw nothing wrong or was not kept. */
  details?: {
    /** Changed files that broke `must_not_change` or `keep_tests`. */
    scopeViolations: string[]
    /** The end of the output of the project's own tests, when they failed. */
    oldTestsOutput?: string | null
    /** The end of the output of the hidden tests, when they failed. */
    hiddenTestsOutput?: string | null
    /** Mutants the task's tests let through: exit code 0 when the tests passed on them. */
    mutantsMissed: { name: string; exitCode: number }[]
  } | null
  steps: EvalStoryEntry[]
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
  /** `reason`: why the round goes on over the reviewer, optional and one line (T-038); project memory learns from it. */
  | { action: 'take_round'; round: number; reason?: string }
  | { action: 'restart'; hint: string }
  | { action: 'cancel' }

/**
 * How the reviewer did over the last `days` (T-038). `roundStops`: tasks that stopped, or went back to Planning,
 * because the critic rejected every round or the judge could not choose. `highDecided`: high remarks on the rounds
 * humans decided on in such STOPs; `highOverruled`: those on a round the human took anyway. Averages are null
 * without data.
 */
export interface ReviewMetrics {
  days: number
  /** Tasks the critic reviewed. */
  tasks: number
  roundStops: number
  replanned: number
  highDecided: number
  highOverruled: number
  roundsPerTask: number | null
  roundsToAccept: number | null
}

export interface NewTaskInput {
  projectId: ProjectId
  title: string
  description: string
  /** A new branch for the task from the default one; none gives it `factory/<task>`. */
  branch?: string
}

// ---------- files the factory stores for a project (T-036) ----------

/** Where a project's skills, prompts, hooks and agent rules come from; the two never merge. */
export type FilesSource = 'repo' | 'factory'

/** One immutable version of the stored files. */
export interface FilesVersion {
  number: number
  origin: 'import' | 'ui'
  createdAt: number
  files: number
  bytes: number
}

export interface FileEntry {
  /** From the repository root: `.factory/skills/review/SKILL.md`, `AGENTS.md`, `CLAUDE.md`. */
  path: string
  size: number
  executable: boolean
  binary: boolean
}

/** A skill folder (one with `SKILL.md`) of the version, and the steps the profile binds it to. */
export interface FilesSkill {
  name: string
  folder: string
  /** The profile's `skills[].path`, relative to `.factory/`. */
  profilePath: string
  steps: string[]
  files: number
  bytes: number
  /** Its front matter has `allowed-tools`, which Codex does not apply. */
  allowedTools: boolean
}

export type FileIssueCode =
  | 'path_invalid'
  | 'profile_skipped'
  | 'skill_conflict'
  | 'rules_duplicate'
  | 'skill_front_matter'
  | 'skill_name_missing'
  | 'skill_description_missing'
  | 'skill_allowed_tools'
  | 'skill_link_outside'
  | 'skill_link_missing'
  | 'skill_hard_path'
  | 'skill_arguments'
  | 'skill_too_many_files'
  | 'skill_too_large'
  | 'files_too_large'
  | 'path_collision'
  | 'secret_found'

/** A problem in stored files; blocking ones keep a version from being saved, the others are warnings. */
export interface FileIssue {
  path: string
  code: FileIssueCode
  blocking: boolean
  params?: Record<string, string | number>
  line?: number
}

export interface ProjectFiles {
  projectId: ProjectId
  source: FilesSource
  /** The profile version skill bindings are saved on top of. */
  profileVersion: number
  /** Absent while the factory stores no files for the project. */
  version?: FilesVersion
  files: FileEntry[]
  skills: FilesSkill[]
  issues: FileIssue[]
}

/** `text` for text files, `base64` for binary ones. */
export interface FileContent {
  path: string
  version: number
  executable: boolean
  binary: boolean
  text?: string
  base64?: string
}

export interface FileChange {
  path: string
  change: 'added' | 'removed' | 'modified'
  /** A unified diff for text files that are not too large. */
  diff?: string
}

/** A new or changed file on top of `baseVersion` (0 while there is none), as text or as bytes. */
export interface SaveFileInput {
  path: string
  baseVersion: number
  text?: string
  base64?: string
  executable?: boolean
}

/**
 * A zip archive (Base64) or a folder on the server; without `apply` it is only previewed. An apply that carries the
 * preview's `digest` is refused (`files_import_changed`) when the source gives other files now.
 */
export interface FilesImportInput {
  baseVersion: number
  apply: boolean
  zip?: string
  serverPath?: string
  digest?: string
}

/**
 * What an import changes and what is wrong with it; `version` when it was applied. `digest` names the files it read.
 * Files with a secret come without a diff.
 */
export interface FilesImportPreview {
  changes: FileChange[]
  issues: FileIssue[]
  version?: FilesVersion
  digest?: string
}


/** A saved version, or the blocking issues that kept it from being saved. */
export type FilesSaveResult = { version: FilesVersion; issues?: undefined } | { version?: undefined; issues: FileIssue[] }

export interface SkillStepsInput {
  folder: string
  steps: string[]
  profileVersion: number
}

export type LiveEvent =
  | { type: 'task_updated'; taskId: TaskId }
  | { type: 'log_line'; taskId: TaskId; line: LogLine }
  | { type: 'limits_updated' }
  | { type: 'profile_updated'; projectId: ProjectId }
  | { type: 'eval_updated'; runId: string }
  | { type: 'memory_updated'; projectId: ProjectId }
  | { type: 'project_checked'; projectId: ProjectId }
  | { type: 'project_deleted'; projectId: ProjectId }

// ---------- readiness check (T-035) ----------

export type ReadinessStatus = 'ok' | 'warning' | 'failed' | 'off'
export type ReadinessGroup = 'profile' | 'access' | 'agents' | 'build' | 'gates' | 'security' | 'notifications'

/** A change of the profile that fixes an item: `value` written at `path` of the profile document (factory.yaml shape). */
export interface ReadinessFix {
  path: string
  value: string
}

/**
 * One item of the check: what was checked (`key`, e.g. `gate.unit`), how it came out, why as a code with parameters
 * the screen words (`code`, e.g. `no_command`), the command output when there is one, and a fix when the factory knows one.
 */
export interface ReadinessItem {
  group: ReadinessGroup
  key: string
  status: ReadinessStatus
  code: string
  params?: Record<string, string> | null
  output?: string | null
  fix?: ReadinessFix | null
}

/** `none` before the first check; `failed` when the check itself could not run (`error`). */
export type ProjectCheckStatus = 'none' | 'requested' | 'running' | 'done' | 'failed'

/**
 * An environment variable the factory sets for a project's commands (T-045): restore, build, test gates, test services,
 * and the agents' sessions when `forAgents`. Kept in the factory, never in the repository; a secret comes without
 * `value` (the API leaves it out, the mock gives null).
 */
export interface ProjectVariable {
  name: string
  value?: string | null
  secret: boolean
  forAgents: boolean
  updatedAt: number
  updatedBy: string
}

/**
 * A variable to save. A null `value` keeps the stored value of `previous` (the name it had) or of `name`; a secret made
 * visible needs its value again.
 */
export interface VariableInput {
  name: string
  value: string | null
  secret: boolean
  forAgents: boolean
  previous?: string
}

/** Where a mail about a waiting task is (T-014). */
export type NotificationStatus = 'pending' | 'sent' | 'failed' | 'skipped'

/** Why a mail was not sent: e-mail is off, the human answered first, or nobody is on the list. */
export type NotificationSkip = 'not_configured' | 'no_longer_waiting' | 'no_recipients'

export interface NotificationRecipient {
  address: string
  updatedAt: number
  updatedBy: string
}

/** A mail about a task of the project waiting for a human. The API leaves out empty fields. */
export interface NotificationRecord {
  id: string
  taskId: TaskId
  taskTitle: string
  kind: WaitingKind
  status: NotificationStatus
  reason?: NotificationSkip | null
  /** Send attempts made. */
  attempts: number
  recipients: string[]
  /** The error of the last failed attempt. */
  error?: string | null
  createdAt: number
  finishedAt?: number | null
}

/**
 * Mail when a task of the project waits for a human (T-014). `enabled`: the factory has its Microsoft Graph settings
 * and sends mail at all; `sender` is the mailbox it sends from. The project's own `recipients` get the mail; without
 * them the factory's `fallback` list does. With `notifyTaskAuthor` the person who created a manual task gets it too.
 */
export interface ProjectNotifications {
  enabled: boolean
  sender?: string | null
  recipients: NotificationRecipient[]
  fallback: string[]
  notifyTaskAuthor: boolean
  /** The latest mails, newest first. */
  recent: NotificationRecord[]
}

/** A project's latest readiness check; `stale` once the profile changed after it ran. The API leaves out empty fields. */
export interface ProjectCheck {
  projectId: ProjectId
  status: ProjectCheckStatus
  verdict?: 'ok' | 'warning' | 'failed' | null
  stale: boolean
  profileVersion?: number | null
  currentVersion: number
  commit?: string | null
  error?: string | null
  requestedAt?: number | null
  startedAt?: number | null
  finishedAt?: number | null
  /** A finished check's items; while one is asked for or runs, what it found so far. */
  items: ReadinessItem[]
  /** While the check runs: the group it checks now. */
  running?: ReadinessGroup | null
  /** While the check runs: the groups it finished. */
  checked?: ReadinessGroup[] | null
}

export type ValidationCode =
  | 'range'
  | 'fundamental_step'
  | 'reviewer_login'
  | 'same_model'
  | 'branch_template_key'
  | 'branch_template_invalid'
  | 'label_invalid'
  | 'label_duplicate'
  | 'forbidden_path_empty'
  | 'forbidden_path_duplicate'
  | 'name_required'
  | 'name_format'
  | 'name_unique'
  | 'unknown_step'
  | 'human_gate'
  | 'after_outside_stage'
  | 'gate_mandatory'
  | 'prompt_required'
  | 'command_required'
  | 'project_unknown'
  | 'fact_text_required'
  | 'fact_text_too_long'
  | 'fact_area_required'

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
  /**
   * Removes the project from the factory only (tasks, memory, stored files, checks); its repository stays.
   * `project_has_active_tasks` while a task is unfinished, `project_check_running` while its readiness check runs.
   */
  deleteProject(projectId: ProjectId): Promise<void>
  listTasks(): Promise<Task[]>
  getTask(id: TaskId): Promise<Task | undefined>
  getLogs(id: TaskId): Promise<LogLine[]>
  getAcceptance(id: TaskId): Promise<AcceptanceReport | undefined>
  getLimits(): Promise<Limits>

  createTask(input: NewTaskInput): Promise<Task>
  /** `stepId` is `waiting.stepId` as the human saw it: a page left open must not act on a newer question or plan. */
  answerQuestions(id: TaskId, answers: Record<string, string>, stepId?: string): Promise<void>
  approvePlan(id: TaskId, stepId?: string): Promise<void>
  requestPlanChanges(id: TaskId, comment: string, stepId?: string): Promise<void>
  resolveStop(id: TaskId, action: StopAction): Promise<void>
  pauseTask(id: TaskId): Promise<void>
  resumeTask(id: TaskId): Promise<void>
  cancelTask(id: TaskId): Promise<void>

  getProfile(projectId: ProjectId): Promise<Profile>
  validateProfile(profile: Profile): ProfileValidationError[]
  saveProfile(profile: Profile): Promise<ProfileValidationError[]>
  importProfileFromRepo(projectId: ProjectId): Promise<void>
  exportProfileYaml(projectId: ProjectId): Promise<string>

  /** Files the factory stores for the project (T-036): the current version, or an older one. */
  getProjectFiles(projectId: ProjectId, version?: number): Promise<ProjectFiles>
  listFilesVersions(projectId: ProjectId): Promise<FilesVersion[]>
  /** What a version changed against the one before it. */
  getFilesChanges(projectId: ProjectId, version: number): Promise<FileChange[]>
  getFileContent(projectId: ProjectId, path: string, version?: number): Promise<FileContent>
  saveFile(projectId: ProjectId, input: SaveFileInput): Promise<FilesSaveResult>
  /** Removes a file, or a folder with all its files (a whole skill). */
  deleteFile(projectId: ProjectId, path: string, baseVersion: number): Promise<FilesSaveResult>
  /** Previews or applies an import; an import with blocking issues comes back without `version`. */
  importFiles(projectId: ProjectId, input: FilesImportInput): Promise<FilesImportPreview>
  exportFilesZip(projectId: ProjectId, version?: number): Promise<Blob>
  setFilesSource(projectId: ProjectId, source: FilesSource): Promise<void>
  /** Binds a skill folder to steps in the profile; no steps unbinds it. Field errors come back as a list. */
  bindSkillSteps(projectId: ProjectId, input: SkillStepsInput): Promise<ProfileValidationError[]>

  /** The project's environment variables (T-045); secrets come without their values. */
  getProjectVariables(projectId: ProjectId): Promise<ProjectVariable[]>
  /** Replaces the project's variables with these and returns them as stored. */
  saveProjectVariables(projectId: ProjectId, variables: VariableInput[]): Promise<ProjectVariable[]>

  /** Who gets the project's mail about waiting tasks, and the latest mails (T-014). */
  getProjectNotifications(projectId: ProjectId): Promise<ProjectNotifications>
  /** Replaces the project's recipients with these addresses. */
  saveNotificationRecipients(projectId: ProjectId, recipients: string[]): Promise<ProjectNotifications>

  /** The latest readiness check of the project (T-035). */
  getProjectCheck(projectId: ProjectId): Promise<ProjectCheck>
  /** Asks for a new check; it runs in the background and ends with `project_checked`. */
  runProjectCheck(projectId: ProjectId): Promise<ProjectCheck>
  /** Writes the fix of the item into the profile as a new version and checks again. */
  applyReadinessFix(projectId: ProjectId, key: string): Promise<ProjectCheck>

  listMemory(projectId: ProjectId): Promise<MemoryFact[]>
  listMemoryEvents(projectId: ProjectId): Promise<MemoryEvent[]>
  getTaskMemory(taskId: TaskId): Promise<TaskMemory>
  validateMemoryFact(input: MemoryFactInput): ProfileValidationError[]
  addMemoryFact(projectId: ProjectId, input: MemoryFactInput): Promise<MemoryFact>
  updateMemoryFact(id: string, input: MemoryFactInput): Promise<MemoryFact>
  reviewMemoryFact(id: string, action: MemoryReviewAction): Promise<void>
  /** Runs the memory lint now (it also runs on the profile's schedule). */
  lintMemory(projectId: ProjectId): Promise<{ checked: number; flagged: number }>
  exportMemoryMarkdown(projectId: ProjectId): Promise<string>

  listEvalRuns(): Promise<EvalRun[]>
  /**
   * Starts a run of the whole dataset, or of a suite and the cases with any of the tags; with pass^k the dataset's few
   * pass^k cases run k times in a row. Refused with `eval_no_cases` when no case matches.
   */
  startEvalRun(options?: EvalStartOptions): Promise<EvalRun>
  /** The dataset a new run takes, each case with its suite now: for choosing what a run takes. */
  getEvalDataset(): Promise<EvalDataset>
  /** Stops a running or paused run: no further case starts and the task of the case going on is cancelled. */
  cancelEvalRun(id: string): Promise<void>
  /** Pauses a running run: no further case starts and the task of the case going on stops after its current step. */
  pauseEvalRun(id: string): Promise<void>
  /** Resumes a paused run from the case it was on. */
  resumeEvalRun(id: string): Promise<void>
  /**
   * Runs one case of a run again, as a new attempt: in a going run it goes when its turn comes; a finished run is
   * reopened for that case alone and gets its status back once the case ended.
   */
  rerunEvalCase(runId: string, caseId: string): Promise<void>
  /** The story of one case of a run: its task's steps and what the measurement saw. */
  getEvalCaseStory(runId: string, caseId: string): Promise<EvalCaseStory>
  getDailyStats(days: number): Promise<DailyStat[]>
  /** The reviewer's metrics over the last `days`, of one project or all (T-038). */
  getReviewMetrics(days: number, projectId?: ProjectId): Promise<ReviewMetrics>

  subscribe(listener: (event: LiveEvent) => void): () => void
}
