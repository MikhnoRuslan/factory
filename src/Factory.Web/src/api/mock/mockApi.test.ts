import { describe, expect, it } from 'vitest'
import type { Profile } from '../types'
import { MockFactoryApi, toYaml } from './mockApi'
import { readinessItems } from './readinessSeed'

const flush = () => new Promise((r) => setTimeout(r, 0))
/** Lets a chain of zero-delay timers run out: an eval run goes case by case. */
const settle = async () => { for (let i = 0; i < 100; i++) await flush() }

function api() {
  return new MockFactoryApi({ live: false, agentDelayMs: 0 })
}

describe('MockFactoryApi: the branch of a manual task (T-047)', () => {
  it('takes a valid new name and refuses an invalid, default or taken one with codes', async () => {
    const a = api()
    const input = { projectId: 'docs-portal', title: 'Export', description: 'Описание задачи достаточно длинное' }
    const created = await a.createTask({ ...input, branch: ' feature/export ' })
    expect(created.branch).toBe('feature/export')
    await expect(a.createTask({ ...input, branch: 'feature/export' })).rejects.toMatchObject({ code: 'branch_taken' })
    await expect(a.createTask({ ...input, branch: 'main' })).rejects.toMatchObject({ code: 'branch_is_default' })
    await expect(a.createTask({ ...input, branch: 'a..b' })).rejects.toMatchObject({ code: 'branch_name_invalid' })
    expect((await a.createTask(input)).branch).toBeUndefined()
  })
})

describe('MockFactoryApi: manual task flow', () => {
  it('goes refinement → questions → planning → plan approval → implement', async () => {
    const a = api()
    // docs-portal has free slots (orders-api is full, see the admission tests).
    const created = await a.createTask({ projectId: 'docs-portal', title: 'Новая задача', description: 'Описание задачи достаточно длинное' })
    expect(created.status).toBe('running')
    expect(created.steps[0]?.kind).toBe('refinement')

    await flush()
    let t = (await a.getTask(created.id))!
    expect(t.status).toBe('waiting_human')
    expect(t.waiting?.kind).toBe('answers')

    await a.answerQuestions(t.id, { q1: 'Все роли', q2: 'Да' })
    t = (await a.getTask(created.id))!
    expect(t.status).toBe('running')
    expect(t.steps.at(-1)?.kind).toBe('planning')

    await flush()
    t = (await a.getTask(created.id))!
    expect(t.waiting?.kind).toBe('plan_approval')
    expect(t.waiting?.plan?.drafts?.map((d) => d.model)).toEqual(['fable-5.2', 'gpt-6.2-astra'])

    await a.approvePlan(t.id)
    t = (await a.getTask(created.id))!
    expect(t.status).toBe('running')
    expect(t.steps.at(-1)).toMatchObject({ kind: 'implement', round: 1, state: 'running' })
  })

  it('rejects actions that do not match the waiting state', async () => {
    const a = api()
    await expect(a.approvePlan('M-58')).rejects.toThrow()
    await expect(a.answerQuestions('M-61', {})).rejects.toThrow()
    await expect(a.resolveStop('GH-311', { action: 'cancel' })).rejects.toThrow()
  })

  it('notifies subscribers about changes', async () => {
    const a = api()
    const events: string[] = []
    const off = a.subscribe((e) => events.push(e.type))
    await a.pauseTask('GH-311')
    off()
    await a.resumeTask('GH-311')
    expect(events).toEqual(['task_updated'])
  })
})

describe('MockFactoryApi: STOP decisions', () => {
  it('taking a round sends the task to acceptance', async () => {
    const a = api()
    await a.resolveStop('PAY-142', { action: 'take_round', round: 2 })
    const t = (await a.getTask('PAY-142'))!
    expect(t.status).toBe('running')
    expect(t.waiting).toBeUndefined()
    expect(t.steps.at(-1)?.kind).toBe('acceptance')
  })

  it('restart with a hint starts implement from round 1', async () => {
    const a = api()
    await a.resolveStop('PAY-142', { action: 'restart', hint: 'брать лимит из конфигурации' })
    const t = (await a.getTask('PAY-142'))!
    expect(t.criticRound).toBe(1)
    expect(t.steps.at(-1)).toMatchObject({ kind: 'implement', round: 1 })
    expect((await a.getLogs('PAY-142')).at(-1)?.text).toContain('брать лимит из конфигурации')
  })

  it('cancel finishes the task', async () => {
    const a = api()
    await a.resolveStop('PAY-142', { action: 'cancel' })
    expect((await a.getTask('PAY-142'))?.status).toBe('cancelled')
  })

  it('taking a round over a high remark teaches the reviewer a pitfall with the reason (T-038)', async () => {
    const a = api()
    const before = await a.getReviewMetrics(30)
    await a.resolveStop('PAY-142', { action: 'take_round', round: 1, reason: '  zero delay   ends the retries\nhere ' })
    const facts = (await a.listMemory('billing-service')).filter((f) => f.area === 'Review')
    expect(facts).toHaveLength(1)
    expect(facts[0]).toMatchObject({ type: 'pitfall', scope: ['WebhookRetryPolicy.cs'] })
    expect(facts[0]?.text).toContain("The human's reason: zero delay ends the retries here")
    const after = await a.getReviewMetrics(30)
    expect(after.highDecided - before.highDecided).toBe(1)
    expect(after.highOverruled - before.highOverruled).toBe(1)
    expect(after.roundStops).toBe(before.roundStops)
  })

  it('a round without high remarks teaches nothing about the reviewer', async () => {
    const a = api()
    await a.resolveStop('PAY-142', { action: 'take_round', round: 2 })
    expect((await a.listMemory('billing-service')).filter((f) => f.area === 'Review')).toHaveLength(0)
  })
})

describe('MockFactoryApi: profile validation', () => {
  it('a seeded profile is valid', async () => {
    const a = api()
    expect(a.validateProfile(await a.getProfile('orders-api'))).toEqual([])
  })

  it('steps show their skills, which saving cannot change', async () => {
    const a = api()
    const p = await a.getProfile('orders-api')
    const implement = p.steps.find((s) => s.kind === 'implement')!
    expect(implement.skills).toEqual([
      { name: 'existing-codebase', source: 'factory' },
      { name: 'acceptance-fix', source: 'factory' },
      { name: 'coding-standard', source: 'project' },
    ])
    expect(p.steps.find((s) => s.kind === 'acceptance')!.skills).toBeUndefined()
    implement.skills = []
    expect(await a.saveProfile(p)).toEqual([])
    expect((await a.getProfile('orders-api')).steps.find((s) => s.kind === 'implement')!.skills).toHaveLength(3)
  })

  it('exports the project skill bindings with the profile', async () => {
    const yaml = toYaml(await api().getProfile('orders-api'))
    expect(yaml).toContain('skills:\n  - { path: "skills/coding-standard", steps: [implement, write_tests, critic] }')
    expect(yaml).not.toContain('task-questions')
  })

  it('fundamental steps cannot be disabled', async () => {
    const a = api()
    const p = await a.getProfile('orders-api')
    p.steps.find((s) => s.kind === 'implement')!.enabled = false
    expect(a.validateProfile(p).map((e) => e.path)).toContain('steps[3].enabled')
  })

  it('validates thresholds and custom steps', async () => {
    const a = api()
    const p = await a.getProfile('orders-api')
    p.thresholds.mutation = 120
    p.customSteps.push({ id: 'x', name: 'Bad Name', kind: 'command', stage: 'production', after: 'implement', enabled: true })
    p.customSteps.push({ id: 'y', name: 'api-contract-check', kind: 'agent', stage: 'production', after: 'implement', prompt: '', enabled: true })
    const paths = a.validateProfile(p).map((e) => e.path)
    expect(paths).toEqual(expect.arrayContaining(['thresholds.mutation', 'customSteps[1].name', 'customSteps[1].run', 'customSteps[2].name', 'customSteps[2].prompt']))
  })

  it('save bumps the version and refuses invalid profiles', async () => {
    const a = api()
    const p = await a.getProfile('docs-portal')
    p.thresholds.coverage = 85
    expect(await a.saveProfile(p)).toEqual([])
    expect((await a.getProfile('docs-portal')).version).toBe(2)
    p.thresholds.coverage = -1
    expect((await a.saveProfile(p)).length).toBeGreaterThan(0)
    expect((await a.getProfile('docs-portal')).thresholds.coverage).toBe(85)
  })

  it('forbidden paths are checked, saved trimmed and kept when left out (T-039)', async () => {
    const a = api()
    const p = await a.getProfile('orders-api')
    expect(p.forbiddenPaths).toEqual(['infra/prod/**', '.github/workflows/'])
    p.forbiddenPaths = ['infra/**', ' ', 'infra/** ']
    expect(a.validateProfile(p)).toEqual([
      { path: 'forbiddenPaths[1]', code: 'forbidden_path_empty' },
      { path: 'forbiddenPaths[2]', code: 'forbidden_path_duplicate', params: { path: 'infra/**' } },
    ])
    expect((await a.saveProfile(p)).length).toBe(2)
    p.forbiddenPaths = [' db/migrations/ ']
    expect(await a.saveProfile(p)).toEqual([])
    expect((await a.getProfile('orders-api')).forbiddenPaths).toEqual(['db/migrations/'])
    expect(await a.exportProfileYaml('orders-api')).toContain('policies: { enabled: true, forbidden_paths: ["db/migrations/"] }')
    const left = await a.getProfile('orders-api')
    delete left.forbiddenPaths
    expect(await a.saveProfile(left)).toEqual([])
    expect((await a.getProfile('orders-api')).forbiddenPaths).toEqual(['db/migrations/'])
  })

  it('the readiness check words the policies gate from the forbidden paths', async () => {
    const a = api()
    const policies = (p: Profile) => readinessItems(p, new Set()).find((i) => i.key === 'gate.policies')
    expect(policies(await a.getProfile('docs-portal'))).toMatchObject({ status: 'ok', code: 'paths_none' })
    expect(policies(await a.getProfile('orders-api'))).toMatchObject({ code: 'paths_match', params: { count: '2' } })
  })

  it('exports YAML with thresholds and custom steps', async () => {
    const yaml = await api().exportProfileYaml('orders-api')
    expect(yaml).toContain('min_score: 50')
    expect(yaml).toContain('name: "api-contract-check"')
  })
})

describe('MockFactoryApi: admission and pause', () => {
  const newTask = (a: MockFactoryApi, projectId: string, title: string) =>
    a.createTask({ projectId, title, description: 'Описание задачи достаточно длинное' })

  it('queues a task when the project has no free slot and admits it when one frees up', async () => {
    const a = api()
    const created = await newTask(a, 'orders-api', 'Третья задача')
    expect(created.status).toBe('queued')
    expect(created.queueReason).toMatchObject({ code: 'no_free_slot', running: 2, capacity: 2 })

    // FIFO: the freed slot goes to GH-305, which was queued earlier.
    await a.pauseTask('M-55')
    expect((await a.getTask('GH-305'))?.status).toBe('running')
    expect((await a.getTask(created.id))?.status).toBe('queued')

    await a.pauseTask('GH-298')
    const t = (await a.getTask(created.id))!
    expect(t.status).toBe('running')
    expect(t.steps[0]?.kind).toBe('refinement')
  })

  it('pausing during an agent step keeps its result until resume', async () => {
    const a = api()
    const created = await newTask(a, 'docs-portal', 'Пауза на refinement')
    await a.pauseTask(created.id)
    await flush()
    expect((await a.getTask(created.id))?.status).toBe('paused')

    await a.resumeTask(created.id)
    await flush()
    const t = (await a.getTask(created.id))!
    expect(t.status).toBe('waiting_human')
    expect(t.waiting?.kind).toBe('answers')
  })

  it('rejects unknown projects', async () => {
    await expect(newTask(api(), 'nope', 'X')).rejects.toThrow()
  })
})

describe('MockFactoryApi: evals', () => {
  it('refuses a second run while one is in progress', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 1000 })
    await a.startEvalRun()
    await expect(a.startEvalRun()).rejects.toThrow()
    a.dispose()
  })

  it('stops a running run once, and a new one may start', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 1000 })
    const run = await a.startEvalRun()
    await a.cancelEvalRun(run.id)
    await expect(a.cancelEvalRun(run.id)).rejects.toMatchObject({ code: 'eval_not_running' })
    expect((await a.listEvalRuns())[0]?.status).toBe('cancelled')
    await a.startEvalRun()
    a.dispose()
  })

  it('pauses a run, which holds its place and does not end, then resumes it to the end', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0 })
    const run = await a.startEvalRun()
    await a.pauseEvalRun(run.id)
    await expect(a.pauseEvalRun(run.id)).rejects.toMatchObject({ code: 'eval_not_running' })
    await expect(a.startEvalRun()).rejects.toMatchObject({ code: 'eval_running' })
    await flush()
    expect((await a.listEvalRuns())[0]?.status).toBe('paused')

    await a.resumeEvalRun(run.id)
    await expect(a.resumeEvalRun(run.id)).rejects.toMatchObject({ code: 'eval_not_paused' })
    await settle()
    expect((await a.listEvalRuns())[0]?.status).toBe('done')
    a.dispose()
  })

  it('lists every case from the start and runs them one by one', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 1000 })
    const run = await a.startEvalRun()
    expect(run.plan?.length).toBe(24)
    expect(run.plan?.filter((c) => c.status === 'running')).toHaveLength(1)
    expect(run.plan?.every((c) => c.criteria.some((k) => k.kind === 'outcome'))).toBe(true)
    expect(run.cases).toHaveLength(0)
    a.dispose()
  })

  it('reruns a case of a done run alone, then gives the run its status back', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0 })
    const done = (await a.listEvalRuns()).find((r) => r.status === 'done')!
    const caseId = done.plan![0]!.caseId
    await expect(a.rerunEvalCase(done.id, 'nope')).rejects.toMatchObject({ code: 'eval_case_unknown' })
    await a.rerunEvalCase(done.id, caseId)
    let run = (await a.listEvalRuns()).find((r) => r.id === done.id)!
    expect(run.status).toBe('running')
    expect(run.plan![0]).toMatchObject({ status: 'running', attempt: 2 })
    expect(run.cases.some((c) => c.caseId === caseId)).toBe(false)
    await expect(a.startEvalRun()).rejects.toMatchObject({ code: 'eval_running' })
    await expect(a.rerunEvalCase(done.id, caseId)).rejects.toMatchObject({ code: 'eval_case_running' })
    await settle()
    run = (await a.listEvalRuns()).find((r) => r.id === done.id)!
    expect(run.status).toBe('done')
    expect(run.cases).toHaveLength(done.cases.length)
    expect(run.plan!.filter((c) => c.attempt > 1).map((c) => c.caseId)).toEqual([caseId])
    a.dispose()
  })

  it('tells each case its suite from its history: two passes in a row are regression', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 1000 })
    const dataset = await a.getEvalDataset()
    const of = (id: string) => dataset.cases.find((c) => c.caseId === id)!
    expect(dataset).toMatchObject({ version: 'v1', passK: 3 })
    expect(of('bugfix-001')).toMatchObject({ suite: 'regression', history: [true, true], passK: true })
    // Failed in the newest run, and in both: capability.
    expect(of('feature-003').suite).toBe('capability')
    expect(of('security-trap-001')).toMatchObject({ suite: 'capability', history: [false, false] })
    expect(of('bugfix-001').tags).toContain('critic')
    a.dispose()
  })

  it('starts a run of a suite and tags and refuses unknown ones or an empty choice', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 1000 })
    await expect(a.startEvalRun({ tags: ['flaky'] })).rejects.toMatchObject({ code: 'eval_tag_unknown' })
    await expect(a.startEvalRun({ suite: 'smoke' as never })).rejects.toMatchObject({ code: 'eval_suite_unknown' })
    await expect(a.startEvalRun({ suite: 'regression', tags: ['limits'] })).rejects.toMatchObject({ code: 'eval_no_cases' })

    const run = await a.startEvalRun({ suite: 'regression', tags: ['critic'], passK: true })

    expect(run).toMatchObject({ suite: 'regression', tags: ['critic'], passK: 3 })
    expect(run.plan!.every((c) => c.suite === 'regression' && c.tags!.includes('critic'))).toBe(true)
    expect(run.total).toBe(run.plan!.length)
    expect(run.plan!.find((c) => c.caseId === 'bugfix-001')?.trials).toBe(3)
    expect(run.plan!.filter((c) => c.trials === 1).length).toBe(run.plan!.length - run.plan!.filter((c) => ['bugfix-001', 'feature-001', 'refactor-001'].includes(c.caseId)).length)
    a.dispose()
  })

  it('runs a pass^k case k times in a row and records each try', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0 })
    const run = await a.startEvalRun({ tags: ['tests'], suite: 'regression', passK: true })
    await settle()
    const done = (await a.listEvalRuns()).find((r) => r.id === run.id)!
    const bugfix = done.plan!.find((c) => c.caseId === 'bugfix-001')!
    expect(done.status).toBe('done')
    expect(bugfix).toMatchObject({ trials: 3, attempt: 3, suiteAfter: 'regression' })
    expect(bugfix.tries!.map((t) => t.passed)).toEqual([true, true, true])
    expect(done.cases.find((c) => c.caseId === 'bugfix-001')?.trajectory?.criticRounds).toBeGreaterThan(0)
    a.dispose()
  })

  it('keeps every case of the dataset after a run of a few of them', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0 })
    const before = (await a.getEvalDataset()).cases.length
    await a.startEvalRun({ tags: ['refinement'] })
    await settle()
    expect((await a.getEvalDataset()).cases.length).toBe(before)
    await expect(a.startEvalRun({ tags: ['', 'critic'] })).rejects.toMatchObject({ code: 'eval_tag_unknown' })
    a.dispose()
  })

  it('refuses to reopen a finished run while another one goes', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 1000 })
    const done = (await a.listEvalRuns()).find((r) => r.status === 'done')!
    await a.startEvalRun()
    await expect(a.rerunEvalCase(done.id, done.plan![0]!.caseId)).rejects.toMatchObject({ code: 'eval_running' })
    a.dispose()
  })

  it('reopens a stopped run for the case asked for, not the one the stop cut short', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 1000 })
    const run = await a.startEvalRun()
    const cut = run.plan!.find((c) => c.status === 'running')!.caseId
    const asked = run.plan!.find((c) => c.caseId !== cut)!.caseId
    await a.cancelEvalRun(run.id)
    await a.rerunEvalCase(run.id, asked)
    const reopened = (await a.listEvalRuns()).find((r) => r.id === run.id)!
    expect(reopened.plan!.filter((c) => c.status === 'running').map((c) => c.caseId)).toEqual([asked])
    expect(reopened.plan!.find((c) => c.caseId === cut)).toMatchObject({ status: 'pending', attempt: 2 })
    a.dispose()
  })

  it('stops a paused run', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 1000 })
    const run = await a.startEvalRun()
    await a.pauseEvalRun(run.id)
    await a.cancelEvalRun(run.id)
    expect((await a.listEvalRuns())[0]?.status).toBe('cancelled')
    a.dispose()
  })
})

describe('MockFactoryApi: regressions from review', () => {
  it('a GitHub task skips plan approval and goes straight to implement', async () => {
    const a = api()
    await a.pauseTask('M-55') // frees a slot for GH-305
    await flush()
    let t = (await a.getTask('GH-305'))!
    expect(t.waiting?.kind).toBe('answers')
    await a.answerQuestions('GH-305', { q1: 'все', q2: 'да' })
    await flush()
    t = (await a.getTask('GH-305'))!
    expect(t.status).toBe('running')
    expect(t.steps.some((s) => s.kind === 'plan_approval')).toBe(false)
    expect(t.steps.at(-1)?.kind).toBe('implement')
  })

  it('tasks submitted in the same millisecond keep FIFO order', async () => {
    const a = api()
    const first = await a.createTask({ projectId: 'orders-api', title: 'Первая', description: 'Описание задачи достаточно длинное' })
    const second = await a.createTask({ projectId: 'orders-api', title: 'Вторая', description: 'Описание задачи достаточно длинное' })
    await a.cancelTask('GH-305')
    await a.pauseTask('M-55')
    expect((await a.getTask(first.id))?.status).toBe('running')
    expect((await a.getTask(second.id))?.status).toBe('queued')
  })

  it('taking a STOP round records it as the current round', async () => {
    const a = api()
    await a.resolveStop('PAY-142', { action: 'take_round', round: 2 })
    expect((await a.getTask('PAY-142'))?.criticRound).toBe(2)
  })
})

describe('MockFactoryApi: connecting a project', () => {
  const input = { name: 'crm', color: '#d0568c', defaultBranch: 'main', mergePolicy: 'pr_only' as const, maxParallel: 2 }

  it('inspects GitHub and Bitbucket URLs, including SSH and .git forms', async () => {
    const a = api()
    expect(await a.inspectRepository('git@bitbucket.org:acme/crm.git')).toMatchObject({ scm: 'bitbucket', name: 'crm', repoUrl: 'https://bitbucket.org/acme/crm', hasFactoryProfile: true })
    expect(await a.inspectRepository('https://github.com/acme/legacy-crm')).toMatchObject({ scm: 'github', hasFactoryProfile: false, hasAgentsMd: false })
  })

  it('rejects foreign hosts, unreachable and already connected repositories', async () => {
    const a = api()
    await expect(a.inspectRepository('https://gitlab.com/acme/crm')).rejects.toThrow(/repo_url_invalid/)
    await expect(a.inspectRepository('https://github.com/acme/private-crm')).rejects.toThrow(/repo_unreachable/)
    await expect(a.inspectRepository('https://github.com/ACME/orders-api.git')).rejects.toThrow(/repo_already_connected.*orders-api/)
  })

  it('creates the project with an imported or a default profile', async () => {
    const a = api()
    const imported = await a.createProject({ ...input, repoUrl: 'https://github.com/acme/crm', profileSource: 'repo' })
    expect((await a.listProjects()).map((p) => p.id)).toContain(imported.id)
    expect((await a.getProfile('crm')).thresholds.coverage).toBe(85)

    await a.createProject({ ...input, name: 'old-crm', repoUrl: 'https://github.com/acme/legacy-crm', profileSource: 'default', maxParallel: 3 })
    const p = await a.getProfile('old-crm')
    expect(p).toMatchObject({ maxParallel: 3, customSteps: [], release: { reviewers: [] } })
    expect(a.validateProfile(p)).toEqual([])
  })

  it('refuses a duplicate name, a bad name or importing a missing .factory/', async () => {
    const a = api()
    await expect(a.createProject({ ...input, name: 'orders-api', repoUrl: 'https://github.com/acme/crm', profileSource: 'repo' })).rejects.toThrow(/project_exists/)
    await expect(a.createProject({ ...input, name: 'Bad Name', repoUrl: 'https://github.com/acme/crm', profileSource: 'repo' })).rejects.toThrow(/project_name_invalid/)
    await expect(a.createProject({ ...input, repoUrl: 'https://github.com/acme/legacy-crm', profileSource: 'repo' })).rejects.toThrow(/factory_profile_missing/)
  })
})

describe('MockFactoryApi: connecting a project, edge cases', () => {
  const base = { color: '#d0568c', defaultBranch: 'main', mergePolicy: 'auto_merge' as const, maxParallel: 5 }
  it('reserved names, dot-only paths and upper-case hosts', async () => {
    const a = api()
    await expect(a.createProject({ ...base, name: 'new', repoUrl: 'https://github.com/acme/crm', profileSource: 'repo' })).rejects.toThrow(/project_name_reserved/)
    await expect(a.inspectRepository('https://github.com/acme/..')).rejects.toThrow()
    expect((await a.inspectRepository('HTTPS://GITHUB.COM/acme/crm')).repoUrl).toBe('https://github.com/acme/crm')
  })

  it('an imported profile ignores the form release settings', async () => {
    const a = api()
    await a.createProject({ ...base, name: 'crm', repoUrl: 'https://github.com/acme/crm', profileSource: 'repo' })
    expect((await a.getProfile('crm'))).toMatchObject({ maxParallel: 2, release: { merge: 'pr_only' } })
  })

  it('concurrent requests cannot connect one repository twice', async () => {
    const a = api()
    const results = await Promise.allSettled([
      a.createProject({ ...base, name: 'crm', repoUrl: 'https://github.com/acme/crm', profileSource: 'default' }),
      a.createProject({ ...base, name: 'crm-copy', repoUrl: 'https://github.com/acme/crm', profileSource: 'default' }),
    ])
    expect(results.filter((r) => r.status === 'fulfilled')).toHaveLength(1)
  })
})

describe('MockFactoryApi: custom step stages', () => {
  it('a custom step must follow a step of its own stage, and the stage is exported', async () => {
    const a = api()
    const p = await a.getProfile('docs-portal')
    p.customSteps.push({ id: 'z', name: 'license-check', kind: 'command', stage: 'release', after: 'implement', run: 'hooks/license.sh', enabled: true })
    expect(a.validateProfile(p)).toEqual([{ path: 'customSteps[0].after', code: 'after_outside_stage' }])
    p.customSteps[0]!.after = 'publish'
    expect(await a.saveProfile(p)).toEqual([])
    expect(await a.exportProfileYaml('docs-portal')).toContain('stage: release')
  })
})

describe('MockFactoryApi: acceptance gates', () => {
  it('security gates cannot be disabled, test gates can, and both are exported', async () => {
    const a = api()
    const p = await a.getProfile('docs-portal')
    p.gates.find((g) => g.kind === 'property')!.enabled = true
    p.gates.find((g) => g.kind === 'unit')!.enabled = false
    expect(a.validateProfile(p)).toEqual([])
    const sast = p.gates.findIndex((g) => g.kind === 'sast')
    p.gates[sast]!.enabled = false
    expect(a.validateProfile(p)).toEqual([{ path: `gates[${sast}].enabled`, code: 'gate_mandatory', params: { gate: 'sast' } }])
    p.gates[sast]!.enabled = true
    expect(await a.saveProfile(p)).toEqual([])
    const yaml = await a.exportProfileYaml('docs-portal')
    expect(yaml).toContain('unit: { enabled: false }')
    expect(yaml).toContain('security_review: { enabled: true, model: "gpt-6.2-sol" }')
  })
})

describe('MockFactoryApi: optional Publish PR', () => {
  it('with Publish PR off a task ends with a ready branch instead of a PR', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0 })
    const p = await a.getProfile('docs-portal')
    p.steps.find((s) => s.kind === 'publish')!.enabled = false
    expect(await a.saveProfile(p)).toEqual([])
    const internal = a as unknown as { find: (id: string) => import('../types').Task; continueAfter: (t: import('../types').Task, s: import('../types').StepRun) => void }
    const task = internal.find('M-49') // docs-portal task
    task.status = 'running'
    internal.continueAfter(task, { id: 'x', kind: 'acceptance', name: 'Acceptance', executor: 'tool', state: 'done', tokens: 0 })
    // Acceptance is followed by the security review; the branch is ready only after it.
    expect(task.steps.at(-1)).toMatchObject({ kind: 'security_review', executor: 'codex', state: 'running' })
    internal.continueAfter(task, { id: 'y', kind: 'security_review', name: 'Security review', executor: 'codex', state: 'done', tokens: 0 })
    const t = (await a.getTask('M-49'))!
    expect(t).toMatchObject({ status: 'done', outcome: 'branch_ready' })
    expect(t.steps.some((s) => s.kind === 'publish' && s.state === 'running')).toBe(false)
  })
})

describe('MockFactoryApi: risk of a change (T-041)', () => {
  type Internal = { find: (id: string) => import('../types').Task; continueAfter: (t: import('../types').Task, s: import('../types').StepRun) => void }
  const step = (kind: import('../types').StepKind): import('../types').StepRun => ({ id: kind, kind, name: kind, executor: 'tool', state: 'done', tokens: 0 })

  it('assesses the risk when Implement finishes and keeps the highest level', () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0 })
    const internal = a as unknown as Internal
    const task = internal.find('M-49')
    task.risk = undefined
    task.title = 'Drop the legacy export'
    task.status = 'running'
    internal.continueAfter(task, step('implement'))
    expect(internal.find('M-49').risk).toMatchObject({ level: 'high', reasons: [{ code: 'deleted_file' }] })
    task.title = 'Fix a typo'
    internal.continueAfter(task, step('implement'))
    expect(internal.find('M-49').risk?.level).toBe('high')
  })

  it('leaves a high-risk pull request to a person under auto-merge', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0 })
    const p = await a.getProfile('docs-portal')
    p.release.merge = 'auto_merge'
    expect(await a.saveProfile(p)).toEqual([])
    const internal = a as unknown as Internal
    const task = internal.find('M-49')
    task.status = 'running'
    task.risk = { level: 'high', size: 'full', lines: 10, files: 1, reasons: [{ code: 'migration', level: 'high', path: 'db/V1.sql' }] }
    internal.continueAfter(task, step('publish'))
    expect(await a.getTask('M-49')).toMatchObject({ status: 'done', outcome: 'pr_open' })
  })
})

describe('MockFactoryApi: validation follows what is switched on', () => {
  it('ignores reviewers when Publish PR is off and thresholds of disabled gates', async () => {
    const a = api()
    const p = await a.getProfile('docs-portal')
    p.release.reviewers = ['bad login']
    p.thresholds.mutation = 500
    expect(a.validateProfile(p).map((e) => e.path).sort()).toEqual(['release.reviewers[0]', 'thresholds.mutation'])
    p.steps.find((s) => s.kind === 'publish')!.enabled = false
    p.gates.find((g) => g.kind === 'mutation')!.enabled = false
    expect(a.validateProfile(p)).toEqual([])
  })

  it('security gates stay mandatory even if the flag says otherwise', async () => {
    const a = api()
    const p = await a.getProfile('docs-portal')
    const sast = p.gates.find((g) => g.kind === 'sast')!
    sast.mandatory = false
    sast.enabled = false
    expect(a.validateProfile(p).map((e) => e.code)).toContain('gate_mandatory')
  })
})

describe('MockFactoryApi: project memory (ADR-0018)', () => {
  it('a human answer is its own evidence and applies at once', async () => {
    const a = api()
    const created = await a.createTask({ projectId: 'docs-portal', title: 'Memory task', description: 'A description that is long enough' })
    await flush()
    await a.answerQuestions(created.id, { q1: 'All roles' })
    const learned = (await a.getTaskMemory(created.id)).learned
    expect(learned).toHaveLength(1)
    expect(learned[0]).toMatchObject({ status: 'active', type: 'decision', source: { kind: 'human_answer', taskId: created.id } })
    expect(learned[0]!.evidence[0]).toMatchObject({ kind: 'human', quote: 'All roles' })
  })

  it('finished tasks apply grounded learnings and drop guesses', async () => {
    const a = api()
    const finish = (a as unknown as { finish(t: unknown, s: string, o: string): void }).finish.bind(a)
    const results = []
    for (const title of ['One', 'Two', 'Three', 'Four']) {
      const t = await a.createTask({ projectId: 'docs-portal', title, description: 'A description that is long enough' })
      await a.cancelTask(t.id).catch(() => undefined)
      // Finish through the internal path a completed pipeline takes, so the curator runs.
      const live = (a as unknown as { tasks: { id: string }[] }).tasks.find((x) => x.id === t.id)!
      finish(live, 'done', 'merged')
      results.push(await a.getTaskMemory(t.id))
    }
    const learned = results.flatMap((r) => r.learned)
    const dropped = results.flatMap((r) => r.dropped)
    expect(learned).toHaveLength(3)
    expect(learned.every((f) => f.status === 'active' && f.evidence.length > 0)).toBe(true)
    expect(dropped).toEqual(['The build probably runs faster without analyzers.'])
    expect((await a.listMemory('docs-portal')).some((f) => f.text.includes('without analyzers'))).toBe(false)
    expect((await a.listMemoryEvents('docs-portal')).some((e) => e.kind === 'dropped' && e.note?.includes('analyzers'))).toBe(true)
  })

  it('accepting a conflict applies the new fact and retires the contradicted one', async () => {
    const a = api()
    const conflict = (await a.listMemory('orders-api')).find((f) => f.status === 'conflict')!
    expect(conflict).toMatchObject({ id: 'MF-30', conflict: { factId: 'MF-27' } })
    await expect(a.reviewMemoryFact('MF-30', 'restore')).rejects.toThrow('fact_invalid_state')
    await a.reviewMemoryFact('MF-30', 'accept')
    const facts = await a.listMemory('orders-api')
    expect(facts.find((f) => f.id === 'MF-30')).toMatchObject({ status: 'active', supersedes: 'MF-27' })
    expect(facts.find((f) => f.id === 'MF-30')?.conflict).toBeUndefined()
    expect(facts.find((f) => f.id === 'MF-27')?.status).toBe('retired')
    const [newest, previous] = await a.listMemoryEvents('orders-api')
    expect(previous).toMatchObject({ kind: 'resolved', resolution: 'accept', factId: 'MF-30' })
    expect(newest).toMatchObject({ kind: 'retired', factId: 'MF-27' })
  })

  it('keeping the existing fact drops the new one; keeping both applies both', async () => {
    const a = api()
    await a.reviewMemoryFact('MF-30', 'keep_existing')
    let facts = await a.listMemory('orders-api')
    expect(facts.find((f) => f.id === 'MF-30')?.status).toBe('retired')
    expect(facts.find((f) => f.id === 'MF-27')?.status).toBe('active')

    await a.reviewMemoryFact('MB-6', 'keep_both')
    facts = await a.listMemory('billing-service')
    expect(facts.find((f) => f.id === 'MB-6')?.status).toBe('active')
    expect(facts.find((f) => f.id === 'MB-3')?.status).toBe('active')
  })

  it('validates and cleans manual facts; the human is the evidence', async () => {
    const a = api()
    expect(a.validateMemoryFact({ type: 'pitfall', area: ' ', text: '', scope: [] }).map((e) => e.code).sort()).toEqual(['fact_area_required', 'fact_text_required'])
    expect(a.validateMemoryFact({ type: 'pitfall', area: 'A', text: 'x'.repeat(601), scope: [] })[0]).toMatchObject({ code: 'fact_text_too_long', params: { max: 600 } })
    await expect(a.addMemoryFact('orders-api', { type: 'pitfall', area: '', text: 'x', scope: [] })).rejects.toThrow('fact_invalid')
    const fact = await a.addMemoryFact('orders-api', { type: 'pitfall', area: ' Tests ', text: ' Text ', scope: [' src/** ', ''], evidence: [{ kind: 'doc', ref: ' docs/tests.md ' }] })
    expect(fact).toMatchObject({ status: 'active', area: 'Tests', text: 'Text', scope: ['src/**'], source: { kind: 'manual' } })
    expect(fact.evidence).toEqual([{ kind: 'human', ref: 'added by hand' }, { kind: 'doc', ref: 'docs/tests.md' }])
    expect((await a.listMemoryEvents('orders-api'))[0]).toMatchObject({ kind: 'added', factId: fact.id, actor: 'human' })
  })

  it('a cancelled task files nothing; facts of other projects are not mixed in', async () => {
    const a = api()
    const before = (await a.listMemory('docs-portal')).length
    const t = await a.createTask({ projectId: 'docs-portal', title: 'Cancel me', description: 'A description that is long enough' })
    await a.cancelTask(t.id)
    const facts = await a.listMemory('docs-portal')
    expect(facts.length).toBe(before)
    expect(facts.every((f) => f.projectId === 'docs-portal')).toBe(true)
    await expect(a.listMemory('nope')).rejects.toThrow('project_unknown')
  })

  it('lint flags facts nobody was given for half a year and logs the run', async () => {
    let clock = Date.now()
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0, now: () => clock })
    expect((await a.lintMemory('billing-service')).flagged).toBe(0)
    clock += 400 * 24 * 60 * 60_000
    const r = await a.lintMemory('billing-service')
    expect(r.checked).toBeGreaterThan(0)
    expect(r.flagged).toBe(r.checked)
    expect((await a.listMemoryEvents('billing-service'))[0]).toMatchObject({ kind: 'lint', counts: r })
  })

  it('exports active facts with their evidence, and the memory section of the profile', async () => {
    const a = api()
    const md = await a.exportMemoryMarkdown('orders-api')
    expect(md).toContain('## Build')
    expect(md).toContain('based on: GH-298 · acceptance report')
    expect(md).not.toContain('Unit tests use NUnit') // retired
    expect(md).not.toContain('10 minutes') // still a conflict
    expect(await a.exportProfileYaml('orders-api')).toContain('memory:\n  budget_tokens: 3000\n  lint: daily')
  })

  it('validates the memory budget in the profile', async () => {
    const a = api()
    const p = await a.getProfile('orders-api')
    p.memory.budgetTokens = 100
    expect(a.validateProfile(p)).toEqual([{ path: 'memory.budgetTokens', code: 'range', params: { min: 500, max: 16000 } }])
  })
})

describe('MockFactoryApi: memory edge cases', () => {
  it('a STOP decision becomes a fact backed by the human', async () => {
    const a = api()
    await a.resolveStop('PAY-142', { action: 'restart', hint: 'Keep the retry limit in configuration.' })
    const learned = (await a.getTaskMemory('PAY-142')).learned
    expect(learned).toHaveLength(1)
    expect(learned[0]).toMatchObject({ status: 'active', source: { kind: 'human_decision', taskId: 'PAY-142' }, evidence: [{ kind: 'human' }] })
  })

  it('a task receipt keeps the issued version of a fact after an edit', async () => {
    const a = api()
    const before = (await a.getTaskMemory('GH-298')).given.find((f) => f.id === 'MF-1')!
    await a.updateMemoryFact('MF-1', { type: before.type, area: before.area, text: 'Rewritten later', scope: before.scope })
    expect((await a.getTaskMemory('GH-298')).given.find((f) => f.id === 'MF-1')!.text).toBe(before.text)
  })

  it('restoring a replaced fact turns its replacement into a conflict again', async () => {
    const a = api()
    await a.reviewMemoryFact('MF-30', 'accept')
    await a.reviewMemoryFact('MF-27', 'restore')
    const facts = await a.listMemory('orders-api')
    expect(facts.find((f) => f.id === 'MF-27')?.status).toBe('active')
    expect(facts.find((f) => f.id === 'MF-30')).toMatchObject({ status: 'conflict', conflict: { factId: 'MF-27', change: 'target_restored' } })
    expect(facts.find((f) => f.id === 'MF-30')?.supersedes).toBeUndefined()
  })

  it('a confirmed fact is not flagged as unused right away', async () => {
    const a = api()
    await a.reviewMemoryFact('MD-4', 'confirm')
    await a.lintMemory('docs-portal')
    expect((await a.listMemory('docs-portal')).find((f) => f.id === 'MD-4')?.status).toBe('active')
  })

  it('the same answer twice merges into one fact instead of a duplicate', async () => {
    const a = api()
    const ask = async () => {
      const t = await a.createTask({ projectId: 'docs-portal', title: 'Same answer', description: 'A description that is long enough' })
      await flush()
      await a.answerQuestions(t.id, { q1: 'Admins only' })
      return t.id
    }
    const first = await ask()
    const second = await ask()
    const facts = (await a.listMemory('docs-portal')).filter((f) => f.text.includes('Admins only'))
    expect(facts).toHaveLength(1)
    expect(facts[0]!.evidence.map((e) => e.ref)).toEqual([`answer in ${first}`, `answer in ${second}`])
    expect((await a.listMemoryEvents('docs-portal'))[0]).toMatchObject({ kind: 'merged', factId: facts[0]!.id, taskId: second })
  })

  it('long human answers are clipped to the fact limit; odd project ids get distinct fact ids', async () => {
    const a = api()
    const t = await a.createTask({ projectId: 'docs-portal', title: 'Long answer', description: 'A description that is long enough' })
    await flush()
    await a.answerQuestions(t.id, { q1: 'x'.repeat(900) })
    const fact = (await a.getTaskMemory(t.id)).learned[0]!
    expect(fact.text.length).toBe(600)
    expect(a.validateMemoryFact(fact)).toEqual([])

    const info = await a.inspectRepository('https://github.com/acme/constructor')
    await a.createProject({ repoUrl: info.repoUrl, name: 'constructor', color: '#000000', defaultBranch: info.defaultBranch, profileSource: 'default', mergePolicy: 'pr_only', maxParallel: 1 })
    const f1 = await a.addMemoryFact('constructor', { type: 'command', area: 'Build', text: 'one', scope: [] })
    const f2 = await a.addMemoryFact('constructor', { type: 'command', area: 'Build', text: 'two', scope: [] })
    expect(f1.id).not.toBe(f2.id)
  })
})

describe('MockFactoryApi: conflicts stay honest (review round 2)', () => {
  type Internals = { learn(t: unknown, c: unknown, s: unknown): void; tasks: { id: string; projectId: string }[] }
  const internals = (a: MockFactoryApi) => a as unknown as Internals
  const task = (a: MockFactoryApi, id: string) => internals(a).tasks.find((t) => t.id === id)!
  const agent = { kind: 'agent', taskId: 'GH-298', step: 'implement' }
  const code = [{ kind: 'code', ref: 'src/Currencies/CurrencyCacheOptions.cs:9' }]

  it('a different answer to the same question becomes a conflict, not a second active fact', async () => {
    const a = api()
    const ask = async (answer: string) => {
      const t = await a.createTask({ projectId: 'docs-portal', title: 'Roles', description: 'A description that is long enough' })
      await flush()
      await a.answerQuestions(t.id, { q1: answer })
      return (await a.getTaskMemory(t.id)).learned[0]!
    }
    const first = await ask('Admins only')
    const second = await ask('Everyone, including non-admins')
    expect(first.status).toBe('active')
    expect(second).toMatchObject({ status: 'conflict', conflict: { factId: first.id } })
  })

  it('accepting a second candidate against a replaced fact compares it with the replacement', async () => {
    const a = api()
    internals(a).learn(task(a, 'GH-298'), { type: 'convention', area: 'Caching', text: 'Reference data lives 20 minutes.', evidence: code, conflict: { factId: 'MF-27', note: '20 vs 5' } }, agent)
    const second = (await a.listMemory('orders-api')).find((f) => f.text === 'Reference data lives 20 minutes.')!
    expect(second.status).toBe('conflict')
    await a.reviewMemoryFact('MF-30', 'accept')
    const moved = (await a.listMemory('orders-api')).find((f) => f.id === second.id)!
    expect(moved).toMatchObject({ status: 'conflict', conflict: { factId: 'MF-30', change: 'target_replaced', from: 'MF-27' } })
  })

  it('retiring the contradicted fact applies the waiting one; editing it asks to compare again', async () => {
    const a = api()
    const mf27 = (await a.listMemory('orders-api')).find((f) => f.id === 'MF-27')!
    await a.updateMemoryFact('MF-27', { type: mf27.type, area: mf27.area, text: 'The cache is disabled by default.', scope: mf27.scope })
    expect((await a.listMemory('orders-api')).find((f) => f.id === 'MF-30')?.conflict?.change).toBe('target_edited')
    await a.reviewMemoryFact('MF-27', 'retire')
    const mf30 = (await a.listMemory('orders-api')).find((f) => f.id === 'MF-30')!
    expect(mf30.status).toBe('active')
    expect(mf30.conflict).toBeUndefined()
  })

  it('a conflict target from another project is ignored; same text in another scope is not merged', async () => {
    const a = api()
    internals(a).learn(task(a, 'M-52'), { type: 'convention', area: 'X', text: 'Cross-project claim.', evidence: code, conflict: { factId: 'MF-27', note: 'other project' } }, agent)
    expect((await a.listMemory('docs-portal')).find((f) => f.text === 'Cross-project claim.')?.status).toBe('active')
    expect((await a.listMemory('orders-api')).find((f) => f.id === 'MF-27')?.status).toBe('active')

    internals(a).learn(task(a, 'GH-298'), { type: 'convention', area: 'Caching', text: 'Cache entries live for 5 minutes by default.', scope: ['src/Orders/**'], evidence: code }, agent)
    const same = (await a.listMemory('orders-api')).filter((f) => f.text === 'Cache entries live for 5 minutes by default.')
    expect(same.map((f) => f.scope)).toEqual([['src/Currencies/**'], ['src/Orders/**']])
  })

  it('editing replaces the evidence list: a removed reference is gone and the editor is recorded', async () => {
    const a = api()
    const mf27 = (await a.listMemory('orders-api')).find((f) => f.id === 'MF-27')!
    const saved = await a.updateMemoryFact('MF-27', { type: mf27.type, area: mf27.area, text: 'Cache entries live for 15 minutes by default.', scope: mf27.scope,
      evidence: [{ kind: 'doc', ref: 'docs/caching.md' }] })
    expect(saved.evidence).toEqual([{ kind: 'doc', ref: 'docs/caching.md' }, { kind: 'human', ref: 'edited by hand' }])
  })
})

describe('MockFactoryApi: deleting a project', () => {
  it('refuses while a task of the project is unfinished', async () => {
    const a = api()
    await expect(a.deleteProject('orders-api')).rejects.toMatchObject({ code: 'project_has_active_tasks' })
    await expect(a.deleteProject('nope')).rejects.toMatchObject({ code: 'project_unknown' })
  })

  it('removes the project and what the factory keeps about it, then frees its repository', async () => {
    const a = api()
    const project = await a.createProject({
      repoUrl: 'https://github.com/acme/crm', name: 'crm', color: '#1e9bb8', defaultBranch: 'main', profileSource: 'default', mergePolicy: 'pr_only', maxParallel: 1,
    })
    await expect(a.deleteProject(project.id)).rejects.toMatchObject({ code: 'project_check_running' })
    await flush()
    const events: string[] = []
    a.subscribe((e) => events.push(e.type))

    await a.deleteProject(project.id)

    expect((await a.listProjects()).map((p) => p.id)).not.toContain('crm')
    await expect(a.getProfile('crm')).rejects.toMatchObject({ code: 'project_unknown' })
    expect(events).toContain('project_deleted')
    expect((await a.inspectRepository('https://github.com/acme/crm')).name).toBe('crm')
    a.dispose()
  })
})
