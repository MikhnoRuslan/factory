import { afterEach, describe, expect, it } from 'vitest'
import type { ProjectCheck } from '../../api/types'
import i18n from '../../i18n'
import { gateText, lastCheck } from './gateText'

const check = (over: Partial<ProjectCheck>): ProjectCheck => ({
  projectId: 'p', status: 'done', verdict: 'ok', stale: false, profileVersion: 1, currentVersion: 1, commit: 'abc', error: null,
  requestedAt: 0, startedAt: 0, finishedAt: 0, items: [], ...over,
})

describe('gate texts (T-039)', () => {
  afterEach(() => { void i18n.changeLanguage('en') })

  it('come from the gate id, in the current language', () => {
    expect(gateText('policies', 'kind')).toBe('Project policies')
    expect(gateText('sast', 'blocks')).toMatch(/^High-severity findings on lines the task added/)
    void i18n.changeLanguage('ru')
    expect(gateText('policies', 'kind')).toBe('Политики проекта')
  })

  it('fall back for a gate without its own strings', () => {
    expect(gateText('dependency_audit', 'kind')).toBe('dependency_audit')
    expect(gateText('dependency_audit', 'checks')).toBe(i18n.t('settings.gates.fallback.checks'))
    expect(gateText('dependency_audit', 'info')).toBe(i18n.t('settings.gates.fallback.checks'))
    expect(gateText('dependency_audit', 'blocks')).toBe(i18n.t('settings.gates.fallback.blocks'))
    // Not a gate id: an inherited property of the table.
    expect(gateText('toString', 'kind')).toBe('toString')
  })

  it('show the latest readiness check of the gate', () => {
    const now = 10 * 60_000
    expect(lastCheck('sast', undefined, now)).toEqual({ text: i18n.t('settings.gates.lastCheck.none') })
    expect(lastCheck('sast', check({ status: 'running' }), now)).toEqual({ text: i18n.t('settings.gates.lastCheck.running') })
    expect(lastCheck('sast', check({ status: 'failed' }), now)).toEqual({ text: i18n.t('settings.gates.lastCheck.failed') })
    expect(lastCheck('security_review', check({}), now)).toEqual({ text: i18n.t('settings.gates.lastCheck.absent') })

    const found = lastCheck('policies', check({ stale: true, items: [{ group: 'security', key: 'gate.policies', status: 'ok', code: 'paths_none' }] }), now)
    expect(found.status).toBe('ok')
    expect(found.text).toContain('No forbidden paths in the profile')
    expect(found.text).toContain('the profile changed since')
  })

  it('take the worst of a gate with several items (T-042)', () => {
    const items: ProjectCheck['items'] = [
      { group: 'security', key: 'gate.sca', status: 'ok', code: 'image_found', params: { image: 'ghcr.io/google/osv-scanner' } },
      { group: 'security', key: 'gate.sca.dotnet', status: 'warning', code: 'sca_dotnet_vulnerable', params: { count: '1', high: '0', projects: '2', seconds: '3' } },
      { group: 'security', key: 'gate.scale', status: 'failed', code: 'gate_broken' },
    ]
    expect(lastCheck('sca', check({ items }), 0).status).toBe('warning')
  })
})
