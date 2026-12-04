---
name: implementation-plan
description: Write an implementation plan for a task in an existing repository that another engineer can follow without questions - ordered steps, the files that change, the risks and what the tests must cover. Use when a step asks you to plan a task.
---

# Implementation plan

Another engineer (or agent) implements your plan without talking to you, and a reviewer checks the result against
it. Write for them: concrete, grounded in this repository, no filler.

## Study before you plan

- Find where the change lives: the entry point (endpoint, command, screen, job), the code it calls, the data it
  touches.
- Find the closest existing feature and follow its pattern: layers, naming, validation, errors, logging, tests.
- Check how the project builds and tests (solution and project files, package scripts, CI configuration).
- Read the project's rules (`CLAUDE.md`, `AGENTS.md`, contributing guides, analyzers and linters) and plan within them.

## Steps

- Ordered so the code builds after each step where possible: contracts and data first, then logic, then the callers
  and UI, then tests.
- Each step names what changes and where (file, type or function), and how: "Add `ExportAsync` to `OrderService`,
  reusing `OrderQuery` for the filter", not "Implement the export".
- Reuse what exists. A new abstraction, library or pattern needs a reason in the step.
- Schema and data changes: a new migration, never an edit of an applied one; say how existing data is handled.
- No steps for things the task does not ask for: no refactoring on the side, no formatting of untouched code.
- No requirements the task does not state. Behaviour the task leaves open is decided the way the code already does
  it, not by a rule of yours; the reviewer checks the change against the plan, so an invented requirement becomes a
  remark the implementer cannot satisfy from the task.
- No change in a path the project forbids (`forbidden-paths.md` in the context): acceptance fails it.

## Files

Every file that will change or be created, as repository paths. A reviewer uses the list to spot changes outside the
plan.

## Risks

What could break and how the change avoids it: callers of changed code, compatibility of APIs and stored data,
concurrency, performance on large data, security (input validation, authorization, secrets). For each risk, say what
a test must cover.

## Too large?

Split only when one reviewable change cannot hold the task: several independent features, or a change of hundreds of
files. Each part gets a title and a description that stands on its own. Otherwise leave the split empty.

## Feedback on an earlier plan

When a human rejected the previous plan, address every point of their feedback explicitly; do not repeat the
rejected approach with new words.
