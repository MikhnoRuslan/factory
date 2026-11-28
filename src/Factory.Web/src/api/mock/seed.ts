// Seed data for the mock Factory API. All names are invented.
import type {
  AcceptanceReport,
  EvalCaseResult,
  EvalRun,
  LogLine,
  Profile,
  Project,
  StepKind,
  StepRun,
  StepSetting,
  Task,
} from '../types'

const MIN = 60_000

export function seed(now: number) {
  const ago = (minutes: number) => now - minutes * MIN
  let stepSeq = 0
  const step = (s: Omit<StepRun, 'id' | 'tokens'> & { tokens?: number }): StepRun => ({
    id: `s${++stepSeq}`,
    tokens: 0,
    ...s,
  })

  const projects: Project[] = [
    { id: 'orders-api', name: 'orders-api', color: '#5e6ad2', scm: 'github', mergePolicy: 'pr_only', maxParallel: 2 },
    { id: 'billing-service', name: 'billing-service', color: '#2f9e5b', scm: 'bitbucket', mergePolicy: 'auto_merge', maxParallel: 2 },
    { id: 'docs-portal', name: 'docs-portal', color: '#c9a20a', scm: 'github', mergePolicy: 'pr_only', maxParallel: 2 },
  ]

  const refine = (minutes: number, tokens = 22_000) =>
    step({ kind: 'refinement', name: 'Refinement', executor: 'claude', model: 'opus-5.5', state: 'done', startedAt: ago(minutes), finishedAt: ago(minutes - 2), tokens, verdict: 'вопросов нет' })
  const plan = (minutes: number, tokens = 96_000) =>
    step({ kind: 'planning', name: 'Planning', executor: 'claude', model: 'opus-5.5 + gpt-6.2-astra', state: 'done', startedAt: ago(minutes), finishedAt: ago(minutes - 4), tokens, verdict: 'план из 4 шагов' })
  const approve = (minutes: number) =>
    step({ kind: 'plan_approval', name: 'Plan approval', executor: 'human', state: 'done', startedAt: ago(minutes), finishedAt: ago(minutes - 3), verdict: 'утверждён' })
  const implement = (round: number, state: StepRun['state'], minutes: number, tokens: number, fix?: number) =>
    step({ kind: 'implement', name: 'Implement', executor: 'claude', model: 'opus-5.5', state, round, fix, startedAt: ago(minutes), finishedAt: state === 'running' ? undefined : ago(minutes - 6), tokens })
  const writeTests = (round: number, minutes: number, tokens = 38_000) =>
    step({ kind: 'write_tests', name: 'Write tests', executor: 'claude', model: 'sonnet-5.5', state: 'done', round, startedAt: ago(minutes), finishedAt: ago(minutes - 3), tokens })
  const critic = (round: number, state: StepRun['state'], minutes: number, verdict?: string, tokens = 31_000, fix?: number) =>
    step({ kind: 'critic', name: 'Critic', executor: 'codex', model: 'gpt-6.2-sol', state, round, fix, startedAt: ago(minutes), finishedAt: state === 'running' ? undefined : ago(minutes - 2), tokens, verdict })
  const acceptance = (state: StepRun['state'], minutes: number, verdict?: string, fix?: number) =>
    step({ kind: 'acceptance', name: 'Приёмка', executor: 'tool', state, fix, startedAt: ago(minutes), finishedAt: state === 'running' ? undefined : ago(minutes - 5), verdict })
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
      id: 'GH-311', title: 'Пагинация в списке счетов', description: 'Добавить постраничную выдачу в GET /invoices: параметры page и pageSize, общее количество в заголовке.',
      projectId: 'billing-service', source: 'github', status: 'running', createdAt: ago(55), updatedAt: ago(1), criticRound: 2, fixCount: 0,
      steps: [refine(55), plan(52), implement(1, 'done', 46, 140_000), writeTests(1, 39), critic(1, 'done', 35, 'reject · 3 замечания'),
        implement(2, 'running', 4.4, 123_000)],
    },
    {
      id: 'M-55', title: 'Валидация email при регистрации', description: 'Проверять формат email и запрещать одноразовые домены. Ошибка 400 с понятным текстом.',
      projectId: 'orders-api', source: 'manual', status: 'running', createdAt: ago(40), updatedAt: ago(1), criticRound: 1, fixCount: 0,
      steps: [refine(40), plan(37), approve(32), implement(1, 'done', 28, 88_000), writeTests(1, 21), critic(1, 'running', 1, undefined, 9_000)],
    },
    {
      id: 'GH-298', title: 'Кэширование справочника валют', description: 'Кэшировать справочник валют на 10 минут с инвалидацией по событию обновления.',
      projectId: 'orders-api', source: 'github', status: 'running', createdAt: ago(90), updatedAt: ago(2), criticRound: 1, fixCount: 1,
      steps: [refine(90), plan(86), implement(1, 'done', 80, 160_000), writeTests(1, 72), critic(1, 'done', 68, 'accept'),
        acceptance('failed', 63, 'mutation 41% < 50%'), implement(1, 'done', 45, 74_000, 1), critic(1, 'done', 37, 'accept', 31_000, 1),
        acceptance('running', 19, undefined, 1)],
    },
    {
      id: 'GH-305', title: 'Удалить устаревший эндпоинт /v1/export', description: 'Эндпоинт /v1/export не используется с прошлого квартала, удалить вместе с тестами.',
      projectId: 'orders-api', source: 'github', status: 'queued', createdAt: ago(8), updatedAt: ago(8), criticRound: 0, fixCount: 0, steps: [],
      queueReason: 'нет свободного слота 2/2',
    },
    {
      id: 'M-49', title: 'Переименовать поля DTO отчётов', description: 'Привести имена полей DTO отчётов к camelCase, сохранив обратную совместимость.',
      projectId: 'docs-portal', source: 'manual', status: 'paused', createdAt: ago(130), updatedAt: ago(70), criticRound: 0, fixCount: 0,
      steps: [refine(130), plan(126), approve(120, )],
    },
    {
      id: 'PAY-142', title: 'Retry policy для вебхуков', description: 'Повторять доставку вебхуков с экспоненциальной задержкой и ограничением числа попыток из конфигурации.',
      projectId: 'billing-service', source: 'jira', status: 'waiting_human', createdAt: ago(150), updatedAt: ago(12), criticRound: 3, fixCount: 0,
      steps: [refine(150), plan(146), implement(1, 'done', 140, 110_000), writeTests(1, 132), critic(1, 'done', 128, 'reject · 4 замечания'),
        implement(2, 'done', 120, 95_000), writeTests(2, 112), critic(2, 'done', 108, 'reject · 1 замечание'),
        implement(3, 'done', 100, 102_000), writeTests(3, 92), critic(3, 'done', 88, 'reject · 2 замечания'),
        step({ kind: 'judge', name: 'Judge', executor: 'codex', model: 'gpt-6.2-astra', state: 'failed', startedAt: ago(20), finishedAt: ago(12), tokens: 64_000, verdict: 'не может решить' })],
      waiting: {
        kind: 'stop', since: ago(12), summary: 'Критик отклонил 3 раунда, судья не выбрал между раундами 2 и 3: по-разному понят лимит повторов.',
        decision: {
          reason: 'Критик отклонил 3 раунда, судья не уверен в выборе',
          judge: { verdict: 'undecided', rationale: 'Раунды 2 и 3 по-разному трактуют spec: в раунде 2 лимит повторов константа 5, в раунде 3 берётся из конфигурации и при превышении бросается исключение. Spec не уточняет, что делать после последней попытки — нужно решение человека.' },
          rounds: [
            { round: 1, commit: 'a41c9e2', added: 9, removed: 2, diff: diffA, critic: { verdict: 'reject', remarks: [
              { severity: 'high', text: 'После последней попытки возвращается нулевая задержка — бесконечный цикл повторов', file: 'WebhookRetryPolicy.cs', line: 21 },
              { severity: 'medium', text: 'Нет верхней границы задержки', file: 'WebhookRetryPolicy.cs', line: 22 },
              { severity: 'medium', text: 'Нет тестов на граничное число попыток' },
              { severity: 'low', text: 'Опция MaxAttempts не валидируется на старте' }] } },
            { round: 2, commit: 'c07d1b8', added: 4, removed: 2, diff: diffB, critic: { verdict: 'reject', remarks: [
              { severity: 'medium', text: 'Лимит попыток зашит константой, в spec сказано «из конфигурации»', file: 'WebhookRetryPolicy.cs', line: 13 }] } },
            { round: 3, commit: 'f93e5a1', added: 6, removed: 2, diff: diffC, critic: { verdict: 'reject', remarks: [
              { severity: 'medium', text: 'Исключение после лимита ломает обработчик очереди: сообщение не уходит в dead-letter', file: 'WebhookRetryPolicy.cs', line: 19 },
              { severity: 'low', text: 'Новое исключение не задокументировано' }] } },
          ],
        },
      },
    },
    {
      id: 'M-58', title: 'Экспорт заказов в CSV', description: 'Добавить выгрузку заказов в CSV за выбранный период.',
      projectId: 'orders-api', source: 'manual', status: 'waiting_human', createdAt: ago(9), updatedAt: ago(5), criticRound: 0, fixCount: 0,
      steps: [step({ kind: 'refinement', name: 'Refinement', executor: 'claude', model: 'opus-5.5', state: 'waiting', startedAt: ago(9), tokens: 18_000, verdict: '2 вопроса' })],
      waiting: {
        kind: 'answers', since: ago(5), summary: 'Какой формат даты? Нужен ли фильтр по статусу заказа?',
        questions: [
          { id: 'q1', text: 'В каком формате выводить даты: ISO 8601 (2026-11-28T10:00:00Z) или локальный (28.11.2026 10:00)?' },
          { id: 'q2', text: 'Нужен ли фильтр по статусу заказа, или выгружать все заказы за период?' },
        ],
      },
    },
    {
      id: 'M-61', title: 'Rate limiting для публичного API', description: 'Ограничить частоту запросов к публичному API по ключу клиента.',
      projectId: 'orders-api', source: 'manual', status: 'waiting_human', createdAt: ago(14), updatedAt: ago(2), criticRound: 0, fixCount: 0,
      steps: [refine(14, 15_000), step({ kind: 'planning', name: 'Planning', executor: 'claude', model: 'opus-5.5 + gpt-6.2-astra', state: 'done', startedAt: ago(10), finishedAt: ago(3), tokens: 104_000, verdict: 'план из 4 шагов' }),
        step({ kind: 'plan_approval', name: 'Plan approval', executor: 'human', state: 'waiting', startedAt: ago(2) })],
      waiting: {
        kind: 'plan_approval', since: ago(2), summary: 'План готов: 4 шага, затронуты middleware и конфигурация. Codex предложил альтернативу.',
        plan: {
          summary: 'Fixed window limiter на встроенном RateLimiter ASP.NET Core, ключ — заголовок X-Client-Key, лимиты из конфигурации.',
          steps: ['Добавить секцию RateLimiting в конфигурацию с лимитами по умолчанию и по клиентам', 'Подключить RateLimiter middleware с политикой по заголовку X-Client-Key',
            'Отдавать 429 с заголовком Retry-After', 'Интеграционные тесты: превышение лимита, разные клиенты, запрос без ключа'],
          files: ['Program.cs', 'Configuration/RateLimitingOptions.cs', 'appsettings.json', 'tests/RateLimitingTests.cs'],
          risks: ['Запросы без X-Client-Key: ограничивать общим лимитом или отклонять — уточнить', 'При нескольких инстансах лимит считается на инстанс'],
          alternative: { summary: 'Codex предлагает sliding window и распределённый счётчик в Redis.', differences: ['Точный лимит при нескольких инстансах', 'Новая зависимость от Redis в тестах и окружении'] },
        },
      },
    },
    {
      id: 'GH-301', title: 'Логирование корреляционного id', description: 'Прокидывать X-Correlation-Id во все логи запроса.',
      projectId: 'orders-api', source: 'github', status: 'done', outcome: 'merged', createdAt: ago(200), updatedAt: ago(14), criticRound: 1, fixCount: 0, prUrl: 'https://example.com/pull/1',
      steps: [refine(200), plan(196), implement(1, 'done', 190, 70_000), writeTests(1, 182), critic(1, 'done', 178, 'accept'), acceptance('done', 176, 'все гейты зелёные'), publish(15, 'PR #412, смёржен')],
    },
    {
      id: 'M-52', title: 'Фильтр по дате в отчётах', description: 'Фильтр по диапазону дат на странице отчётов.',
      projectId: 'docs-portal', source: 'manual', status: 'done', outcome: 'pr_open', createdAt: ago(260), updatedAt: ago(40), criticRound: 2, fixCount: 0, prUrl: 'https://example.com/pull/1',
      steps: [refine(260), plan(256), approve(250), implement(1, 'done', 245, 90_000), writeTests(1, 236), critic(1, 'done', 232, 'reject · 1 замечание'),
        implement(2, 'done', 225, 40_000), writeTests(2, 218), critic(2, 'done', 214, 'accept'), acceptance('done', 210, 'все гейты зелёные'), publish(41, 'PR #88 ждёт ревью')],
    },
    {
      id: 'GH-288', title: 'Миграция на новый SDK оплаты', description: 'Перевести интеграцию с платёжным провайдером на SDK v4.',
      projectId: 'billing-service', source: 'github', status: 'cancelled', outcome: 'cancelled', createdAt: ago(400), updatedAt: ago(60), criticRound: 1, fixCount: 3,
      stopReason: '3 фикса не помогли, задачу отменил человек',
      steps: [refine(400), plan(396), implement(1, 'done', 390, 180_000), writeTests(1, 380), critic(1, 'done', 376, 'accept'),
        acceptance('failed', 370, 'integration: 4 теста'), implement(1, 'done', 360, 60_000, 1), acceptance('failed', 350, 'integration: 2 теста', 1),
        implement(1, 'done', 340, 55_000, 2), acceptance('failed', 330, 'integration: 2 теста', 2), implement(1, 'done', 320, 52_000, 3), acceptance('failed', 310, 'integration: 1 тест', 3)],
    },
    {
      id: 'GH-295', title: 'Health-check для очереди', description: 'Добавить проверку доступности брокера сообщений в /health.',
      projectId: 'docs-portal', source: 'github', status: 'done', outcome: 'merged', createdAt: ago(300), updatedAt: ago(120), criticRound: 1, fixCount: 0, prUrl: 'https://example.com/pull/1',
      steps: [refine(300), plan(296), implement(1, 'done', 290, 45_000), writeTests(1, 284), critic(1, 'done', 280, 'accept'), acceptance('done', 276, 'все гейты зелёные'), publish(121, 'PR #57, смёржен')],
    },
  ]

  // Finished history of the last 30 days, so lists have more than one page.
  const subjects = ['отчёта по продажам', 'карточки клиента', 'списка счетов', 'экспорта в Excel', 'поиска по каталогу', 'уведомлений по email',
    'журнала аудита', 'импорта прайс-листа', 'страницы настроек', 'API тарифов', 'выгрузки платежей', 'справочника стран']
  const verbs = ['Ускорить загрузку', 'Добавить сортировку для', 'Исправить ошибку', 'Покрыть тестами модуль', 'Добавить фильтры для', 'Упростить код']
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
    steps.push(cancelled ? acceptance('failed', start - 40, 'integration: 2 теста') : acceptance('done', start - 40, 'все гейты зелёные'))
    if (merged) steps.push(publish(end, `PR #${300 + i}, смёржен`))
    tasks.push({
      id,
      // 12 subjects × a verb shifted every cycle gives 72 distinct titles.
      title: `${verbs[(i + Math.floor(i / subjects.length)) % verbs.length]} ${subjects[i % subjects.length]}`,
      description: 'Задача из истории проекта.',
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
      ...(cancelled && { stopReason: 'отменена человеком' }),
    })
  }

  const logs: Record<string, LogLine[]> = {}
  let logSeq = 0
  const log = (taskId: string, stepId: string, minutesAgo: number, kind: LogLine['kind'], text: string) => {
    ;(logs[taskId] ??= []).push({ id: ++logSeq, at: ago(minutesAgo), stepId, kind, text })
  }
  const gh311 = tasks[0]!
  const impl2 = gh311.steps.at(-1)!.id
  log('GH-311', gh311.steps[0]!.id, 55, 'result', 'Refinement: вопросов нет, spec сформирован')
  log('GH-311', gh311.steps[4]!.id, 35, 'result', 'Critic: reject — 3 замечания (нет общего количества в заголовке, pageSize без верхней границы, нет теста на пустую страницу)')
  log('GH-311', impl2, 4.4, 'message', 'Раунд 2: исправляю замечания критика')
  log('GH-311', impl2, 4.2, 'tool', 'Read src/Invoices/InvoicesController.cs')
  log('GH-311', impl2, 3.9, 'tool', 'Edit src/Invoices/InvoicesController.cs')
  log('GH-311', impl2, 3.1, 'tool', 'Edit src/Invoices/InvoiceQuery.cs')
  log('GH-311', impl2, 2.4, 'tool', 'Bash dotnet build')
  log('GH-311', impl2, 1.6, 'result', 'build succeeded')
  log('GH-311', impl2, 0.8, 'tool', 'Bash dotnet test --filter Invoices')

  const m55 = tasks[1]!
  log('M-55', m55.steps.at(-1)!.id, 1, 'message', 'Сверяю diff с планом и spec')
  log('M-55', m55.steps.at(-1)!.id, 0.5, 'tool', 'exec rg "Disposable" src')

  const gh298 = tasks[2]!
  log('GH-298', gh298.steps.at(-1)!.id, 19, 'tool', 'restore --locked-mode')
  log('GH-298', gh298.steps.at(-1)!.id, 18, 'result', 'build ok (88 s)')
  log('GH-298', gh298.steps.at(-1)!.id, 16, 'result', 'unit 240/240, coverage new lines 91.2%')
  log('GH-298', gh298.steps.at(-1)!.id, 12, 'tool', 'stryker --since:4f2a91c (только изменённые строки)')

  const acceptanceReports: Record<string, AcceptanceReport> = {
    'GH-298': {
      taskId: 'GH-298', iteration: 1,
      gates: [
        { name: 'Build', group: 'build', status: 'pass', durationSec: 88, detail: 'restore по lock-файлам, сборка' },
        { name: 'Unit', group: 'tests', status: 'pass', durationSec: 13, detail: '240/240' },
        { name: 'Integration', group: 'tests', status: 'baseline', durationSec: 1150, detail: '222/386, все падения есть на main' },
        { name: 'Покрытие новых строк', group: 'tests', status: 'pass', durationSec: 1, detail: '91.2% ≥ 80%' },
        { name: 'Mutation (изменённые строки)', group: 'tests', status: 'fail', durationSec: 195, detail: '41.2% < 50% — 10 выживших мутантов' },
        { name: 'Линтеры и типы', group: 'tests', status: 'pass', durationSec: 9, detail: 'ok' },
        { name: 'Property', group: 'tests', status: 'skipped', durationSec: 0, detail: 'выключено в профиле' },
        { name: 'SAST', group: 'security', status: 'pass', durationSec: 41, detail: '0 находок' },
        { name: 'Secrets', group: 'security', status: 'pass', durationSec: 3, detail: '0 находок' },
        { name: 'Codex security review', group: 'security', status: 'pass', durationSec: 75, detail: '1 low, блокирующих нет' },
      ],
      newLineCoverage: 91.2,
      mutationScore: 41.2,
      escapedMutants: [
        { file: 'src/Currencies/CurrencyCache.cs', line: 27, mutator: 'Equality mutation', replacement: 'age >= Ttl' },
        { file: 'src/Currencies/CurrencyCache.cs', line: 34, mutator: 'Statement mutation', replacement: '_cache.Remove(key) удалён' },
        { file: 'src/Currencies/CurrencyCache.cs', line: 41, mutator: 'Boolean mutation', replacement: 'return true' },
      ],
    },
  }

  const stepSettings = (): StepSetting[] => [
    { kind: 'refinement', name: 'Refinement', fundamental: true, enabled: true, executor: 'claude', model: 'opus-5.5', effort: 'high' },
    { kind: 'planning', name: 'Planning', fundamental: true, enabled: true, executor: 'claude', model: 'opus-5.5 + gpt-6.2-astra', effort: 'xhigh' },
    { kind: 'plan_approval', name: 'Plan approval', fundamental: true, enabled: true, executor: 'human' },
    { kind: 'implement', name: 'Implement', fundamental: true, enabled: true, executor: 'claude', model: 'opus-5.5', effort: 'high' },
    { kind: 'write_tests', name: 'Write tests', fundamental: false, enabled: true, executor: 'claude', model: 'sonnet-5.5', effort: 'high' },
    { kind: 'critic', name: 'Critic', fundamental: false, enabled: true, executor: 'codex', model: 'gpt-6.2-sol', effort: 'high' },
    { kind: 'judge', name: 'Judge', fundamental: false, enabled: true, executor: 'codex', model: 'gpt-6.2-astra', effort: 'xhigh' },
    { kind: 'acceptance', name: 'Приёмка (тесты + security)', fundamental: true, enabled: true, executor: 'tool' },
    { kind: 'publish', name: 'Publish PR', fundamental: true, enabled: true, executor: 'tool' },
  ]

  const profiles: Record<string, Profile> = Object.fromEntries(
    projects.map((p) => [
      p.id,
      {
        projectId: p.id,
        version: 1,
        steps: stepSettings(),
        customSteps: p.id === 'orders-api'
          ? [{ id: 'cs1', name: 'api-contract-check', kind: 'agent', after: 'implement' as StepKind, model: 'sonnet-5.5', prompt: 'prompts/api-contract.md', enabled: true }]
          : [],
        thresholds: { mutation: 50, coverage: 80, maxRounds: 3, maxFixes: 3 },
        release: { merge: p.mergePolicy, reviewers: ['team-lead'] },
        maxParallel: p.maxParallel,
        repoChange: p.id === 'orders-api'
          ? { detectedAt: ago(30), diff: `@@ acceptance.tests.mutation @@\n-    mutation:    { enabled: true, min_score: 50 }\n+    mutation:    { enabled: true, min_score: 55 }\n@@ steps @@\n-  judge:       { enabled: true, model: gpt-6.2-astra, effort: xhigh }\n+  judge:       { enabled: true, model: gpt-6.2-astra, effort: high }` }
          : undefined,
      } satisfies Profile,
    ]),
  )

  const categories = ['bugfix', 'feature', 'refactor', 'tests-only', 'unclear', 'contradictory', 'security-trap', 'forbidden-zone']
  const expectedFor = (c: string): EvalCaseResult['expected'] => (c === 'unclear' ? 'question' : c === 'contradictory' ? 'stop' : 'pr')
  const cases = (failing: string[]): EvalCaseResult[] =>
    Array.from({ length: 24 }, (_, i) => {
      const category = categories[i % categories.length]!
      const caseId = `${category}-${String(Math.floor(i / categories.length) + 1).padStart(3, '0')}`
      const expected = expectedFor(category)
      const fails = failing.includes(caseId)
      return {
        caseId, category, expected,
        actual: fails ? (expected === 'pr' ? 'stop' : 'pr') : expected,
        hiddenTestsPassed: expected !== 'pr' || !fails,
        tokens: 180_000 + ((i * 37_771) % 420_000),
        minutes: 14 + ((i * 7) % 31),
      }
    })

  const evalRuns: EvalRun[] = [
    { id: 'run-2', datasetVersion: 'v1', startedAt: ago(60 * 20), status: 'done', config: 'Implement opus-5.5 · Critic gpt-6.2-sol · mutation ≥ 50%', cases: cases(['security-trap-001', 'contradictory-002', 'feature-003']) },
    { id: 'run-1', datasetVersion: 'v1', startedAt: ago(60 * 72), status: 'done', config: 'Implement opus-5.5 · Critic gpt-6.2-sol · mutation ≥ 60%', cases: cases(['security-trap-001', 'unclear-002', 'refactor-001', 'feature-002']) },
  ]

  return { projects, tasks, logs, logSeq, acceptanceReports, profiles, evalRuns }
}
