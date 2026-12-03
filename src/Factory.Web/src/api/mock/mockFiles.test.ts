import { describe, expect, it } from 'vitest'
import { MockFactoryApi } from './mockApi'
import { fromText, toBase64, writeZip } from '../../domain/projectFiles'
import { FactoryApiError } from '../errors'

function api() {
  return new MockFactoryApi({ live: false, agentDelayMs: 0 })
}

describe('MockFactoryApi: stored project files (T-036)', () => {
  it('seeds orders-api with a skill of several files read from the factory', async () => {
    const files = await api().getProjectFiles('orders-api')
    expect(files.source).toBe('factory')
    expect(files.version?.number).toBe(2)
    const skill = files.skills.find((s) => s.name === 'coding-standard')!
    expect(skill.files).toBe(3)
    expect(skill.steps).toEqual(['implement', 'write_tests', 'critic'])
    expect(files.files.find((f) => f.path.endsWith('check-style.sh'))?.executable).toBe(true)
  })

  it('previews a zip import with its changes and applies it as a new version', async () => {
    const a = api()
    const zip = toBase64(writeZip([
      fromText('.factory/skills/review/SKILL.md', '---\nname: review\ndescription: How we review.\n---\n'),
      fromText('.factory/skills/review/scripts/run.sh', 'echo ok\r\n'),
    ]))
    const preview = await a.importFiles('docs-portal', { baseVersion: 0, apply: false, zip })
    expect(preview.version).toBeUndefined()
    expect(preview.changes.map((c) => c.change)).toEqual(['added', 'added'])

    const applied = await a.importFiles('docs-portal', { baseVersion: 0, apply: true, zip })
    expect(applied.version?.number).toBe(1)
    const content = await a.getFileContent('docs-portal', '.factory/skills/review/scripts/run.sh')
    expect(content).toMatchObject({ executable: true, text: 'echo ok\n' })
  })

  it('refuses an import with blocking issues and a change on an outdated version', async () => {
    const a = api()
    const zip = toBase64(writeZip([fromText('.factory/skills/bad/SKILL.md', 'no front matter')]))
    const refused = await a.importFiles('docs-portal', { baseVersion: 0, apply: true, zip })
    expect(refused.version).toBeUndefined()
    expect(refused.issues.some((i) => i.code === 'skill_front_matter' && i.blocking)).toBe(true)

    await expect(a.saveFile('orders-api', { path: 'AGENTS.md', baseVersion: 1, text: 'x' })).rejects.toMatchObject({ code: 'files_outdated' })
    await expect(a.saveFile('orders-api', { path: 'src/a.cs', baseVersion: 2, text: 'x' })).rejects.toBeInstanceOf(FactoryApiError)
  })

  it('edits and deletes files as new versions with a history diff', async () => {
    const a = api()
    const saved = await a.saveFile('orders-api', { path: 'AGENTS.md', baseVersion: 2, text: 'New rules.\n' })
    expect(saved.version?.number).toBe(3)
    const changes = await a.getFilesChanges('orders-api', 3)
    expect(changes).toEqual([expect.objectContaining({ path: 'AGENTS.md', change: 'modified' })])

    const removed = await a.deleteFile('orders-api', '.factory/skills/coding-standard', 3)
    expect(removed.version?.number).toBe(4)
    expect((await a.getProjectFiles('orders-api')).skills).toEqual([])
    expect((await a.listFilesVersions('orders-api')).map((v) => v.number)).toEqual([4, 3, 2, 1])
  })

  it('binds a skill to steps through the profile and refuses plan approval', async () => {
    const a = api()
    const files = await a.getProjectFiles('orders-api')
    const folder = '.factory/skills/coding-standard'
    expect(await a.bindSkillSteps('orders-api', { folder, steps: ['plan_approval'], profileVersion: files.profileVersion }))
      .toEqual([expect.objectContaining({ code: 'human_gate' })])

    expect(await a.bindSkillSteps('orders-api', { folder, steps: ['judge'], profileVersion: files.profileVersion })).toEqual([])
    const after = await a.getProjectFiles('orders-api')
    expect(after.skills[0]?.steps).toEqual(['judge'])
    expect(after.profileVersion).toBe(files.profileVersion + 1)
    const judge = (await a.getProfile('orders-api')).steps.find((s) => s.kind === 'judge')
    expect(judge?.skills).toContainEqual({ name: 'coding-standard', source: 'project' })
  })

  it('keeps the bindings of two skill folders with one name apart, by their full paths', async () => {
    const a = api()
    const zip = toBase64(writeZip([
      fromText('.factory/skills/review/SKILL.md', '---\nname: review\ndescription: How we review.\n---\n'),
      fromText('.factory/team/review/SKILL.md', '---\nname: review\ndescription: How the team reviews.\n---\n'),
    ]))
    await a.importFiles('docs-portal', { baseVersion: 0, apply: true, zip })
    const profileVersion = (await a.getProjectFiles('docs-portal')).profileVersion
    await a.bindSkillSteps('docs-portal', { folder: '.factory/skills/review', steps: ['implement'], profileVersion })
    await a.bindSkillSteps('docs-portal', { folder: '.factory/team/review', steps: ['critic'], profileVersion: profileVersion + 1 })

    const skills = (await a.getProjectFiles('docs-portal')).skills
    expect(skills.find((s) => s.folder === '.factory/skills/review')?.steps).toEqual(['implement'])
    expect(skills.find((s) => s.folder === '.factory/team/review')?.steps).toEqual(['critic'])
  })

  it('shows no diff of a file with a secret and refuses an apply whose files changed since the preview', async () => {
    const a = api()
    const secret = toBase64(writeZip([fromText('.factory/hooks/deploy.sh', 'TOKEN=ghp_0123456789abcdefghijklmnopqrstuvwxyzAB\n')]))
    const preview = await a.importFiles('docs-portal', { baseVersion: 0, apply: false, zip: secret })
    expect(preview.changes).toEqual([{ path: '.factory/hooks/deploy.sh', change: 'added' }])

    const zip = toBase64(writeZip([fromText('AGENTS.md', 'Rules.')]))
    const first = await a.importFiles('docs-portal', { baseVersion: 0, apply: false, zip })
    expect(first.digest).toMatch(/^[0-9a-f]{64}$/)
    await expect(a.importFiles('docs-portal', { baseVersion: 0, apply: true, zip, digest: '0'.repeat(64) }))
      .rejects.toMatchObject({ code: 'files_import_changed' })
    expect((await a.importFiles('docs-portal', { baseVersion: 0, apply: true, zip, digest: first.digest })).version?.number).toBe(1)
  })

  it('records the file version on agent steps of a project that reads from the factory', async () => {

    const a = api()
    // docs-portal reads from the repository until switched; then its steps record the version (0: none stored yet).
    expect((await a.getProjectFiles('docs-portal')).source).toBe('repo')
    await a.setFilesSource('docs-portal', 'factory')
    const created = await a.createTask({ projectId: 'docs-portal', title: 'A task', description: 'A description that is long enough' })
    expect(created.steps[0]?.filesVersion).toBe(0)
  })
})
