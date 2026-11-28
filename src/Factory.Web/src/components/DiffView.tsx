/** Unified diff viewer. Enough for review screens; Monaco can replace it later without changing callers. */
export function DiffView({ diff, maxHeight }: { diff: string; maxHeight?: number }) {
  const lines = diff.split('\n')
  return (
    <div className="diff" style={{ maxHeight }} aria-label="diff">
      {/* Rows take the width of the longest line, so the add/del colour runs under horizontally scrolled text. */}
      <div className="diff-body">
      {lines.map((line, i) => {
        const kind = line.startsWith('@@') ? 'hunk' : line.startsWith('+') ? 'add' : line.startsWith('-') ? 'del' : ''
        const sign = kind === 'add' ? '+' : kind === 'del' ? '−' : ''
        const text = kind === 'add' || kind === 'del' ? line.slice(1) : line
        return (
          <div key={i} className={`diff-line ${kind}`}>
            <span className="sign">{sign}</span>
            <span>{text || ' '}</span>
          </div>
        )
      })}
      </div>
    </div>
  )
}
