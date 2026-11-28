import { createContext, useContext } from 'react'

/** A toast is text, or a function producing it, evaluated on every render (follows a language switch). */
export type ToastMessage = string | (() => string)

export const ToastContext = createContext<(message: ToastMessage) => void>(() => {})

export function useToast() {
  return useContext(ToastContext)
}
