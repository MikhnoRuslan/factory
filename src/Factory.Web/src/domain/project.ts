/** Route segments under /projects/ that a project id must not shadow. */
const RESERVED = new Set(['new', 'settings'])

/** Shared by the form and the API so both accept exactly the same names; returns an error code. */
export function projectNameError(name: string): 'project_name_invalid' | 'project_name_reserved' | null {
  if (!/^[a-z0-9][a-z0-9-]{1,39}$/.test(name)) return 'project_name_invalid'
  if (RESERVED.has(name)) return 'project_name_reserved'
  return null
}
