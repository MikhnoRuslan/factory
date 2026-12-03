import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { useTranslation } from 'react-i18next'
import { ToastContext, type Toaster, type ToastMessage, type ToastTone } from './toast-context'

interface Shown {
  id: number
  tone: ToastTone
  message: ToastMessage
}

/** An error stays longer: it usually says what to do next. */
const DURATION: Record<ToastTone, number> = { success: 3000, error: 6000 }
/** Older toasts give way once this many are shown. */
const MAX_SHOWN = 4

export function ToastProvider({ children }: { children: ReactNode }) {
  const { t } = useTranslation() // re-render on a language switch so a lazy message is re-evaluated
  const [shown, setShown] = useState<Shown[]>([])
  const timers = useRef(new Map<number, ReturnType<typeof setTimeout>>())
  const seq = useRef(0)

  const close = useCallback((id: number) => {
    clearTimeout(timers.current.get(id))
    timers.current.delete(id)
    setShown((list) => list.filter((s) => s.id !== id))
  }, [])

  const show = useCallback((tone: ToastTone, message: ToastMessage) => {
    const id = ++seq.current
    timers.current.set(id, setTimeout(() => close(id), DURATION[tone]))
    setShown((list) => {
      const next = [...list, { id, tone, message }]
      const gone = next.slice(0, Math.max(0, next.length - MAX_SHOWN))
      for (const s of gone) {
        clearTimeout(timers.current.get(s.id))
        timers.current.delete(s.id)
      }
      return next.slice(-MAX_SHOWN)
    })
  }, [close])

  useEffect(() => {
    const all = timers.current
    return () => {
      all.forEach((timer) => clearTimeout(timer))
      all.clear()
    }
  }, [])

  const toaster = useMemo<Toaster>(() => ({
    success: (message) => show('success', message),
    error: (message) => show('error', message),
  }), [show])

  return (
    <ToastContext.Provider value={toaster}>
      {children}
      {shown.length > 0 && (
        <div className="toasts">
          {shown.map((s) => (
            <div key={s.id} className={`toast ${s.tone}`} role={s.tone === 'error' ? 'alert' : 'status'}>
              <span className="toast-text">{typeof s.message === 'function' ? s.message() : s.message}</span>
              <button type="button" className="toast-close" aria-label={t('app.close')} onClick={() => close(s.id)}>×</button>
            </div>
          ))}
        </div>
      )}
    </ToastContext.Provider>
  )
}
