import { useQuery } from '../api/context'
import type { ProjectId } from '../api/types'

/** A project's name for titles and breadcrumbs; the id until the projects are loaded (the real API's ids are numbers). */
export function useProjectName(id: ProjectId): string {
  const projects = useQuery((a) => a.listProjects())
  return projects.data?.find((p) => p.id === id)?.name ?? id
}
