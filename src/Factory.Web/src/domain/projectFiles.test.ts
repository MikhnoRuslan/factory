import { describe, expect, it } from 'vitest'
import {
  checkFiles, collisions, diffFiles, fromBase64, fromText, isStoredPath, normalizePath, readZip, selectImport, skillFolders, textOf, toBase64, writeZip,
} from './projectFiles'

const SKILL = '---\nname: review\ndescription: How we review.\n---\nRun `bash ${CLAUDE_SKILL_DIR}/scripts/check.sh`, see [rules](references/rules.md).\n'

describe('stored project files: import', () => {
  it('keeps .factory/, .claude/skills and the rules files, and skips factory.yaml', () => {
    const { files, issues } = selectImport([
      fromText('.factory/factory.yaml', 'version: 2\n'),
      fromText('.factory/prompts/implement.md', 'Be careful.'),
      fromText('.claude/skills/review/SKILL.md', SKILL),
      fromText('.claude/settings.json', '{}'),
      fromText('.claude/CLAUDE.md', 'Claude rules'),
      fromText('AGENTS.md', 'Agent rules'),
      fromText('src/Program.cs', 'class P {}'),
    ])
    expect(files.map((f) => f.path)).toEqual(['.factory/prompts/implement.md', '.factory/skills/review/SKILL.md', 'AGENTS.md', 'CLAUDE.md'])
    expect(issues.map((i) => i.code)).toEqual(['profile_skipped'])
  })

  it('reads an archive of a repository folder from inside that folder', () => {
    const { files } = selectImport([fromText('orders-api/.factory/prompts/a.md', 'x'), fromText('orders-api/AGENTS.md', 'y')])
    expect(files.map((f) => f.path)).toEqual(['.factory/prompts/a.md', 'AGENTS.md'])
  })

  it('gives scripts from Windows the executable flag and LF line ends', () => {
    const { files } = selectImport([fromText('.factory\\hooks\\check.sh', 'echo ok\r\n'), fromText('.factory/prompts/a.md', 'line\r\n')])
    const script = files.find((f) => f.path === '.factory/hooks/check.sh')!
    expect(script.executable).toBe(true)
    expect(textOf(script)).toBe('echo ok\n')
    expect(textOf(files.find((f) => f.path === '.factory/prompts/a.md')!)).toBe('line\r\n')
  })

  it('refuses paths outside the root and stores only profile files and rules', () => {
    for (const path of ['../x.md', '/etc/passwd', 'C:/x.md', '.factory/a/../../b.md']) expect(normalizePath(path)).toBeUndefined()
    expect(isStoredPath('.factory/skills/a/SKILL.md')).toBe(true)
    expect(isStoredPath('.factory/factory.yaml')).toBe(false)
    expect(isStoredPath('src/a.cs')).toBe(false)
  })
})

describe('stored project files: checks', () => {
  it('passes a well-formed skill with references and scripts', () => {
    const files = [
      fromText('.factory/skills/review/SKILL.md', SKILL),
      fromText('.factory/skills/review/references/rules.md', 'See [the skill](../SKILL.md).'),
      fromText('.factory/skills/review/scripts/check.sh', 'echo ok\n', true),
    ]
    expect(skillFolders(files)).toEqual(['.factory/skills/review'])
    expect(checkFiles(files)).toEqual([])
  })

  it('reports front matter, links, fixed paths, arguments and secrets', () => {
    const issues = checkFiles([
      fromText('.factory/skills/a/SKILL.md', '---\ndescription: A.\nallowed-tools: Bash\n---\nUse $ARGUMENTS and [x](../../prompts/a.md) and [y](missing.md).\nRun .claude/skills/a/run.sh\n'),
      fromText('.factory/skills/b/SKILL.md', '---\nname: b\n---\n'),
      fromText('.factory/hooks/deploy.sh', 'TOKEN=ghp_0123456789abcdefghijklmnopqrstuvwxyzAB\n'),
    ])
    const codes = issues.map((i) => `${i.code}:${i.blocking}`)
    expect(codes).toEqual(expect.arrayContaining([
      'skill_name_missing:false', 'skill_allowed_tools:false', 'skill_arguments:false', 'skill_link_outside:true', 'skill_link_missing:false',
      'skill_hard_path:false', 'skill_description_missing:true', 'secret_found:true',
    ]))
  })
})

describe('stored project files: diff and zip', () => {
  it('lists added, removed and changed files with a text diff', () => {
    const changes = diffFiles([fromText('AGENTS.md', 'one\ntwo\n'), fromText('.factory/a.md', 'a')], [fromText('AGENTS.md', 'one\nthree\n')])
    expect(changes.map((c) => [c.path, c.change])).toEqual([['.factory/a.md', 'removed'], ['AGENTS.md', 'modified']])
    expect(changes[1]!.diff).toContain('-two\n+three\n')
  })

  it('round-trips a zip with bytes and executable flags', async () => {
    const files = [
      fromText('.factory/skills/a/SKILL.md', SKILL),
      fromText('.factory/skills/a/run.sh', 'echo ok\n', true),
      { path: '.factory/skills/a/logo.png', content: new Uint8Array([0x89, 0x50, 0, 1]), executable: false },
    ]
    const read = await readZip(fromBase64(toBase64(writeZip(files))))
    expect(diffFiles(files, read)).toEqual([])
  })

  it('refuses what is not a zip archive', async () => {
    await expect(readZip(new TextEncoder().encode('not a zip'))).rejects.toThrow()
  })

  it('stops reading an archive that holds more than the factory stores', async () => {
    const big = writeZip([fromText('.factory/a.md', 'x'.repeat(21 * 1024 * 1024)), fromText('.factory/b.md', 'y'.repeat(21 * 1024 * 1024))])
    await expect(readZip(big)).rejects.toThrow(/larger/)
  })

  it('finds a file where a folder is needed and paths that differ only in case', () => {
    const found = collisions([
      fromText('.factory/skills/x', 'a file'),
      fromText('.factory/skills/x/SKILL.md', 'a skill'),
      fromText('.factory/prompts/A.md', 'one'),
      fromText('.factory/prompts/a.md', 'two'),
      fromText('.factory/Notes/one.md', 'one'),
      fromText('.factory/notes/two.md', 'two'),
    ])
    expect(found.map((i) => i.path).sort()).toEqual(['.factory/notes/two.md', '.factory/prompts/a.md', '.factory/skills/x'])
    expect(found.every((i) => i.code === 'path_collision' && i.blocking)).toBe(true)
  })

})
