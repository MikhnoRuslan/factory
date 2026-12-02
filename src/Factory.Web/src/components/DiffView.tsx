import { diffRows } from '../domain/diff'

/** Unified diff viewer. Enough for review screens; Monaco can replace it later without changing callers. */
export function DiffView({ diff, maxHeight }: { diff: string; maxHeight?: number }) {
  const rows = diffRows(diff)
  return (
    <div className="diff" style={{ maxHeight }} aria-label="diff">
      {/* Rows take the width of the longest line, so the add/del colour runs under horizontally scrolled text. */}
      <div className="diff-body">
      {rows.map((row, i) => (
        <div key={i} className={`diff-line ${row.kind}`}>
          <span className="sign">{row.kind === 'add' ? '+' : row.kind === 'del' ? '−' : ''}</span>
          <span>{row.text || ' '}</span>
        </div>
      ))}
      </div>
    </div>
  )
}
