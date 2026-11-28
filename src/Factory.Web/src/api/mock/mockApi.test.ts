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
    p.customSteps.push({ id: 'x', name: 'Bad Name', kind: 'command', after: 'implement', enabled: true })
    p.customSteps.push({ id: 'y', name: 'api-contract-check', kind: 'agent', after: 'implement', prompt: '', enabled: true })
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
    expect(created.queueReason).toContain('нет свободного слота')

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
