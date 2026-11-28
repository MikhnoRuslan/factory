import { useId, useRef, useState, type HTMLAttributes, type KeyboardEvent, type MouseEvent, type ReactNode } from 'react'

type TipRowProps = { text: string; className: string; children: ReactNode } & Omit<HTMLAttributes<HTMLDivElement>, 'className' | 'children'>

// Space the bubble needs before it flips to the other side of the cursor.
const FLIP_X = 380
const FLIP_Y = 120
/** Over these the row's description would cover what the user is about to operate, so it stays hidden. */
const CONTROLS = 'select, input, textarea, button, a, label, [role="switch"], [role="radio"], [role="combobox"]'

/**
 * A row that explains itself. With the mouse the description follows the cursor over the row,
 * except over its controls; with the keyboard it shows under the row when the row itself is focused. It is announced
 * through aria-describedby, flips near the screen edges and hides on Escape.
 */
export function TipRow({ text, className, children, onKeyDown, onMouseMove, onFocus, ...rest }: TipRowProps) {
  const id = useId()
  const ref = useRef<HTMLDivElement>(null)
  const [placement, setPlacement] = useState({ cursor: false, up: false, left: false, control: false })
  const [dismissed, setDismissed] = useState(false)

  const follow = (e: MouseEvent<HTMLDivElement>) => {
    const row = ref.current
    if (row) {
      const rect = row.getBoundingClientRect()
      // CSS variables move the bubble without re-rendering on every mouse move.
      row.style.setProperty('--tip-x', `${e.clientX - rect.left}px`)
      row.style.setProperty('--tip-y', `${e.clientY - rect.top}px`)
      const control = e.target instanceof Element && !!e.target.closest(CONTROLS) && row.contains(e.target.closest(CONTROLS))
      const next = { cursor: true, up: window.innerHeight - e.clientY < FLIP_Y, left: window.innerWidth - e.clientX < FLIP_X, control }
      if (next.cursor !== placement.cursor || next.up !== placement.up || next.left !== placement.left || next.control !== placement.control) setPlacement(next)
    }
    onMouseMove?.(e)
  }

  const focus = () => {
    setDismissed(false)
    const rect = ref.current?.getBoundingClientRect()
    setPlacement({ cursor: false, up: rect ? window.innerHeight - rect.bottom < 140 : false, left: false, control: false })
  }

  const classes = [className, 'tip-row', placement.cursor && 'at-cursor', placement.up && 'up', placement.left && 'flip-x', placement.control && 'over-control', dismissed && 'dismissed']
  return (
    <div
      {...rest}
      ref={ref}
      className={classes.filter(Boolean).join(' ')}
      aria-describedby={id}
      onMouseEnter={() => setDismissed(false)}
      onMouseMove={follow}
      onFocus={(e) => { focus(); onFocus?.(e) }}
      onKeyDown={(e: KeyboardEvent<HTMLDivElement>) => { if (e.key === 'Escape') setDismissed(true); onKeyDown?.(e) }}
    >
      {children}
      <span role="tooltip" id={id} className="tip-bubble">{text}</span>
    </div>
  )
}

/**
 * Small-element hint in the same style as row tooltips (replaces the browser's native `title`).
 * The wrapped element keeps its own accessible name, so the bubble is hidden from screen readers.
 */
export function Hint({ text, align = 'start', children }: { text: string; align?: 'start' | 'end'; children: ReactNode }) {
  return (
    <span className={`hint-host${align === 'end' ? ' end' : ''}`}>
      {children}
      <span className="tip-bubble" aria-hidden="true">{text}</span>
    </span>
  )
}
