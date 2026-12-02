import { describe, expect, it } from 'vitest'
import { diffRows } from './diff'

describe('diffRows', () => {
  it('folds git file headers into one row per file', () => {
    const diff = [
      'diff --git a/src/Retry.cs b/src/Retry.cs',
      'new file mode 100644',
      'index 0000000..1f16122',
      '--- /dev/null',
      '+++ b/src/Retry.cs',
      '@@ -0,0 +1,2 @@',
      '+namespace Billing;',
      '+',
      'diff --git a/README.md b/README.md',
      'index 1f16122..2a3b4c5 100644',
      '--- a/README.md',
      '+++ b/README.md',
      '@@ -1,2 +1,2 @@',
      ' # Billing',
      '-old',
      '+new',
      '',
    ].join('\n')

    expect(diffRows(diff)).toEqual([
      { kind: 'file', text: 'src/Retry.cs' },
      { kind: 'meta', text: 'new file mode 100644' },
      { kind: 'hunk', text: '@@ -0,0 +1,2 @@' },
      { kind: 'add', text: 'namespace Billing;' },
      { kind: 'add', text: '' },
      { kind: 'file', text: 'README.md' },
      { kind: 'hunk', text: '@@ -1,2 +1,2 @@' },
      { kind: '', text: '# Billing' },
      { kind: 'del', text: 'old' },
      { kind: 'add', text: 'new' },
    ])
  })

  it('keeps a change that lives only in the header and names a path with " b/" in it', () => {
    const diff = [
      'diff --git a/run.sh b/run.sh',
      'old mode 100644',
      'new mode 100755',
      'diff --git a/some b/file.txt b/some b/file.txt',
      'index 1..2 100644',
      '--- a/some b/file.txt',
      '+++ b/some b/file.txt',
      '@@ -1 +1 @@',
      '-a',
      '+b',
      'diff --git a/old.cs b/new.cs',
      'similarity index 100%',
      'rename from old.cs',
      'rename to new.cs',
    ].join('\n')

    expect(diffRows(diff).filter((r) => r.kind === 'file' || r.kind === 'meta')).toEqual([
      { kind: 'file', text: 'run.sh' },
      { kind: 'meta', text: 'old mode 100644' },
      { kind: 'meta', text: 'new mode 100755' },
      { kind: 'file', text: 'some b/file.txt' },
      { kind: 'file', text: 'new.cs' },
      { kind: 'meta', text: 'rename from old.cs' },
      { kind: 'meta', text: 'rename to new.cs' },
    ])
  })

  it('reads a bare hunk without git headers', () => {
    expect(diffRows('@@ -1 +1 @@\n-a\n+b').map((r) => r.kind)).toEqual(['hunk', 'del', 'add'])
  })
})
