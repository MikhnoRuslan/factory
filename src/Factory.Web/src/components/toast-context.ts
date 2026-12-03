import { createContext, useContext } from 'react'

/** A toast is text, or a function producing it, evaluated on every render (follows a language switch). */
export type ToastMessage = string | (() => string)

/** Green for what worked, red for what did not. */
export type ToastTone = 'success' | 'error'

export interface Toaster {
  success(message: ToastMessage): void
  error(message: ToastMessage): void
}

export const ToastContext = createContext<Toaster>({ success: () => {}, error: () => {} })

export function useToast() {
  return useContext(ToastContext)
}
