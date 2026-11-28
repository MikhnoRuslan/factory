// Seed of project memory for the mock Factory API (ADR-0018). All names are invented.
import type { Evidence, MemoryEvent, MemoryFact, MemoryFactStatus, MemoryFactType, MemorySource, TaskId } from '../types'

const MIN = 60_000
const DAY = 24 * 60 * MIN

type Row = [type: MemoryFactType, area: string, text: string, scope: string[], source: MemorySource, status?: MemoryFactStatus, extra?: Partial<MemoryFact>]

const ordersApi: Row[] = [
  ['command', 'Build', 'Integration tests need the compose services up: `podman compose -f tests/compose.yml up -d` before `dotnet test --filter Category=Integration`.', ['tests/**'], { kind: 'acceptance', taskId: 'GH-298' }],
  ['flaky_test', 'Tests', '`OrderExpiryTests.ExpiresAfterTtl` depends on wall-clock time and fails about once in 30 runs; it passes on retry.', ['tests/Orders/OrderExpiryTests.cs'], { kind: 'acceptance', taskId: 'GH-298' }],
  ['convention', 'API', 'Validation errors are returned as RFC 7807 problem details through `ValidationProblem()`, never as a plain string body.', ['src/Api/**'], { kind: 'pr_review', taskId: 'GH-301', author: 'team-lead' }],
  ['convention', 'API', 'Controllers stay thin: business rules live in `src/Orders/Application`, controllers only map requests and responses.', ['src/Api/**', 'src/Orders/**'], { kind: 'manual' }],
  ['decision', 'Caching', 'Reference data is cached in memory with event-based invalidation, not in Redis: one instance per environment, and Redis was rejected to keep tests free of an extra service.', ['src/Currencies/**'], { kind: 'human_answer', taskId: 'GH-298' }],
  ['pitfall', 'Caching', '`CurrencyCache` is a singleton; injecting a scoped `DbContext` into it fails only at runtime, not at build time.', ['src/Currencies/CurrencyCache.cs'], { kind: 'agent', taskId: 'GH-298', step: 'implement' }, 'active',
    { evidence: [{ kind: 'code', ref: 'src/Currencies/DependencyInjection.cs:18', quote: 'services.AddSingleton<CurrencyCache>();' }, { kind: 'log', ref: 'GH-298 · Implement log', quote: 'Cannot consume scoped service \'OrdersDbContext\' from singleton' }] }],
  ['overview', 'Orders', 'Orders module: `Order` aggregate in `Domain`, commands in `Application/Commands`, EF Core mapping in `Infrastructure/OrderConfiguration.cs`; state changes publish `OrderChanged` through the outbox.', ['src/Orders/**'], { kind: 'agent', taskId: 'GH-301', step: 'refinement' }, 'active',
    { evidence: [{ kind: 'code', ref: 'src/Orders/Infrastructure/OrderConfiguration.cs' }, { kind: 'doc', ref: 'docs/architecture.md', quote: 'Domain events leave the service through the outbox table.' }] }],
  ['convention', 'Logging', 'Use structured logging with message templates (`{OrderId}`), never string interpolation in log calls.', ['src/**'], { kind: 'pr_review', taskId: 'GH-301', author: 'team-lead' }],
  ['convention', 'Logging', 'The correlation id is taken from `X-Correlation-Id` by `CorrelationMiddleware` and pushed to the log scope; new code must not read the header directly.', ['src/Api/Middleware/**'], { kind: 'agent', taskId: 'GH-301', step: 'implement' }, 'stale',
    { staleReason: { code: 'contradiction', taskId: 'M-55', note: '`CorrelationMiddleware` was renamed to `RequestContextMiddleware`.' } }],
  ['command', 'Build', 'Run `dotnet format --verify-no-changes` before acceptance; the lint gate uses the same command.', [], { kind: 'acceptance', taskId: 'GH-301' }],
  ['convention', 'Tests', 'Unit tests use xUnit + FluentAssertions; test names follow `Method_State_Result`.', ['tests/**'], { kind: 'repo' }, 'active',
    { evidence: [{ kind: 'doc', ref: 'CONTRIBUTING.md', quote: 'Name tests Method_State_Result.' }] }],
  ['pitfall', 'Database', 'Migrations are generated against PostgreSQL 16; `HasDefaultValueSql("now()")` breaks the SQLite provider used by old unit tests.', ['src/Orders/Infrastructure/Migrations/**'], { kind: 'agent', taskId: 'GH-298', step: 'implement' }],
  ['decision', 'API', 'Pagination is offset-based with `page` and `pageSize` (max 100) and the total in the `X-Total-Count` header, as agreed for all list endpoints.', ['src/Api/**'], { kind: 'human_answer', taskId: 'M-55' }],
  ['convention', 'Security', 'Email addresses and phone numbers are masked in logs through `PiiMasker`; never log request bodies of the sign-up endpoints.', ['src/**'], { kind: 'manual' }],
  ['command', 'Tests', 'Mutation testing: `dotnet stryker --since:<base-sha>`; a branch name does not work for `--since` in this repo.', [], { kind: 'acceptance', taskId: 'GH-298' }],
  ['pitfall', 'Tests', 'Integration tests share one database per run; tests must create their own customer instead of relying on seeded ids.', ['tests/Integration/**'], { kind: 'agent', taskId: 'GH-298', step: 'acceptance' }],
  ['convention', 'API', 'New endpoints get an `[ProducesResponseType]` for every status code so that the OpenAPI contract check passes.', ['src/Api/**'], { kind: 'agent', taskId: 'GH-301', step: 'custom' }],
  ['overview', 'Currencies', 'Currencies module: `CurrencyCache` wraps `ICurrencyRepository`; `CurrencyUpdatedHandler` invalidates the cache; rates come from the nightly import job.', ['src/Currencies/**'], { kind: 'agent', taskId: 'GH-298', step: 'planning' }],
  ['decision', 'Validation', 'Disposable email domains are checked against the list in `config/disposable-domains.txt`, not an external service: the API must work offline in tests.', ['src/Orders/Application/Validation/**'], { kind: 'human_answer', taskId: 'M-55' }],
  ['convention', 'Validation', 'Request validation uses FluentValidation validators registered by assembly scan; one validator per request type.', ['src/Orders/Application/**'], { kind: 'agent', taskId: 'M-55', step: 'refinement' }],
  ['pitfall', 'Build', 'The solution builds with `TreatWarningsAsErrors`; nullable warnings in new code fail the build gate.', [], { kind: 'acceptance', taskId: 'GH-301' }],
  ['convention', 'Git', 'Commit messages are in English and in the imperative mood; the factory branch prefix is `factory/`.', [], { kind: 'repo' }],
  ['command', 'Tests', 'Property-based tests run with `dotnet test --filter Category=Property` and take about 4 minutes.', ['tests/**'], { kind: 'agent', taskId: 'M-55', step: 'write_tests' }, 'active',
    { evidence: [{ kind: 'doc', ref: 'tests/README.md', quote: 'dotnet test --filter Category=Property' }, { kind: 'log', ref: 'M-55 · Write tests log', quote: 'Passed! 212 tests, 3m 58s' }] }],
  ['convention', 'Validation', 'Error messages of validators are taken from `Resources/Validation.resx`, not hard-coded.', ['src/Orders/Application/Validation/**'], { kind: 'agent', taskId: 'M-55', step: 'implement' }],
  ['pitfall', 'API', 'Returning 409 for duplicate emails leaks which addresses are registered; the team prefers 400 with a generic message.', ['src/Api/**'], { kind: 'pr_review', taskId: 'GH-301', author: 'security-champion' }],
  ['flaky_test', 'Tests', '`RateLimitTests.BlocksAfterLimit` is timing-sensitive on a loaded machine.', ['tests/Api/RateLimitTests.cs'], { kind: 'acceptance', taskId: 'GH-298' }],
  ['convention', 'Caching', 'Cache entries live for 5 minutes by default.', ['src/Currencies/**'], { kind: 'agent', taskId: 'GH-301', step: 'implement' }, 'active',
    { evidence: [{ kind: 'code', ref: 'src/Shared/Caching/CacheDefaults.cs:7', quote: 'DefaultTtl = TimeSpan.FromMinutes(5)' }] }],
  ['command', 'Build', 'Generate the API client with `scripts/gen-client.ps1`.', ['scripts/gen-client.ps1'], { kind: 'agent', taskId: 'GH-301', step: 'implement' }, 'stale',
    { staleReason: { code: 'path_deleted', path: 'scripts/gen-client.ps1' } }],
  // History.
  ['convention', 'Tests', 'Unit tests use NUnit.', ['tests/**'], { kind: 'repo' }, 'retired'],
  // Contradicts MF-27: waits for a human, who sees both facts side by side.
  ['convention', 'Caching', 'Reference data cache entries live for 10 minutes and are dropped early by `CurrencyUpdated`.', ['src/Currencies/**'], { kind: 'agent', taskId: 'GH-298', step: 'implement' }, 'conflict',
    { conflict: { factId: 'MF-27', note: 'TTL differs: 10 minutes for reference data vs a 5-minute default.' },
      evidence: [{ kind: 'code', ref: 'src/Currencies/CurrencyCacheOptions.cs:9', quote: 'Ttl = TimeSpan.FromMinutes(10)' }, { kind: 'ticket', ref: 'GH-298', quote: 'Cache the currency reference data for 10 minutes' }] }],
]

const billing: Row[] = [
  ['command', 'Build', 'The payment provider sandbox needs `PAY_SANDBOX=1`; without it integration tests try the real endpoint and time out.', ['tests/Integration/**'], { kind: 'acceptance', taskId: 'GH-288' }],
  ['pitfall', 'Payments', 'SDK v4 of the payment provider changed webhook signatures; the old `VerifySignature` silently accepts unsigned payloads.', ['src/Payments/**'], { kind: 'human_decision', taskId: 'GH-288' }],
  ['decision', 'Invoices', 'Invoice lists are paged by `page`/`pageSize`; cursor paging was rejected because the accounting export needs page numbers.', ['src/Invoices/**'], { kind: 'human_answer', taskId: 'GH-311' }],
  ['convention', 'Money', 'Amounts are `decimal` with the currency next to them (`Money` value object), never `double`.', ['src/**'], { kind: 'manual' }],
  ['overview', 'Invoices', 'Invoices module: read side uses Dapper queries in `Invoices/Queries`, write side EF Core.', ['src/Invoices/**'], { kind: 'agent', taskId: 'GH-311', step: 'refinement' }],
  ['decision', 'Invoices', 'Invoice lists should use cursor paging (an `after` token) to stay stable under concurrent inserts.', ['src/Invoices/**'], { kind: 'agent', taskId: 'GH-311', step: 'planning' }, 'conflict',
    { conflict: { factId: 'MB-3', note: 'MB-3 is a human decision for page numbers; this proposes cursor paging.' },
      evidence: [{ kind: 'doc', ref: 'docs/api-guidelines.md', quote: 'Prefer cursor pagination for append-heavy collections.' }] }],
]

const docsPortal: Row[] = [
  ['convention', 'UI', 'Date pickers use the shared `DateRange` component and ISO dates in the URL.', ['web/src/**'], { kind: 'agent', taskId: 'M-52', step: 'implement' }],
  ['command', 'Build', 'Front-end tests: `npm run test -- --run` inside `web/`.', ['web/**'], { kind: 'acceptance', taskId: 'M-52' }],
  ['pitfall', 'Health', 'The broker health check must time out within 2 s, otherwise the orchestrator restarts the pod.', ['src/Health/**'], { kind: 'human_answer', taskId: 'GH-295' }],
]

/** Candidates the curator dropped because nothing backed them: guesses are not facts. */
const dropped: { projectId: string; taskId: TaskId; note: string }[] = [
  { projectId: 'orders-api', taskId: 'GH-298', note: 'The build probably also needs Node for front-end assets.' },
  { projectId: 'orders-api', taskId: 'M-55', note: 'Integration tests are likely faster with --no-build.' },
  { projectId: 'billing-service', taskId: 'GH-311', note: 'The Payments module looks like legacy code nobody touches.' },
]

/** Facts the seeded tasks were given and cited, for the task page's memory card. */
const receipts: Record<TaskId, { given: string[]; cited: string[]; learned: string[] }> = {
  'GH-298': { given: ['MF-1', 'MF-2', 'MF-5', 'MF-6', 'MF-15', 'MF-18'], cited: ['MF-1', 'MF-5', 'MF-15'], learned: ['MF-6', 'MF-12', 'MF-16', 'MF-30'] },
  'M-55': { given: ['MF-3', 'MF-4', 'MF-9', 'MF-13', 'MF-14', 'MF-20'], cited: ['MF-3', 'MF-20'], learned: ['MF-23', 'MF-24'] },
  'GH-301': { given: ['MF-3', 'MF-8', 'MF-10', 'MF-11'], cited: ['MF-8'], learned: ['MF-7', 'MF-9', 'MF-17'] },
  'GH-311': { given: ['MB-4'], cited: ['MB-4'], learned: ['MB-5', 'MB-6'] },
  'M-52': { given: [], cited: [], learned: ['MD-1'] },
}

/** Evidence a fact gets from its source when the row does not list its own. */
function evidenceFrom(source: MemorySource, scope: string[]): Evidence[] {
  switch (source.kind) {
    case 'acceptance': return [{ kind: 'log', ref: `${source.taskId} · acceptance report` }]
    case 'human_answer': return [{ kind: 'human', ref: `answer in ${source.taskId}` }]
    case 'human_decision': return [{ kind: 'human', ref: `STOP decision in ${source.taskId}` }]
    case 'pr_review': return [{ kind: 'pr_comment', ref: `${source.taskId} · ${source.author}` }]
    case 'agent': return [{ kind: 'code', ref: scope[0]?.replace(/\*\*$/, '') ?? 'repository' }]
    case 'manual': return [{ kind: 'human', ref: 'added by hand' }]
    case 'repo': return [{ kind: 'doc', ref: '.factory/memory.md' }]
  }
}

export function memorySeed(now: number) {
  const facts: MemoryFact[] = []
  const build = (projectId: string, prefix: string, rows: Row[]) =>
    rows.forEach(([type, area, text, scope, source, status = 'active', extra], i) => {
      const createdAt = now - (rows.length - i) * 0.9 * DAY
      const fresh = status === 'conflict'
      facts.push({
        id: `${prefix}-${i + 1}`, projectId, type, area, text, scope, source, status,
        evidence: evidenceFrom(source, scope),
        createdAt, updatedAt: createdAt,
        given: fresh ? 0 : 3 + ((i * 7) % 23),
        cited: fresh ? 0 : (i * 5) % 9,
        lastGivenAt: fresh ? undefined : now - ((i * 37) % 600) * MIN,
        ...extra,
      })
    })
  build('orders-api', 'MF', ordersApi)
  build('billing-service', 'MB', billing)
  build('docs-portal', 'MD', docsPortal)
  // The unused fact is old on purpose: lint suggests removing facts nobody was given for months.
  facts.push({
    id: 'MD-4', projectId: 'docs-portal', type: 'command', area: 'Build', text: 'Docs are built with `mkdocs build --strict`.', scope: ['docs/**'],
    evidence: [{ kind: 'doc', ref: '.factory/memory.md' }], source: { kind: 'repo' }, status: 'stale', staleReason: { code: 'unused', days: 190 },
    createdAt: now - 200 * DAY, updatedAt: now - 2 * DAY, given: 1, cited: 0,
  })

  let seq = 0
  const events: MemoryEvent[] = []
  const event = (e: Omit<MemoryEvent, 'id'>) => events.push({ id: ++seq, ...e })
  for (const f of facts) {
    const taskId = 'taskId' in f.source ? f.source.taskId : undefined
    const kind = f.source.kind === 'manual' ? 'added' : f.source.kind === 'repo' ? 'imported' : f.status === 'conflict' ? 'conflict' : 'learned'
    event({ projectId: f.projectId, at: f.createdAt, kind, actor: kind === 'added' ? 'human' : kind === 'imported' ? 'orchestrator' : 'curator', factId: f.id, taskId })
    if (f.status === 'stale') {
      const byAgent = f.staleReason?.code === 'contradiction' ? f.staleReason.taskId : undefined
      event({ projectId: f.projectId, at: Math.max(f.createdAt + 60 * MIN, now - 2 * DAY), kind: 'flagged', actor: byAgent ? 'curator' : 'lint', factId: f.id, taskId: byAgent })
    }
    if (f.status === 'retired') event({ projectId: f.projectId, at: f.createdAt + 3 * 60 * MIN, kind: 'retired', actor: 'human', factId: f.id })
  }
  // A duplicate candidate adds its evidence to the existing fact instead of creating a new one.
  event({ projectId: 'orders-api', at: now - 3 * DAY, kind: 'merged', actor: 'curator', factId: 'MF-1', taskId: 'M-55' })
  dropped.forEach((d, i) => event({ projectId: d.projectId, at: now - (4 - i) * DAY, kind: 'dropped', actor: 'curator', taskId: d.taskId, note: d.note }))
  for (const projectId of ['orders-api', 'billing-service', 'docs-portal']) {
    const own = facts.filter((f) => f.projectId === projectId)
    const flagged = own.filter((f) => f.status === 'stale' && f.staleReason?.code !== 'contradiction').length
    event({ projectId, at: now - 2 * DAY, kind: 'lint', actor: 'lint', counts: { checked: own.filter((f) => f.status === 'active').length, flagged } })
  }
  events.sort((a, b) => a.at - b.at)
  const withDropped = Object.fromEntries(Object.entries(receipts).map(([task, r]) => [task, { ...r, dropped: dropped.filter((d) => d.taskId === task).map((d) => d.note) }]))
  // Every API instance gets its own copy: the module-level rows and receipts must never be mutated.
  return structuredClone({ facts, events, eventSeq: seq, receipts: withDropped })
}
