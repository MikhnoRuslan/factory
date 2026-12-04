// Branch names of tasks (T-047), as the factory checks them: the same rules as `git check-ref-format` for a branch.

/** The `release.branch` template when the profile leaves it out: `{key}` is the Jira key or the issue number. */
export const DEFAULT_BRANCH_TEMPLATE = 'feature/{key}'

/** A name git accepts as `refs/heads/<name>`, and that is not an option, a full ref or `HEAD`. */
export function isValidBranchName(name: string): boolean {
  if (name.length === 0 || name.length > 200 || name.startsWith('-') || name.startsWith('refs/') || name === 'HEAD') return false
  if (name.startsWith('/') || name.endsWith('/') || name.endsWith('.')) return false
  if (name.includes('..') || name.includes('//') || name.includes('@{')) return false
  // eslint-disable-next-line no-control-regex
  if (/[\x00-\x20\x7f~^:?*[\\]/.test(name)) return false
  return name.split('/').every((part) => !part.startsWith('.') && !part.endsWith('.lock'))
}

/** Why a `release.branch` template cannot be used, as a validation code, or null when it can. */
export function branchTemplateError(template: string): 'branch_template_key' | 'branch_template_invalid' | null {
  if (!template.includes('{key}')) return 'branch_template_key'
  return isValidBranchName(template.replaceAll('{key}', 'ABC-123')) ? null : 'branch_template_invalid'
}
