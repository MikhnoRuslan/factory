import { afterEach, describe, expect, it, vi } from 'vitest'
import { FactoryApiError } from '../errors'
import { HttpFactoryApi, signInAgain } from './httpApi'
import type { Profile } from '../types'

type Call = { url: string; method: string; body?: unknown }

/** Answers fetch from a script of (status, body) per call and records what was asked. */
function fakeFetch(...answers: { status: number; body?: unknown; text?: string }[]) {
  const calls: Call[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, method: init.method ?? 'GET', body: init.body ? JSON.parse(init.body as string) : undefined })
    const answer = answers.shift() ?? { status: 204 }
    const text = answer.text ?? (answer.body === undefined ? '' : JSON.stringify(answer.body))
    return new Response(answer.status === 204 ? null : text, { status: answer.status, headers: { 'Content-Type': 'application/json' } })
  }))
  return calls
}

afterEach(() => vi.unstubAllGlobals())

describe('HttpFactoryApi', () => {
  it('turns problem details into coded errors', async () => {
    fakeFetch({ status: 409, body: { code: 'repo_already_connected', params: { name: 'orders-api' } } })

    const error = await new HttpFactoryApi().inspectRepository('https://github.com/acme/orders-api').catch((e: unknown) => e)

    expect(error).toBeInstanceOf(FactoryApiError)
    expect(error).toMatchObject({ code: 'repo_already_connected', params: { name: 'orders-api' } })
  })

  it('gives a generic code when the answer is not a problem', async () => {
    fakeFetch({ status: 502, text: '<html>Bad gateway</html>' })

    await expect(new HttpFactoryApi().listProjects()).rejects.toMatchObject({ code: 'server_error' })
  })

  it('signs in again when the server-mode sign-in has ended, and names a refused account', async () => {
    fakeFetch({ status: 401 }, { status: 403 })
    const signIn = vi.fn()
    const api = new HttpFactoryApi('/api', signIn)

    await expect(api.listProjects()).rejects.toMatchObject({ code: 'signed_out' })
    expect(signIn).toHaveBeenCalledOnce()
    await expect(api.listProjects()).rejects.toMatchObject({ code: 'access_denied' })
    expect(signIn).toHaveBeenCalledOnce()
  })

  it('reloads the page to sign in at most once a minute', () => {
    const stored = new Map<string, string>()
    const storage = { getItem: (k: string) => stored.get(k) ?? null, setItem: (k: string, v: string) => void stored.set(k, v) } as Storage
    const reload = vi.fn()

    signInAgain(100_000, storage, reload)
    signInAgain(130_000, storage, reload)
    expect(reload).toHaveBeenCalledOnce()
    signInAgain(170_000, storage, reload)
    expect(reload).toHaveBeenCalledTimes(2)
  })

  it('reads an unknown task and a missing report as nothing', async () => {
    fakeFetch({ status: 404, body: { code: 'task_unknown', params: { id: '9' } } }, { status: 204 })
    const api = new HttpFactoryApi()

    expect(await api.getTask('9')).toBeUndefined()
    expect(await api.getAcceptance('9')).toBeUndefined()
  })

  it('sends the step the human saw with answers and plan decisions', async () => {
    const calls = fakeFetch({ status: 204 }, { status: 204 }, { status: 204 })
    const api = new HttpFactoryApi()

    await api.answerQuestions('7', { q1: 'billing' }, '31')
    await api.approvePlan('7', '32')
    await api.resolveStop('7', { action: 'take_round', round: 2 })

    expect(calls).toEqual([
      { url: '/api/tasks/7/answers', method: 'POST', body: { answers: { q1: 'billing' }, stepId: '31' } },
      { url: '/api/tasks/7/plan/approve', method: 'POST', body: { stepId: '32' } },
      { url: '/api/tasks/7/stop', method: 'POST', body: { action: 'take_round', round: 2 } },
    ])
  })

  it('returns the field errors of a profile the API refuses, and saves a valid one', async () => {
    fakeFetch({ status: 422, body: [{ path: 'thresholds.maxRounds', code: 'range', params: { min: 1, max: 5 } }] }, { status: 200, body: [] })
    const api = new HttpFactoryApi()
    const profile = {
      projectId: '1', version: 1, steps: [], customSteps: [], gates: [], release: { merge: 'pr_only', reviewers: [] }, maxParallel: 2,
      thresholds: { mutation: 50, coverage: 80, maxRounds: 3, maxFixes: 3 }, memory: { budgetTokens: 3000, lint: 'daily' },
    } satisfies Profile

    expect(await api.saveProfile(profile)).toEqual([{ path: 'thresholds.maxRounds', code: 'range', params: { min: 1, max: 5 } }])
    expect(await api.saveProfile(profile)).toEqual([])
  })

  it('checks the profile locally before the round trip', async () => {
    const calls = fakeFetch()
    const profile = {
      projectId: '1', version: 1, steps: [], customSteps: [], gates: [], release: { merge: 'pr_only', reviewers: [] }, maxParallel: 9,
      thresholds: { mutation: 50, coverage: 80, maxRounds: 3, maxFixes: 3 }, memory: { budgetTokens: 3000, lint: 'daily' },
    } satisfies Profile

    expect((await new HttpFactoryApi().saveProfile(profile)).map((e) => e.path)).toEqual(['maxParallel'])
    expect(calls).toEqual([])
  })

  it('lists eval runs and starts one, refused while another runs, and stops it', async () => {
    const calls = fakeFetch({ status: 200, body: [] }, { status: 201, body: { id: '3' } }, { status: 409, body: { code: 'eval_running' } }, { status: 204 })
    const api = new HttpFactoryApi()

    expect(await api.listEvalRuns()).toEqual([])
    expect(await api.startEvalRun()).toMatchObject({ id: '3' })
    await expect(api.startEvalRun()).rejects.toMatchObject({ code: 'eval_running' })
    await api.cancelEvalRun('3')
    expect(calls.map((c) => `${c.method} ${c.url}`)).toEqual(['GET /api/evals', 'POST /api/evals', 'POST /api/evals', 'POST /api/evals/3/cancel'])
  })

  it('starts an eval run of a suite and tags and reads the dataset', async () => {
    const calls = fakeFetch({ status: 201, body: { id: '4' } }, { status: 200, body: { version: 'v1', tags: [], passK: 3, cases: [] } })
    const api = new HttpFactoryApi()

    await api.startEvalRun({ suite: 'regression', tags: ['critic'], passK: true })
    expect((await api.getEvalDataset()).passK).toBe(3)
    expect(calls.map((c) => `${c.method} ${c.url}`)).toEqual(['POST /api/evals', 'GET /api/evals/dataset'])
    expect(calls[0]!.body).toEqual({ suite: 'regression', tags: ['critic'], passK: true })
  })

  it('reaches project memory by fact id and sends the review action', async () => {
    const calls = fakeFetch({ status: 200, body: [] }, { status: 204 }, { status: 200, text: '# Memory' })
    const api = new HttpFactoryApi()

    expect(await api.listMemory('7')).toEqual([])
    await api.reviewMemoryFact('M-3', 'keep_both')
    expect(await api.exportMemoryMarkdown('7')).toBe('# Memory')

    expect(calls.map((c) => `${c.method} ${c.url}`)).toEqual(['GET /api/projects/7/memory', 'POST /api/memory/M-3/review', 'GET /api/projects/7/memory/export'])
    expect(calls[1]!.body).toEqual({ action: 'keep_both' })
  })
})
