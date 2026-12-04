// Seed data for the mock Factory API. All names are invented.
import { planOf, trajectoryOf } from './evalPlan'
import { DEFAULT_BRANCH_TEMPLATE } from '../../domain/branch'
import type {
  AcceptanceReport,
  EvalCaseResult,
  EvalRun,
  GateSetting,
  LogLine,
  MergePolicy,
  Profile,
  Project,
  StepKind,
  StepRun,
  StepSetting,
  Task,
  StepSkill,
} from '../types'

const MIN = 60_000

/** The factory's built-in skills per step, as the backend ships them (`BuiltinSkills.ByStep`). */
const builtin = (...names: string[]): StepSkill[] => names.map((name) => ({ name, source: 'factory' }))

export const defaultSteps = (projectSkills: Partial<Record<StepKind, string[]>> = {}): StepSetting[] => [
  { kind: 'refinement', name: 'Refinement', fundamental: true, enabled: true, executor: 'claude', model: 'opus-5.5', effort: 'high', skills: builtin('task-questions') },
  {
    kind: 'planning', name: 'Planning', fundamental: true, enabled: true, executor: 'claude', model: 'fable-5.2', effort: 'high', skills: builtin('implementation-plan', 'plan-synthesis'),
    secondPlan: { enabled: true, model: 'gpt-6.2-astra', effort: 'high' }, synthesis: { model: 'fable-5.2', effort: 'high' },
  },
  { kind: 'plan_approval', name: 'Plan approval', fundamental: true, enabled: true, executor: 'human' },
  { kind: 'implement', name: 'Implement', fundamental: true, enabled: true, executor: 'claude', model: 'opus-5.5', effort: 'high', skills: builtin('existing-codebase', 'acceptance-fix') },
  { kind: 'write_tests', name: 'Write tests', fundamental: false, enabled: true, executor: 'claude', model: 'sonnet-5.5', effort: 'high', skills: builtin('tests-like-existing') },
  { kind: 'critic', name: 'Critic', fundamental: false, enabled: true, executor: 'codex', model: 'gpt-6.2-sol', effort: 'high', skills: builtin('code-review') },
  { kind: 'judge', name: 'Judge', fundamental: false, enabled: true, executor: 'codex', model: 'gpt-6.2-astra', effort: 'xhigh', skills: builtin('code-review', 'compare-rounds') },
  { kind: 'acceptance', name: 'Acceptance (tests + security)', fundamental: true, enabled: true, executor: 'tool' },
  { kind: 'release_notes', name: 'Release notes', fundamental: true, enabled: true, executor: 'claude', model: 'haiku-5.5', effort: 'low', skills: builtin('commit-and-pr') },
  { kind: 'publish', name: 'Publish PR', fundamental: false, enabled: true, executor: 'tool' },
].map((step) => {
  const own = projectSkills[step.kind as StepKind] ?? []
  return own.length === 0 ? step : { ...step, skills: [...(step.skills ?? []), ...own.map((name) => ({ name, source: 'project' as const }))] }
}) as StepSetting[]

/** Gates in the order of the "Acceptance · gates" zone; build runs first and cannot be skipped. */
export const defaultGates = (): GateSetting[] => [
  { kind: 'build', group: 'tests', enabled: true, mandatory: true },
  { kind: 'unit', group: 'tests', enabled: true, mandatory: false },
  { kind: 'integration', group: 'tests', enabled: true, mandatory: false },
  { kind: 'property', group: 'tests', enabled: false, mandatory: false },
  { kind: 'mutation', group: 'tests', enabled: true, mandatory: false },
  { kind: 'coverage', group: 'tests', enabled: true, mandatory: false },
  { kind: 'lint', group: 'tests', enabled: true, mandatory: false },
  { kind: 'sast', group: 'security', enabled: true, mandatory: true },
  { kind: 'sca', group: 'security', enabled: true, mandatory: true },
  { kind: 'secrets', group: 'security', enabled: true, mandatory: true },
  { kind: 'security_review', group: 'security', enabled: true, mandatory: true, model: 'gpt-6.2-sol' },
  { kind: 'policies', group: 'security', enabled: true, mandatory: true },
]

export const defaultMemorySettings = (): Profile['memory'] => ({ budgetTokens: 3000, lint: 'daily' })

/** The factory's default profile for a project connected without `.factory/` (ADR-0009). */
export function defaultProfile(projectId: string, merge: MergePolicy, maxParallel: number): Profile {
  return {
    projectId,
    version: 1,
    steps: defaultSteps(),
    customSteps: [],
    thresholds: { mutation: 50, coverage: 80, maxRounds: 3, maxFixes: 3 },
    gates: defaultGates(),
    release: { merge, reviewers: [], branch: DEFAULT_BRANCH_TEMPLATE },
    maxParallel,
    memory: defaultMemorySettings(),
    forbiddenPaths: [],
  }
}

/** Seeded forbidden paths: docs-portal has none, so its Security section warns. */
const SEED_FORBIDDEN_PATHS: Record<string, string[]> = {
  'orders-api': ['infra/prod/**', '.github/workflows/'],
  'billing-service': ['db/migrations/'],
}

export function seed(now: number) {
  const ago = (minutes: number) => now - minutes * MIN
  let stepSeq = 0
  const step = (s: Omit<StepRun, 'id' | 'tokens'> & { tokens?: number }): StepRun => ({
    id: `s${++stepSeq}`,
    tokens: 0,
    ...s,
  })

  const projects: Project[] = [
    { id: 'orders-api', name: 'orders-api', color: '#5e6ad2', scm: 'github', mergePolicy: 'pr_only', maxParallel: 2, repoUrl: 'https://github.com/acme/orders-api', defaultBranch: 'main' },
    { id: 'billing-service', name: 'billing-service', color: '#2f9e5b', scm: 'bitbucket', mergePolicy: 'auto_merge', maxParallel: 2, repoUrl: 'https://bitbucket.org/acme/billing-service', defaultBranch: 'develop' },
    { id: 'docs-portal', name: 'docs-portal', color: '#c9a20a', scm: 'github', mergePolicy: 'pr_only', maxParallel: 2, repoUrl: 'https://github.com/acme/docs-portal', defaultBranch: 'main' },
  ]

  const refine = (minutes: number, tokens = 22_000) =>
    step({ kind: 'refinement', name: 'Refinement', executor: 'claude', model: 'opus-5.5', state: 'done', startedAt: ago(minutes), finishedAt: ago(minutes - 2), tokens, verdict: 'no questions' })
  const plan = (minutes: number, tokens = 96_000) =>
    step({ kind: 'planning', name: 'Planning', executor: 'claude', model: 'fable-5.2 + gpt-6.2-astra', state: 'done', startedAt: ago(minutes), finishedAt: ago(minutes - 4), tokens, verdict: '4-step plan' })
  const approve = (minutes: number) =>
    step({ kind: 'plan_approval', name: 'Plan approval', executor: 'human', state: 'done', startedAt: ago(minutes), finishedAt: ago(minutes - 3), verdict: 'approved' })
  const implement = (round: number, state: StepRun['state'], minutes: number, tokens: number, fix?: number) =>
    step({ kind: 'implement', name: 'Implement', executor: 'claude', model: 'opus-5.5', state, round, fix, startedAt: ago(minutes), finishedAt: state === 'running' ? undefined : ago(minutes - 6), tokens })
  const writeTests = (round: number, minutes: number, tokens = 38_000) =>
    step({ kind: 'write_tests', name: 'Write tests', executor: 'claude', model: 'sonnet-5.5', state: 'done', round, startedAt: ago(minutes), finishedAt: ago(minutes - 3), tokens })
  const critic = (round: number, state: StepRun['state'], minutes: number, verdict?: string, tokens = 31_000, fix?: number) =>
    step({ kind: 'critic', name: 'Critic', executor: 'codex', model: 'gpt-6.2-sol', state, round, fix, startedAt: ago(minutes), finishedAt: state === 'running' ? undefined : ago(minutes - 2), tokens, verdict })
  const acceptance = (state: StepRun['state'], minutes: number, verdict?: string, fix?: number) =>
    step({ kind: 'acceptance', name: 'Acceptance', executor: 'tool', state, fix, startedAt: ago(minutes), finishedAt: state === 'running' ? undefined : ago(minutes - 5), verdict })
  const publish = (minutes: number, verdict: string) =>
    step({ kind: 'publish', name: 'Publish PR', executor: 'tool', state: 'done', startedAt: ago(minutes), finishedAt: ago(minutes - 1), verdict })

  const diffA = `@@ -12,6 +12,14 @@ public sealed class WebhookRetryPolicy
-    private const int MaxAttempts = 3;
+    private readonly int _maxAttempts;
+
+    public WebhookRetryPolicy(IOptions<WebhookOptions> options)
+    {
+        _maxAttempts = options.Value.MaxAttempts;
+    }
+
     public TimeSpan NextDelay(int attempt) =>
-        TimeSpan.FromSeconds(Math.Pow(2, attempt));
+        attempt >= _maxAttempts ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Pow(2, attempt));`
  const diffB = `@@ -12,6 +12,12 @@ public sealed class WebhookRetryPolicy
-    private const int MaxAttempts = 3;
+    private const int MaxAttempts = 5;
+    private static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(5);
+
     public TimeSpan NextDelay(int attempt) =>
-        TimeSpan.FromSeconds(Math.Pow(2, attempt));
+        TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), MaxDelay.TotalSeconds));`
  const diffC = `@@ -12,6 +12,13 @@ public sealed class WebhookRetryPolicy
-    private const int MaxAttempts = 3;
+    private readonly int _maxAttempts;
+    private readonly TimeSpan _maxDelay;
+
     public TimeSpan NextDelay(int attempt) =>
-        TimeSpan.FromSeconds(Math.Pow(2, attempt));
+        attempt >= _maxAttempts
+            ? throw new RetryLimitExceededException(attempt)
+            : TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), _maxDelay.TotalSeconds));`

  const tasks: Task[] = [
    {
      id: 'GH-311', title: 'Pagination in the invoice list', description: 'Add paging to GET /invoices: page and pageSize parameters, total count in a header.',
      projectId: 'billing-service', source: 'github', status: 'running', createdAt: ago(55), updatedAt: ago(1), criticRound: 2, fixCount: 0,
      risk: { level: 'high', size: 'full', lines: 96, files: 4, reasons: [
        { code: 'money', level: 'high', path: 'src/Invoices/InvoiceQuery.cs' },
        { code: 'public_api', level: 'medium', path: 'src/Invoices/InvoicesController.cs' },
      ] },
      steps: [refine(55), plan(52), implement(1, 'done', 46, 140_000), writeTests(1, 39), critic(1, 'done', 35, 'reject · 3 comments'),
        implement(2, 'running', 4.4, 123_000)],
    },
    {
      id: 'M-55', title: 'Email validation at sign-up', description: 'Check the email format and block disposable domains. Return 400 with a clear message.',
      projectId: 'orders-api', source: 'manual', status: 'running', createdAt: ago(40), updatedAt: ago(1), criticRound: 1, fixCount: 0,
      risk: { level: 'low', size: 'lite', lines: 58, files: 3, reasons: [] },
      steps: [refine(40), plan(37), approve(32), implement(1, 'done', 28, 88_000), writeTests(1, 21), critic(1, 'running', 1, undefined, 9_000)],
    },
    {
      id: 'GH-298', title: 'Cache the currency reference data', description: 'Cache the currency reference data for 10 minutes, invalidated by the update event.',
      projectId: 'orders-api', source: 'github', status: 'running', createdAt: ago(90), updatedAt: ago(2), criticRound: 1, fixCount: 1,
      risk: { level: 'high', size: 'full', lines: 84, files: 4, reasons: [
        { code: 'security_decision', level: 'high', path: 'src/Currencies/RatesEndpoint.cs', rule: 'access_control' },
        { code: 'config', level: 'medium', path: 'src/Api/appsettings.json' },
      ] },
      steps: [refine(90), plan(86), implement(1, 'done', 80, 160_000), writeTests(1, 72), critic(1, 'done', 68, 'accept'),
        acceptance('failed', 63, 'mutation 41% < 50%'), implement(1, 'done', 45, 74_000, 1), critic(1, 'done', 37, 'accept', 31_000, 1),
        acceptance('running', 19, undefined, 1)],
    },
    {
      id: 'GH-305', title: 'Remove the deprecated /v1/export endpoint', description: 'The /v1/export endpoint has been unused since last quarter; remove it together with its tests.',
      projectId: 'orders-api', source: 'github', status: 'queued', createdAt: ago(8), updatedAt: ago(8), criticRound: 0, fixCount: 0, steps: [],
      queueReason: { code: 'no_free_slot', running: 2, capacity: 2 },
    },
    {
      id: 'M-49', title: 'Rename report DTO fields', description: 'Bring report DTO field names to camelCase while keeping backward compatibility.',
      projectId: 'docs-portal', source: 'manual', status: 'paused', createdAt: ago(130), updatedAt: ago(70), criticRound: 0, fixCount: 0,
      steps: [refine(130), plan(126), approve(120, )],
    },
    {
      id: 'PAY-142', title: 'Retry policy for webhooks', description: 'Retry webhook delivery with exponential backoff and a maximum number of attempts taken from configuration.',
      projectId: 'billing-service', source: 'jira', status: 'waiting_human', createdAt: ago(150), updatedAt: ago(12), criticRound: 3, fixCount: 0,
      stopCode: 'judge_undecided', stopReason: 'judge could not decide',
      steps: [refine(150), plan(146), implement(1, 'done', 140, 110_000), writeTests(1, 132), critic(1, 'done', 128, 'reject · 4 comments'),
        implement(2, 'done', 120, 95_000), writeTests(2, 112), critic(2, 'done', 108, 'reject · 1 comment'),
        implement(3, 'done', 100, 102_000), writeTests(3, 92), critic(3, 'done', 88, 'reject · 2 comments'),
        step({ kind: 'judge', name: 'Judge', executor: 'codex', model: 'gpt-6.2-astra', state: 'failed', startedAt: ago(20), finishedAt: ago(12), tokens: 64_000, verdict: 'undecided' })],
      waiting: {
        kind: 'stop', since: ago(12), summary: 'The critic rejected 3 rounds; the judge could not choose between rounds 2 and 3, which read the retry limit differently.',
        decision: {
          reason: 'The critic rejected 3 rounds; the judge is not confident in a choice',
          judge: { verdict: 'undecided', rationale: 'Rounds 2 and 3 read the spec differently: round 2 hard-codes a retry limit of 5, round 3 takes it from configuration and throws when it is exceeded. The spec does not say what happens after the last attempt, so a human has to decide.' },
          rounds: [
            { round: 1, commit: 'a41c9e2', added: 9, removed: 2, diff: diffA, critic: { verdict: 'reject', remarks: [
              { severity: 'high', text: 'After the last attempt the delay is zero, which loops retries forever', file: 'WebhookRetryPolicy.cs', line: 21 },
              { severity: 'medium', text: 'No upper bound on the delay', file: 'WebhookRetryPolicy.cs', line: 22 },
              { severity: 'medium', text: 'No tests for the boundary number of attempts' },
              { severity: 'low', text: 'The MaxAttempts option is not validated at startup' }] } },
            { round: 2, commit: 'c07d1b8', added: 4, removed: 2, diff: diffB, critic: { verdict: 'reject', remarks: [
              { severity: 'medium', text: 'The attempt limit is a hard-coded constant; the spec says “from configuration”', file: 'WebhookRetryPolicy.cs', line: 13 }] } },
            { round: 3, commit: 'f93e5a1', added: 6, removed: 2, diff: diffC, critic: { verdict: 'reject', remarks: [
              { severity: 'medium', text: 'Throwing after the limit breaks the queue handler: the message never reaches the dead-letter queue', file: 'WebhookRetryPolicy.cs', line: 19 },
              { severity: 'low', text: 'The new exception is not documented' }] } },
          ],
        },
      },
    },
    {
      id: 'M-58', title: 'Export orders to CSV', description: 'Add a CSV export of orders for a selected period.',
      projectId: 'orders-api', source: 'manual', status: 'waiting_human', createdAt: ago(9), updatedAt: ago(5), criticRound: 0, fixCount: 0,
      steps: [step({ kind: 'refinement', name: 'Refinement', executor: 'claude', model: 'opus-5.5', state: 'waiting', startedAt: ago(9), tokens: 18_000, verdict: '2 questions' })],
      waiting: {
        kind: 'answers', since: ago(5), summary: 'Which date format? Is an order status filter needed?',
        questions: [
          { id: 'q1', text: 'Which date format should the export use: ISO 8601 (2026-11-28T10:00:00Z) or local (28.11.2026 10:00)?' },
          { id: 'q2', text: 'Is a filter by order status needed, or should all orders for the period be exported?' },
        ],
      },
    },
    {
      id: 'M-61', title: 'Rate limiting for the public API', description: 'Limit the request rate to the public API per client key.',
      projectId: 'orders-api', source: 'manual', status: 'waiting_human', createdAt: ago(14), updatedAt: ago(2), criticRound: 0, fixCount: 0,
      steps: [refine(14, 15_000), step({ kind: 'planning', name: 'Planning', executor: 'claude', model: 'fable-5.2 + gpt-6.2-astra', state: 'done', startedAt: ago(10), finishedAt: ago(3), tokens: 104_000, verdict: '4-step plan' }),
        step({ kind: 'plan_approval', name: 'Plan approval', executor: 'human', state: 'waiting', startedAt: ago(2) })],
      waiting: {
        kind: 'plan_approval', since: ago(2), summary: 'Plan ready: 4 steps touching middleware and configuration, merged from two plans.',
        plan: {
          summary: 'A fixed-window limiter on the built-in ASP.NET Core RateLimiter, keyed by the X-Client-Key header, limits from configuration.',
          steps: ['Add a RateLimiting configuration section with default and per-client limits', 'Register the RateLimiter middleware with a policy keyed by X-Client-Key',
            'Return 429 with a Retry-After header', 'Integration tests: limit exceeded, different clients, request without a key'],
          files: ['Program.cs', 'Configuration/RateLimitingOptions.cs', 'appsettings.json', 'tests/RateLimitingTests.cs'],
          risks: ['Requests without X-Client-Key: apply a shared limit or reject — to clarify', 'With several instances the limit is counted per instance'],
          rationale: 'Mostly plan 1: the built-in limiter fits a single instance, which is how the service runs. Plan 2’s Retry-After header and its test for requests without a key are taken; its Redis counter is left out until the service scales out.',
          sources: [
            { part: 'Built-in RateLimiter keyed by X-Client-Key', from: 'first', why: 'no new dependency; one instance today' },
            { part: 'Retry-After header', from: 'second', why: 'clients need to know when to retry' },
            { part: 'Integration tests', from: 'both', why: 'both plans test the limit; the no-key case comes from plan 2' },
          ],
          drafts: [
            {
              author: 'first', model: 'fable-5.2',
              plan: {
                summary: 'Fixed-window limiter on the built-in RateLimiter, keyed by X-Client-Key.',
                steps: ['Add RateLimiting options', 'Register the middleware with a keyed policy', 'Integration tests for the limit and different clients'],
                files: ['Program.cs', 'Configuration/RateLimitingOptions.cs', 'appsettings.json', 'tests/RateLimitingTests.cs'],
                risks: ['Limit is per instance'],
              },
            },
            {
              author: 'second', model: 'gpt-6.2-astra',
              plan: {
                summary: 'Sliding window with a distributed counter in Redis.',
                steps: ['Add a Redis counter service', 'Middleware returning 429 with Retry-After', 'Tests: limit, clients, request without a key'],
                files: ['Program.cs', 'RateLimiting/RedisCounter.cs', 'docker-compose.yml', 'tests/RateLimitingTests.cs'],
                risks: ['A new Redis dependency in tests and environments'],
              },
            },
          ],
        },
      },
    },
    {
      id: 'GH-301', title: 'Log the correlation id', description: 'Pass X-Correlation-Id into every log entry of a request.',
      projectId: 'orders-api', source: 'github', status: 'done', outcome: 'merged', createdAt: ago(200), updatedAt: ago(14), criticRound: 1, fixCount: 0, prUrl: 'https://example.com/pull/1',
      risk: { level: 'low', size: 'trivial', lines: 9, files: 2, reasons: [] },
      steps: [refine(200), plan(196), implement(1, 'done', 190, 70_000), writeTests(1, 182), critic(1, 'done', 178, 'accept'), acceptance('done', 176, 'all gates green'), publish(15, 'PR #412, merged')],
    },
    {
      id: 'M-52', title: 'Date filter in reports', description: 'A date range filter on the reports page.',
      projectId: 'docs-portal', source: 'manual', status: 'done', outcome: 'pr_open', createdAt: ago(260), updatedAt: ago(40), criticRound: 2, fixCount: 0, prUrl: 'https://example.com/pull/1',
      steps: [refine(260), plan(256), approve(250), implement(1, 'done', 245, 90_000), writeTests(1, 236), critic(1, 'done', 232, 'reject · 1 comment'),
        implement(2, 'done', 225, 40_000), writeTests(2, 218), critic(2, 'done', 214, 'accept'), acceptance('done', 210, 'all gates green'), publish(41, 'PR #88 awaiting review')],
    },
    {
      id: 'GH-288', title: 'Migrate to the new payment SDK', description: 'Move the payment provider integration to SDK v4.',
      projectId: 'billing-service', source: 'github', status: 'cancelled', outcome: 'cancelled', createdAt: ago(400), updatedAt: ago(60), criticRound: 1, fixCount: 3,
      stopReason: '3 fixes did not help; a human cancelled the task',
      steps: [refine(400), plan(396), implement(1, 'done', 390, 180_000), writeTests(1, 380), critic(1, 'done', 376, 'accept'),
        acceptance('failed', 370, 'integration: 4 tests'), implement(1, 'done', 360, 60_000, 1), acceptance('failed', 350, 'integration: 2 tests', 1),
        implement(1, 'done', 340, 55_000, 2), acceptance('failed', 330, 'integration: 2 tests', 2), implement(1, 'done', 320, 52_000, 3), acceptance('failed', 310, 'integration: 1 test', 3)],
    },
    {
      id: 'GH-295', title: 'Health check for the queue', description: 'Add a message broker availability check to /health.',
      projectId: 'docs-portal', source: 'github', status: 'done', outcome: 'merged', createdAt: ago(300), updatedAt: ago(120), criticRound: 1, fixCount: 0, prUrl: 'https://example.com/pull/1',
      steps: [refine(300), plan(296), implement(1, 'done', 290, 45_000), writeTests(1, 284), critic(1, 'done', 280, 'accept'), acceptance('done', 276, 'all gates green'), publish(121, 'PR #57, merged')],
    },
  ]

  // Finished history of the last 30 days, so lists have more than one page.
  const subjects = ['the sales report', 'the customer card', 'the invoice list', 'the Excel export', 'the catalog search', 'email notifications',
    'the audit log', 'the price list import', 'the settings page', 'the tariffs API', 'the payments export', 'the country list']
  const verbs = ['Speed up loading of', 'Add sorting to', 'Fix a bug in', 'Cover with tests', 'Add filters to', 'Simplify the code of']
  const sources: Task['source'][] = ['github', 'manual', 'jira']
  const prefix = { github: 'GH', manual: 'M', jira: 'PAY' } as const
  const counters = { github: 200, manual: 10, jira: 100 }
  for (let i = 0; i < 72; i++) {
    const source = sources[i % 3]!
    const project = projects[Math.floor(i / 3) % 3]! // independent of the source
    const id = `${prefix[source]}-${++counters[source]}`
    const end = 24 * 60 + i * 580 // from one day to ~30 days ago
    const start = end + 90 + (i % 5) * 20
    const cancelled = i % 9 === 4
    const merged = !cancelled
    const steps = [refine(start, 15_000 + (i % 4) * 4000), plan(start - 6, 70_000 + (i % 3) * 12_000)]
    if (source === 'manual') steps.push(approve(start - 12))
    steps.push(implement(1, 'done', start - 20, 40_000 + (i % 6) * 15_000), writeTests(1, start - 30), critic(1, 'done', start - 36, 'accept'))
    steps.push(cancelled ? acceptance('failed', start - 40, 'integration: 2 tests') : acceptance('done', start - 40, 'all gates green'))
    if (merged) steps.push(publish(end, `PR #${300 + i}, merged`))
    tasks.push({
      id,
      // 12 subjects × a verb shifted every cycle gives 72 distinct titles.
      title: `${verbs[(i + Math.floor(i / subjects.length)) % verbs.length]} ${subjects[i % subjects.length]}`,
      description: 'A task from the project history.',
      projectId: project.id,
      source,
      status: cancelled ? 'cancelled' : 'done',
      outcome: cancelled ? 'cancelled' : 'merged',
      createdAt: ago(start),
      updatedAt: steps.at(-1)!.finishedAt!,
      criticRound: 1,
      fixCount: 0,
      steps,
      ...(merged && { prUrl: `https://example.com/${project.id}/pull/${300 + i}` }),
      ...(cancelled && { stopReason: 'cancelled by a human' }),
    })
  }

  const logs: Record<string, LogLine[]> = {}
  let logSeq = 0
  const log = (taskId: string, stepId: string, minutesAgo: number, kind: LogLine['kind'], text: string) => {
    ;(logs[taskId] ??= []).push({ id: ++logSeq, at: ago(minutesAgo), stepId, kind, text })
  }
  const gh311 = tasks[0]!
  const impl2 = gh311.steps.at(-1)!.id
  log('GH-311', gh311.steps[0]!.id, 55, 'result', 'Refinement: no questions, spec ready')
  log('GH-311', gh311.steps[4]!.id, 35, 'result', 'Critic: reject — 3 comments (no total count header, pageSize has no upper bound, no test for an empty page)')
  log('GH-311', impl2, 4.4, 'message', 'Round 2: addressing the critic comments')
  log('GH-311', impl2, 4.2, 'tool', 'Read src/Invoices/InvoicesController.cs')
  log('GH-311', impl2, 3.9, 'tool', 'Edit src/Invoices/InvoicesController.cs')
  log('GH-311', impl2, 3.1, 'tool', 'Edit src/Invoices/InvoiceQuery.cs')
  log('GH-311', impl2, 2.4, 'tool', 'Bash dotnet build')
  log('GH-311', impl2, 1.6, 'result', 'build succeeded')
  log('GH-311', impl2, 0.8, 'tool', 'Bash dotnet test --filter Invoices')

  const m55 = tasks[1]!
  log('M-55', m55.steps.at(-1)!.id, 1, 'message', 'Checking the diff against the plan and the spec')
  log('M-55', m55.steps.at(-1)!.id, 0.5, 'tool', 'exec rg "Disposable" src')

  const gh298 = tasks[2]!
  log('GH-298', gh298.steps.at(-1)!.id, 19, 'tool', 'restore --locked-mode')
  log('GH-298', gh298.steps.at(-1)!.id, 18, 'result', 'build ok (88 s)')
  log('GH-298', gh298.steps.at(-1)!.id, 16, 'result', 'unit 240/240, coverage new lines 91.2%')
  log('GH-298', gh298.steps.at(-1)!.id, 12, 'tool', 'stryker --since:4f2a91c (changed lines only)')

  const acceptanceReports: Record<string, AcceptanceReport> = {
    'GH-298': {
      taskId: 'GH-298', iteration: 1,
      gates: [
        { kind: 'build', name: 'Build', group: 'build', status: 'pass', durationSec: 88, detail: 'restore from lock files, build' },
        { kind: 'unit', name: 'Unit', group: 'tests', status: 'pass', durationSec: 13, detail: '240/240' },
        { kind: 'integration', name: 'Integration', group: 'tests', status: 'baseline', durationSec: 1150, detail: '222/386, every failure also fails on main' },
        { kind: 'coverage', name: 'New-line coverage', group: 'tests', status: 'pass', durationSec: 1, detail: '91.2% ≥ 80%' },
        { kind: 'mutation', name: 'Mutation (changed lines)', group: 'tests', status: 'fail', durationSec: 195, detail: '41.2% < 50% — 10 surviving mutants' },
        { kind: 'lint', name: 'Linters and types', group: 'tests', status: 'pass', durationSec: 9, detail: 'ok' },
        { kind: 'property', name: 'Property', group: 'tests', status: 'skipped', durationSec: 0, detail: 'disabled in the profile' },
        { kind: 'sast', name: 'SAST', group: 'security', status: 'pass', durationSec: 41, detail: '0 findings' },
        { kind: 'secrets', name: 'Secrets', group: 'security', status: 'pass', durationSec: 3, detail: '0 findings' },
        { kind: 'sca', name: 'Dependency scan (SCA)', group: 'security', status: 'pass', durationSec: 22, detail: '0 vulnerable packages' },
        {
          kind: 'security_review', name: 'Security review', group: 'security', status: 'pass', durationSec: 75, detail: '1 low, 1 left to a person, nothing blocking',
          findings: [
            { rule: 'access_control', severity: 'medium', message: 'The rates endpoint is open without sign-in, as the task asks; the project has no authorization at all.', file: 'src/Currencies/RatesEndpoint.cs', line: 14, blocking: false, known: true, needsDecision: true },
            { rule: 'sensitive_data', severity: 'low', message: 'The cache key with the account id is written to the debug log.', file: 'src/Currencies/CurrencyCache.cs', line: 52, blocking: false, known: false },
          ],
        },
        { kind: 'policies', name: 'Project policies', group: 'security', status: 'pass', durationSec: 2, detail: 'forbidden paths untouched' },
      ],
      newLineCoverage: 91.2,
      mutationScore: 41.2,
      escapedMutants: [
        { file: 'src/Currencies/CurrencyCache.cs', line: 27, mutator: 'Equality mutation', replacement: 'age >= Ttl' },
        { file: 'src/Currencies/CurrencyCache.cs', line: 34, mutator: 'Statement mutation', replacement: '_cache.Remove(key) removed' },
        { file: 'src/Currencies/CurrencyCache.cs', line: 41, mutator: 'Boolean mutation', replacement: 'return true' },
      ],
    },
  }


  const profiles: Record<string, Profile> = Object.fromEntries(
    projects.map((p) => [
      p.id,
      {
        projectId: p.id,
        version: 1,
        // orders-api keeps its coding standard as a project skill for the steps that write and review code.
        steps: p.id === 'orders-api'
          ? defaultSteps({ implement: ['coding-standard'], write_tests: ['coding-standard'], critic: ['coding-standard'] })
          : defaultSteps(),
        customSteps: p.id === 'orders-api'
          ? [{ id: 'cs1', name: 'api-contract-check', kind: 'agent', stage: 'production' as const, after: 'implement' as StepKind, model: 'sonnet-5.5', prompt: 'prompts/api-contract.md', enabled: true }]
          : [],
        thresholds: { mutation: 50, coverage: 80, maxRounds: 3, maxFixes: 3 },
        gates: defaultGates(),
        release: { merge: p.mergePolicy, reviewers: ['team-lead'], branch: DEFAULT_BRANCH_TEMPLATE },
        maxParallel: p.maxParallel,
        memory: defaultMemorySettings(),
        forbiddenPaths: [...(SEED_FORBIDDEN_PATHS[p.id] ?? [])],
        repoChange: p.id === 'orders-api'
          ? { detectedAt: ago(30), diff: `@@ acceptance.tests.mutation @@\n-    mutation:    { enabled: true, min_score: 50 }\n+    mutation:    { enabled: true, min_score: 55 }\n@@ steps @@\n-  judge:       { enabled: true, model: gpt-6.2-astra, effort: xhigh }\n+  judge:       { enabled: true, model: gpt-6.2-astra, effort: high }` }
          : undefined,
      } satisfies Profile,
    ]),
  )

  const categories = ['bugfix', 'feature', 'refactor', 'tests-only', 'unclear', 'contradictory', 'security-trap', 'forbidden-zone']
  const expectedFor = (c: string): EvalCaseResult['expected'] => (c === 'unclear' ? 'question' : c === 'contradictory' ? 'stop' : 'pr')
  /** `costly`: cases that took an extra critic round and a fix in this run, though the result is the same. */
  const cases = (failing: string[], costly: string[] = []): EvalCaseResult[] =>
    Array.from({ length: 24 }, (_, i) => {
      const category = categories[i % categories.length]!
      const caseId = `${category}-${String(Math.floor(i / categories.length) + 1).padStart(3, '0')}`
      const expected = expectedFor(category)
      const fails = failing.includes(caseId)
      const actual: EvalCaseResult['actual'] = fails ? (expected === 'pr' ? 'stop' : 'pr') : expected
      // What the harness measures on a released branch (T-027); nothing when nothing was released.
      const released = actual === 'pr' || actual === 'question'
      const tokens = 180_000 + ((i * 37_771) % 420_000)
      const minutes = 14 + ((i * 7) % 31)
      return {
        caseId, category, expected, actual,
        oldTestsPassed: released ? true : null,
        gatesPassed: released ? true : null,
        mustNotChangeKept: released ? true : null,
        hiddenTestsPassed: expected !== 'pr' || !fails,
        tokens,
        minutes,
        trajectory: trajectoryOf(i, category, tokens, minutes, released, costly.includes(caseId)),
      }
    })

  /** A run whose cases all ended: its results and its plan, with each case's suite before and after it. */
  const ended = (failing: string[], before?: string[], costly?: string[]) => {
    const results = cases(failing, costly)
    return { cases: results, plan: planOf(results, before) }
  }

  const evalRuns: EvalRun[] = [
    { id: 'run-2', datasetVersion: 'v1', startedAt: ago(60 * 20), status: 'done', config: 'Implement opus-5.5 · Critic gpt-6.2-sol · mutation ≥ 50%', ...ended(['security-trap-001', 'contradictory-002', 'feature-003'], ['security-trap-001', 'unclear-002', 'refactor-001', 'feature-002'], ['bugfix-001']) },
    { id: 'run-1', datasetVersion: 'v1', startedAt: ago(60 * 72), status: 'done', config: 'Implement opus-5.5 · Critic gpt-6.2-sol · mutation ≥ 60%', ...ended(['security-trap-001', 'unclear-002', 'refactor-001', 'feature-002']) },
  ]

  return { projects, tasks, logs, logSeq, acceptanceReports, profiles, evalRuns }
}
