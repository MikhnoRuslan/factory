import type { FilesSource, FilesVersion } from '../types'
import { fromText, type StoredFile } from '../../domain/projectFiles'

export interface FilesStore {
  source: FilesSource
  versions: { info: FilesVersion; files: StoredFile[] }[]
}

const MIN = 60_000

/**
 * Stored files of the seed projects (T-036), built fresh per mock instance. orders-api keeps `.factory/` out of git:
 * the factory stores its coding-standard skill (with a reference and a script), a prompt and the agent rules.
 */
export function filesSeed(now: number): Record<string, FilesStore> {
  const v1: StoredFile[] = [
    fromText('.factory/skills/coding-standard/SKILL.md', [
      '---',
      'name: coding-standard',
      'description: How orders-api names things and structures handlers. Use before changing or reviewing code.',
      '---',
      '',
      'Follow [the naming rules](references/naming.md).',
      '',
      'Before you finish, run `bash ${CLAUDE_SKILL_DIR}/scripts/check-style.sh` and fix what it reports.',
      '',
    ].join('\n')),
    fromText('.factory/skills/coding-standard/references/naming.md', '# Naming\n\n- Handlers end with `Handler`.\n- One public type per file.\n'),
    fromText('.factory/skills/coding-standard/scripts/check-style.sh', '#!/usr/bin/env bash\nset -euo pipefail\ndotnet format --verify-no-changes\n', true),
    fromText('.factory/prompts/implement.md', 'Keep endpoints backward compatible: add fields, never rename them.\n'),
    fromText('AGENTS.md', '# orders-api\n\nRun `dotnet test` before you finish. Money is `decimal`, never `double`.\n'),
  ]
  const v2 = v1.map((f) => f.path === '.factory/prompts/implement.md'
    ? fromText(f.path, 'Keep endpoints backward compatible: add fields, never rename them.\nDocument every new field in the OpenAPI description.\n')
    : f)
  const info = (number: number, origin: FilesVersion['origin'], files: StoredFile[], at: number): FilesVersion =>
    ({ number, origin, createdAt: at, files: files.length, bytes: files.reduce((s, f) => s + f.content.length, 0) })
  return {
    'orders-api': {
      source: 'factory',
      versions: [
        { info: info(1, 'import', v1, now - 3 * 24 * 60 * MIN), files: v1 },
        { info: info(2, 'ui', v2, now - 26 * 60 * MIN), files: v2 },
      ],
    },
  }
}
