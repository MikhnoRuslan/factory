import { describe, expect, it } from 'vitest'
import type { ProjectCheck, ReadinessItem } from '../api/types'
import { MockFactoryApi } from '../api/mock/mockApi'
import { checkNeedsAttention, groupItems, readinessVerdict, splitKey } from './readiness'

const item = (key: string, status: ReadinessItem['status'], group: ReadinessItem['group'] = 'gates'): ReadinessItem => ({ group, key, status, code: 'x' })

const check = (over: Partial<ProjectCheck>): ProjectCheck => ({
  projectId: 'p', status: 'done', verdict: 'ok', stale: false, profileVersion: 1, currentVersion: 1, commit: 'abc', error: null,
  requestedAt: 0, startedAt: 0, finishedAt: 0, items: [], ...over,
})

describe('readiness check', () => {
  it('takes the worst status, ignoring what is off', () => {
    expect(readinessVerdict([item('a', 'ok'), item('b', 'off')])).toBe('ok')
    expect(readinessVerdict([item('a', 'ok'), item('b', 'warning')])).toBe('warning')
    expect(readinessVerdict([item('a', 'warning'), item('b', 'failed')])).toBe('failed')
  })

  it('groups items in the screen order and drops empty groups', () => {
    const groups = groupItems([item('gate.unit', 'ok', 'gates'), item('scm.push', 'ok', 'access')])
    expect(groups.map((g) => g.group)).toEqual(['access', 'gates'])
  })

  it('splits a key into what was checked and its subject', () => {
    expect(splitKey('gate.unit')).toEqual({ kind: 'gate.unit' })
    expect(splitKey('restore:dotnet restore')).toEqual({ kind: 'restore', subject: 'dotnet restore' })
  })

  it('warns outside the settings when the check failed, could not run or is stale', () => {
    expect(checkNeedsAttention(undefined)).toBeNull()
    expect(checkNeedsAttention(check({ verdict: 'warning' }))).toBeNull()
    expect(checkNeedsAttention(check({ verdict: 'failed' }))).toBe('failed')
    expect(checkNeedsAttention(check({ status: 'failed', verdict: 'failed' }))).toBe('failed')
    expect(checkNeedsAttention(check({ stale: true }))).toBe('stale')
  })
})

describe('MockFactoryApi: readiness check', () => {
  it('applies a fix as a new profile version and checks again', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0 })
    const before = await a.getProjectCheck('orders-api')
    expect(before.items.find((i) => i.key === 'gate.unit')?.fix).toBeTruthy()
    const version = (await a.getProfile('orders-api')).version

    const running = await a.applyReadinessFix('orders-api', 'gate.unit')
    expect(running.status).toBe('running')
    expect((await a.getProfile('orders-api')).version).toBe(version + 1)

    await new Promise((r) => setTimeout(r, 5))
    const after = await a.getProjectCheck('orders-api')
    expect(after.status).toBe('done')
    expect(after.stale).toBe(false)
    expect(after.items.find((i) => i.key === 'gate.unit')?.status).toBe('ok')
    a.dispose()
  })

  it('refuses a fix the latest check does not offer', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0 })
    await expect(a.applyReadinessFix('billing-service', 'gate.unit')).rejects.toMatchObject({ code: 'readiness_fix_unknown' })
    a.dispose()
  })

  it('marks the check stale once the profile changes', async () => {
    const a = new MockFactoryApi({ live: false, agentDelayMs: 0 })
    const profile = await a.getProfile('billing-service')
    profile.maxParallel = 3
    expect(await a.saveProfile(profile)).toEqual([])
    expect((await a.getProjectCheck('billing-service')).stale).toBe(true)
    a.dispose()
  })
})
