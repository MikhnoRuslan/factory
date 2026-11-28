import { createContext, useContext, useEffect } from 'react'

export interface PageTitle {
  title: string
  /** Optional breadcrumb before the title, e.g. the parent list. */
  crumb?: { label: string; to?: string }
}

export const TitleContext = createContext<(title: PageTitle) => void>(() => {})

/** Sets the title shown in the top bar and the document title. Dependencies are plain strings, so it runs only on change. */
export function usePageTitle(title: string, crumb?: PageTitle['crumb']) {
  const set = useContext(TitleContext)
  const label = crumb?.label
  const to = crumb?.to
  useEffect(() => {
    set({ title, crumb: label ? { label, to } : undefined })
    document.title = `${title} · Dark Factory`
  }, [set, title, label, to])
}
