import { describe, expect, it } from 'vitest'
import { MockFactoryApi } from './mockApi'

const flush = () => new Promise((r) => setTimeout(r, 0))

function api() {
  return new MockFactoryApi({ live: false, agentDelayMs: 0 })
}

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
})

describe('MockFactoryApi: profile validation', () => {
  it('a seeded profile is valid', async () => {
    const a = api()
    expect(a.validateProfile(await a.getProfile('orders-api'))).toEqual([])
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
    const t = (await a.getTask('M-49'))!
    expect(t).toMatchObject({ status: 'done', outcome: 'branch_ready' })
    expect(t.steps.some((s) => s.kind === 'publish' && s.state === 'running')).toBe(false)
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
