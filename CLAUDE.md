# Dark Factory — notes for Claude

Autonomous multi-project coding pipeline: task (UI / Jira / GitHub) → Refinement → Planning → Plan approval → Implement → Write tests → Critic → Judge → Acceptance gates → Publish PR, plus project memory. Claude Code and Codex run as CLIs on subscriptions; the factory core is .NET + PostgreSQL. Overview and diagram: [README.md](README.md).

**Status (2026-12-02):** design, ADRs, 4 PoCs and the React UI on a mock API are done. The backend solution skeleton (`Factory.slnx`, T-001) and CI are in place; the project profile (T-006) is in `src/Factory.Domain/Profiles`, the step queue and task transitions (T-005) in `src/Factory.Data/Queue` with the loop in `Factory.Orchestrator`, task worktrees (T-009) in `src/Factory.Workspace`, agent CLIs, the agent step runner (T-007) and step contracts with prompts and schemas (T-008) in `src/Factory.AgentRunner`, the SCM gateway with the GitHub adapter (T-010) in `src/Factory.Scm`, the acceptance environment (T-015: restore, build, test services) test gates with baseline (T-016) and the acceptance step with verdict, report and fix loop (T-018) in `src/Factory.Verification`; step worktrees (`StepWorkspaces`) live in `Factory.Workspace`. Publish PR with the release notes step and the pull request watcher (T-019) is in `src/Factory.Scm/Publishing`. Built-in step skills (T-033) live in `src/Factory.AgentRunner/Steps/Skills/` and load natively per session (`Agents/StepSkills.cs`: a Claude plugin via `--plugin-dir`, Codex `.agents/skills/factory-*`). Planning writes two plans in parallel and merges them (T-034: `AgentStepRunner.RunPlanningAsync`, drafts in `plan_drafts`; profile format version 2). The Factory API (T-021) is in `src/Factory.Api/Api`: REST under `/api` in the shapes of `src/Factory.Web/src/api/types.ts`, the SignalR hub `/api/live` fed by Postgres `LISTEN`, OpenAPI at `/api/openapi.json`. Subscription limits (T-028): the budget rule in `src/Factory.Domain/Limits`, `SubscriptionLimits` in Data; workers leave a paused provider's steps in the queue. The UI talks to the real API through `api/http/httpApi.ts` (`npm run dev:api`, T-022), and the API serves the UI built with `npm run build:api` itself (`Factory:WebRoot`, `Startup/WebUi.cs`); the mock stays for `npm run dev`, tests and e2e. The human screens (Inbox, STOP decision, new task) work on the real API too (T-023); a task's STOP is worded from `stopCode`. Intake from GitHub Issues (T-012) polls labelled issues and talks to their authors in comments (`src/Factory.Scm/Intake`). Security gates (T-017): Semgrep, gitleaks and OSV-Scanner in Podman plus forbidden paths in `src/Factory.Verification/Gates/SecurityScanners.cs`, and the `security_review` agent step right after Acceptance. Project memory storage and learning (T-031): rules in `src/Factory.Domain/Memory`, `MemoryRepository` and `MemoryHarvest` in Data, step learnings, evidence checks, the Haiku curator and `MemoryWorker` in `src/Factory.AgentRunner/Memory`, endpoints in `Api/MemoryEndpoints.cs`. Giving facts to steps and lint (T-032): selection and budget in `Domain/Memory/MemoryPackage.cs`, lint rules in `MemoryLintRules`, `.factory-run/memory/` written by `MemoryContext` from `StepContracts`, `MemoryLinter` and `MemoryLintWorker` in `src/Factory.AgentRunner/Memory`. The eval dataset (T-026) is in `evals/v1` (three invented .NET projects, 28 cases, format `EvalCaseFormat` in `src/Factory.Domain/Evals`), checked by `pwsh ./evals/verify.ps1`. The eval harness (T-027) is in `src/Factory.Verification/Evals`: each case runs as a manual task of a hidden project with `scm: local` (`LocalScmProvider`, a bare origin on disk) and `eval_run_id`, a human simulator answers from the oracle, and the released branch is measured in copies; runs are in `EvalRepository`, `/api/evals` and the Evals screen; a run can be paused and resumed (`paused` status: the worker keeps the case's task in line with the run, paused time is not the case's time) or stopped; the screen lists every case of a run from its start with its criteria (`EvalCatalog`/`EvalCriteria`), and one case can be rerun (`RerunCaseAsync`: a new attempt in the going run, or the finished run reopened for that case alone with `only_cases`/`reopened_from`). Server-mode sign-in (T-025): OpenID Connect against Entra ID with a session cookie in `src/Factory.Api/Startup/Access.cs` (`Factory:Auth`); human actions record the signed-in name. The project readiness check (T-035): `IReadinessCheck` parts (`ScmReadiness`, `AgentReadiness`, `GateReadiness`), `ReadinessRunner`/`ReadinessWorker` in `src/Factory.Verification/Readiness`, `project_checks` in Data, `/api/projects/{id}/check`, the settings card and banners in the UI; the check runs the gates with `GatePurpose.Readiness` (no retries, Stryker only probed). Default .NET gate commands split integration test projects off the unit gate (`Gates/TestProjects.cs`, `{filter:expression}`) and lint only the changed files (`{changed}`). Files the factory stores for a project (T-036): `projects.files_source` (repo or factory), versions in `project_file_versions`/`project_files` (`ProjectFilesRepository`), rules in `Domain/Profiles/ProjectFiles*.cs`, steps read them through `StepContext.Files` and `Agents/AgentRules.cs`, endpoints in `Api/ProjectFilesEndpoints.cs`, the "Skills and files" settings tab. A project is deleted from the factory only (`DELETE /api/projects/{id}`: `ProjectRepository.DeleteAsync`, then its clone and worktrees; `WorkspaceJanitor` finishes what was busy), refused while a task is unfinished or its readiness check runs; in local mode a path on this machine connects a local working copy (`scm: local`, T-039) whose default profile has Publish PR off, so tasks end `branch_ready` with `factory/<task>` pushed into it; the UI toasts are green (`toast.success`) or red (`toast.error`). Project environment variables (T-045): values kept out of the repository in `project_variables`, encrypted by `VariableCipher` (key `Factory:Variables:Key` or `<DataDirectory>/variables.key`), rules and masking in `Domain/Variables`, applied by `AcceptanceEnvironment` (commands, compose, baseline key) and `AgentStepRunner` (only `forAgents` ones), endpoints in `Api/ProjectVariablesEndpoints.cs`, the settings tab `?tab=variables`. A custom agent step chooses project skills in its editor (T-046): `customSteps[].skills` and `skillOptions` of the screen's profile map onto `skills[].steps` in `ProfileViews.Apply`/`BindStep`. Gate integrity and untrusted text (T-043): task text and human answers reach agents inside `<task_text>`/`<human_answer>` blocks (`StepContracts.TaskText`, `UntrustedTextRule`); the `integrity` gate (`Gates/TestIntegrity.cs`) fails acceptance when tests of the baseline go missing or skipped without `removed_tests` in the implement result, or when test, gate, CI or `.factory/` settings change; for a bug fix (`bugfix` from Planning) the `regression` gate runs the change's tests on the base commit (`Baselines.ProveFixAsync`, `BugfixProof`), report-only unless `acceptance.bugfix_proof.blocking`. The rest of the MVP and post-MVP work is planned in `task/`.

## Where things are

| Need | Look in |
|---|---|
| Why something is designed the way it is | `docs/adr/NNNN-*.md` (index: `docs/adr/README.md`). ADRs are in Russian, format: context → comparison table (🟢🟡🔴) → decision → consequences |
| What to build next, dependencies, MVP | `task/README.md`, `task/T-0NN-*.md` |
| Measured facts (timings, CLI quirks) | `poc/README.md` and each `poc/*.Poc/README.md` |
| Screen specs, design tokens, prototypes | `design/` |
| UI code | `src/Factory.Web/src` — `api/types.ts` (the Factory API contract), `api/http/` (client of the real API), `api/mock/` (in-memory implementation + seed), `domain/` (pure logic), `pages/`, `components/`, `i18n/locales/{en,ru}/` |
| UI end-to-end scenarios | `src/Factory.Web/e2e/*.spec.ts` |
| Diagrams for docs | `docs/diagrams/*.js` → PNG via the `dark-diagram` skill |
| C4, pipeline, stage details, UI wireframes | Miro board (link in `docs/adr/README.md`), light "Bright Paper" style, Russian labels |

Key ADRs: 0001 own state machine · 0004 CLIs on subscriptions (own `CLAUDE_CONFIG_DIR`) · 0007 new session per step, context package in, JSON out · 0008 critic/judge/fix loops · 0009 project profile `.factory/` · 0011 acceptance gates · 0013 worktree + compose isolation · 0014 custom steps, optional Publish PR · 0015 UI stack + i18n · 0018 project memory.

## Commands

```bash
cd src/Factory.Web
npm run dev      # Vite on 5173 with the in-memory mock (e2e uses its own server on 4300)
npm run dev:api  # the same UI against the real Factory API on 5180 (./factory.ps1 up) through Vite's proxy
npm test         # vitest
npm run e2e      # Playwright in local Chrome; ~2 min
npm run lint     # oxlint
npm run build    # tsc -b + vite build
npm run build:api  # the same for the real API into dist-api/, served by ./factory.ps1 up on 5180
cd poc && dotnet test   # PoC unit tests, no agents (VSTest, own global.json)

# repo root: backend (Factory.slnx)
pwsh ./factory.ps1 check|up|down|status   # local run: Factory DB in podman compose (127.0.0.1:55433) + API on 5180
dotnet build
dotnet test                         # xUnit v3 on Microsoft.Testing.Platform (global.json)
dotnet format --verify-no-changes   # CI fails on style
```

Backend rules: package versions only in `Directory.Packages.props`; warnings are errors; containers (`Orchestrator`, `AgentRunner`, `Verification`, `Scm`) reference only `Factory.Domain`, `Factory.Data` and the shared worktree library `Factory.Workspace` — `tests/Factory.Architecture.Tests` enforces this, update its table when adding a project. Schema changes go into a new `src/Factory.Data/Migrations/V000N__name.sql`, never into an applied one; new status values need both the CHECK and `DbValues`. DB tests use Testcontainers on Podman (label `factory.tests`, shared fixture in `tests/Factory.Testing`). Logging uses `[LoggerMessage]` source-generated methods (CA1848 is an error).

## Working rules

- Talk to the user in Russian; code, comments, commit messages in English. Docs in this repo (ADR, task, design, READMEs) are in Russian.
- **The GitHub repo is public.** No client names, ticket keys, internal class names or URLs in commits; seed data uses invented names (`acme/orders-api`).
- Commit, push and merge only when asked. Branch first, merge into `main`, then delete the branch when asked.
- After each code stage: review with `codex exec --sandbox read-only -m gpt-6.2-sol "<scoped prompt>"`, fix the confirmed findings, report.
- Check UI changes in a real browser with the Playwright MCP (resize to 1440×900, screenshot, console), then delete `.playwright-mcp/`.
- Podman, not Docker. Never run broad `prune` commands on the user's machine; tear down by label.
- A design change that affects an ADR updates the ADR (mark "уточнено <date>") and, if visible on a diagram, the Miro board.

## UI conventions (src/Factory.Web)

- All data goes through the `FactoryApi` interface; the mock must behave like the real API (codes, validation, state transitions). Errors are codes (`FactoryApiError`, `ProfileValidationError`), rendered by `errorText` / `validationText`.
- Strings live in `i18n/locales/en/*.ts`; `ru` is typed with `Messages<typeof en>`, so a missing key fails `tsc`. Russian plurals need `_one/_few/_many/_other`.
- Lists paginate by 20 with the page in the URL (`useUrlPagination`). When updating search params from handlers, build them from `currentSearchParams()` (react-router gives functional updaters a stale copy).
- Tooltips: `TipRow` for whole rows (follows the cursor, hidden over controls), `Hint` for small elements; no native `title`.
- The mock is in memory: `page.goto` in e2e resets it, so navigate inside the app after a mutation. Seed modules must not be mutated (clone per instance).
- On Windows, long multi-line edits via Bash heredoc break; write a Python script into the scratchpad and run it. Never `open(f, 'w')` and read the same file in one expression.
