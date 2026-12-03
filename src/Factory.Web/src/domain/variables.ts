import type { ApiErrorCode } from '../api/errors'

/** Rules of a project's environment variables (T-045), the same as `Factory.Domain.Variables.ProjectVariables`. */

export const MAX_VARIABLES = 200
export const MAX_NAME_LENGTH = 128
export const MAX_VALUE_LENGTH = 32_768

const NAME = /^[A-Za-z_][A-Za-z0-9_]*$/

/**
 * Names the factory sets for the project's commands or its agents itself, keeps away from them, or that change how a
 * program starts (the agent CLI, the shell, the container engine).
 */
const RESERVED = new Set([
  'CI', 'DOCKER_HOST', 'TESTCONTAINERS_RYUK_DISABLED', 'MSBUILDDISABLENODEREUSE', 'DOTNET_CLI_USE_MSBUILD_SERVER',
  'DOTNET_NOLOGO', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'PATH', 'PATHEXT', 'HOME', 'USERPROFILE', 'TEMP', 'TMP',
  'COMSPEC', 'SHELL', 'SYSTEMROOT', 'WINDIR', 'PSMODULEPATH', 'NODE_OPTIONS', 'NODE_PATH', 'LD_PRELOAD', 'LD_LIBRARY_PATH',
  'GH_TOKEN', 'GITHUB_TOKEN', 'GH_ENTERPRISE_TOKEN', 'GITHUB_ENTERPRISE_TOKEN',
  'ANTHROPIC_API_KEY', 'ANTHROPIC_AUTH_TOKEN', 'ANTHROPIC_BASE_URL', 'OPENAI_API_KEY', 'OPENAI_BASE_URL',
].map((n) => n.toUpperCase()))

const RESERVED_PREFIXES = ['FACTORY_', 'FACTORY__', 'COMPOSE_', 'CLAUDE_', 'CODEX_', 'GIT_', 'DYLD_', 'DOTNET_STARTUP_HOOKS']

export function isReservedName(name: string): boolean {
  const upper = name.toUpperCase()
  return RESERVED.has(upper) || RESERVED_PREFIXES.some((p) => upper.startsWith(p))
}

export interface VariableProblem {
  code: ApiErrorCode
  name: string
}

/** The first problem of a set of variables, or null; names compare without case, as Windows reads them. */
export function validateVariables(variables: { name: string; value: string | null }[]): VariableProblem | null {
  if (variables.length > MAX_VARIABLES) return { code: 'variables_too_many', name: '' }
  const seen = new Set<string>()
  for (const { name, value } of variables) {
    if (name.length > MAX_NAME_LENGTH || !NAME.test(name)) return { code: 'variable_name_invalid', name }
    if (isReservedName(name)) return { code: 'variable_name_reserved', name }
    if (seen.has(name.toUpperCase())) return { code: 'variable_duplicate', name }
    seen.add(name.toUpperCase())
    if (value !== null && (value.length > MAX_VALUE_LENGTH || value.includes('\0'))) return { code: 'variable_value_invalid', name }
  }
  return null
}
