import type { Profile, ReadinessItem } from '../types'

/**
 * What the simulated readiness check (T-035) finds for a project: the real check runs the gates on the default branch;
 * the mock words its outcome from the profile, so turning a step off turns its item off. `orders-api` has no unit
 * command until its fix is applied, and `billing-service` misses the intake label.
 */
export function readinessItems(profile: Profile, fixed: ReadonlySet<string>, recipients = 0): ReadinessItem[] {
  const id = profile.projectId
  const step = (kind: string) => profile.steps.find((s) => s.kind === kind)
  const codex = profile.steps.some((s) => s.enabled && !!s.model?.startsWith('gpt-'))
  const items: ReadinessItem[] = [
    { group: 'profile', key: 'skill:.factory/skills/conventions', status: 'ok', code: 'file_found', params: { path: '.factory/skills/conventions' } },
    { group: 'profile', key: 'scripts', status: 'ok', code: 'interpreters_found', params: { count: '1' } },
    { group: 'access', key: 'scm.fetch', status: 'ok', code: 'fetched', params: { branch: id === 'billing-service' ? 'develop' : 'main', commit: '4f2a9c1e07b3' } },
    { group: 'access', key: 'scm.push', status: 'ok', code: 'can_push', params: { repo: `acme/${id}` } },
    step('publish')?.enabled === false
      ? { group: 'access', key: 'scm.pull_requests', status: 'off', code: 'off' }
      : { group: 'access', key: 'scm.pull_requests', status: 'ok', code: 'can_open_pull_requests' },
    { group: 'agents', key: 'agent.claude', status: 'ok', code: 'installed', params: { version: '2.4.1 (Claude Code)' } },
    { group: 'agents', key: 'agent.claude.login', status: 'ok', code: 'logged_in' },
    { group: 'agents', key: 'agent.claude.limits', status: 'ok', code: 'limits_read', params: { budget: 'allowed' } },
    codex
      ? { group: 'agents', key: 'agent.codex', status: 'ok', code: 'installed', params: { version: 'codex-cli 0.98.0' } }
      : { group: 'agents', key: 'agent.codex', status: 'off', code: 'off' },
    { group: 'build', key: 'restore:dotnet restore', status: 'ok', code: 'command_passed', params: { command: 'dotnet restore', seconds: '14' } },
    { group: 'build', key: 'build:dotnet build --no-restore', status: 'ok', code: 'command_passed', params: { command: 'dotnet build --no-restore', seconds: '38' } },
  ]
  if (id === 'billing-service') {
    items.splice(5, 0, { group: 'access', key: 'intake.github', status: 'warning', code: 'label_missing', params: { label: 'agent' } })
  }
  if (id === 'orders-api' && !fixed.has('gate.unit')) {
    items.push({
      group: 'gates', key: 'gate.unit', status: 'warning', code: 'no_command',
      fix: { path: 'acceptance.tests.unit.command', value: 'dotnet test --solution Orders.slnx --no-build {filter} --report-xunit-trx --results-directory {results}' },
    })
  } else {
    items.push({ group: 'gates', key: 'gate.unit', status: 'ok', code: 'gate_passed', params: { command: 'dotnet test', summary: '412 passed', seconds: '51' } })
  }
  items.push(
    { group: 'gates', key: 'tests.projects', status: 'ok', code: 'test_projects_split', params: { unit: 'Orders.Tests', integration: 'Orders.IntegrationTests' } },
    { group: 'gates', key: 'gate.integration', status: 'ok', code: 'gate_passed', params: { command: 'dotnet test Orders.slnx --no-build {filter:FullyQualifiedName~Orders.IntegrationTests.}', summary: '38 passed', seconds: '96' } },
    id === 'docs-portal'
      ? {
          group: 'gates', key: 'gate.lint', status: 'failed', code: 'gate_broken', params: { command: 'npm run lint' },
          output: "npm ERR! Missing script: \"lint\"\nnpm ERR! To see a list of scripts, run:\nnpm ERR!   npm run",
        }
      : { group: 'gates', key: 'gate.lint', status: 'ok', code: 'gate_passed', params: { command: 'dotnet format Orders.slnx --verify-no-changes --include {changed}', summary: 'no changes', seconds: '22' } },
    { group: 'gates', key: 'gate.mutation', status: 'ok', code: 'mutation_not_run', params: { command: 'dotnet stryker --solution Orders.slnx --since:{base}' } },
    { group: 'security', key: 'gate.sast', status: 'ok', code: 'image_found', params: { image: 'semgrep/semgrep' } },
    { group: 'security', key: 'gate.secrets', status: 'ok', code: 'image_found', params: { image: 'zricethezav/gitleaks' } },
    // A .NET repository is checked with dotnet list package after restore (T-042); OSV-Scanner reads other ecosystems.
    id === 'docs-portal'
      ? { group: 'security', key: 'gate.sca', status: 'warning', code: 'image_missing', params: { image: 'ghcr.io/google/osv-scanner' } }
      : {
          group: 'security', key: 'gate.sca.dotnet', status: 'warning', code: 'sca_dotnet_vulnerable', params: { count: '1', high: '0', projects: '6', seconds: '9' },
          output: 'medium Acme.Text.Encoding 4.0.1 (transitive) https://github.com/advisories/GHSA-0000-0000-0000',
        },
    // As the real check: no forbidden paths passes; the mock takes every path as matching a file.
    (profile.forbiddenPaths ?? []).length === 0
      ? { group: 'security', key: 'gate.policies', status: 'ok', code: 'paths_none' }
      : { group: 'security', key: 'gate.policies', status: 'ok', code: 'paths_match', params: { count: String(profile.forbiddenPaths!.length) } },
    // The mock sends mail (T-014); a project without recipients is warned about.
    { group: 'notifications', key: 'notifications.email', status: 'ok', code: 'mail_can_send', params: { sender: 'factory@acme.example' } },
    recipients > 0
      ? { group: 'notifications', key: 'notifications.recipients', status: 'ok', code: 'recipients_project', params: { count: String(recipients) } }
      : { group: 'notifications', key: 'notifications.recipients', status: 'warning', code: 'recipients_none' },
  )
  return items
}
