import { Fragment, type ReactNode } from 'react'
import { useParams } from 'react-router-dom'

/**
 * Remounts the page when the route id changes, so local UI state (selected step, form drafts)
 * never leaks from one task or project into another.
 */
export function KeyedByParam({ children }: { children: ReactNode }) {
  const { id } = useParams()
  return <Fragment key={id}>{children}</Fragment>
}
