import { useEffect } from 'react'
import { useLatest } from '../api/context'

/**
 * Linear-style shortcuts. Keys are lower-case single keys, "g x" sequences or "mod+k".
 * Ignored while typing in inputs, textareas and selects.
 */
export function useHotkeys(bindings: Record<string, () => void>) {
  const ref = useLatest(bindings)

  useEffect(() => {
    let pendingG = false
    let timer: ReturnType<typeof setTimeout> | undefined
    const onKey = (e: KeyboardEvent) => {
      const target = e.target as HTMLElement | null
      if (target?.closest('input, textarea, select, [contenteditable="true"]')) return
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') {
        ref.current['mod+k']?.()
        e.preventDefault()
        return
      }
      if (e.ctrlKey || e.metaKey || e.altKey) return
      const key = e.key.toLowerCase()
      if (pendingG) {
        pendingG = false
        clearTimeout(timer)
        const action = ref.current[`g ${key}`]
        if (action) { action(); e.preventDefault() }
        return
      }
      if (key === 'g') {
        pendingG = true
        timer = setTimeout(() => { pendingG = false }, 1000)
        return
      }
      const action = ref.current[key]
      if (action) { action(); e.preventDefault() }
    }
    window.addEventListener('keydown', onKey)
    return () => { window.removeEventListener('keydown', onKey); clearTimeout(timer) }
  }, [ref])
}
