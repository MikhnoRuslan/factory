import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import { useTranslation } from 'react-i18next'
import { ToastContext, type ToastMessage } from './toast-context'

export function ToastProvider({ children }: { children: ReactNode }) {
  useTranslation() // re-render on a language switch so a lazy message is re-evaluated
  const [message, setMessage] = useState<ToastMessage | null>(null)
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)
  const show = useCallback((text: ToastMessage) => {
    setMessage(() => text)
    clearTimeout(timer.current)
    timer.current = setTimeout(() => setMessage(null), 2600)
  }, [])
  useEffect(() => () => clearTimeout(timer.current), [])
  return (
    <ToastContext.Provider value={show}>
      {children}
      {message && <div className="toast" role="status">{typeof message === 'function' ? message() : message}</div>}
    </ToastContext.Provider>
  )
}
