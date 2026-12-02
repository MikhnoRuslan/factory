export type DiffRow = { kind: '' | 'add' | 'del' | 'hunk' | 'file' | 'meta'; text: string }

/** Header lines that say something about the file the file row does not: its mode, a rename, a binary change. */
const META = ['new file mode ', 'deleted file mode ', 'old mode ', 'new mode ', 'rename from ', 'rename to ', 'copy from ', 'copy to ', 'Binary files ']

/** The path of `diff --git a/<path> b/<path>` when both sides name the same file, which a path with ` b/` in it cannot confuse. */
function samePath(rest: string): string | undefined {
  const half = (rest.length - 1) / 2
  if (!Number.isInteger(half) || rest[half] !== ' ') return undefined
  const [from, to] = [rest.slice(0, half), rest.slice(half + 1)]
  return from.startsWith('a/') && to.startsWith('b/') && from.slice(2) === to.slice(2) ? to.slice(2) : undefined
}

/**
 * Rows of a unified diff. A `git diff` starts each file with header lines (`diff --git`, `index`, `---`, `+++`): they
 * become one file row with the path, so `--- a/x` and `+++ b/x` are not shown as a removed and an added line. Header
 * lines that carry a change of their own (mode, rename, binary) stay as rows under it.
 */
export function diffRows(diff: string): DiffRow[] {
  const rows: DiffRow[] = []
  let file: DiffRow | undefined
  let header = false
  for (const line of diff.split('\n')) {
    if (line.startsWith('diff --git ')) {
      const rest = line.slice('diff --git '.length)
      file = { kind: 'file', text: samePath(rest) ?? rest }
      rows.push(file)
      header = true
      continue
    }

    if (line.startsWith('@@')) {
      header = false
      rows.push({ kind: 'hunk', text: line })
      continue
    }

    if (header) {
      // The `+++` side names the file unless it was deleted; then `---` does. A rename names its new path.
      if (file && line.startsWith('+++ b/')) file.text = line.slice('+++ b/'.length)
      else if (file && line.startsWith('--- a/') && file.text.startsWith('a/')) file.text = line.slice('--- a/'.length)
      else if (file && line.startsWith('rename to ')) file.text = line.slice('rename to '.length)
      if (META.some((m) => line.startsWith(m))) rows.push({ kind: 'meta', text: line })
      continue
    }

    if (line.startsWith('+')) rows.push({ kind: 'add', text: line.slice(1) })
    else if (line.startsWith('-')) rows.push({ kind: 'del', text: line.slice(1) })
    else rows.push({ kind: '', text: line.startsWith(' ') ? line.slice(1) : line })
  }

  // A diff ends with a newline; the empty row after it is not a line of the change.
  const last = rows.at(-1)
  if (last && last.kind === '' && last.text === '') rows.pop()
  return rows
}
