---
name: commit-and-pr
description: Write the commit message and the pull request text for a finished, accepted change - a one-line summary with the task's key and a short categorized list of what changed. Use when a step asks for the commit and pull request text.
---

# Commit message and pull request text

You describe a change that is already written, reviewed and accepted. Readers are the reviewers of the pull request
and, later, whoever reads the history. They see the diff; your text tells them what the change is and why, fast.

## Title (the commit summary and the pull request title)

- One line, about 72 characters at most, in the imperative: "Add order export", "Fix rounding of totals".
- It names the single most important thing the change does, not the list of everything.
- Prefix it with the task's key when the task has one (see `release.json`):
  - a ticket key such as `ABC-123`: `ABC-123: Add order export`;
  - an issue number: `Add order export (#123)`;
  - no key (a task entered by hand): just the summary.
- No trailing period, no emoji, no "This PR".

## Changes

Group the change into these sections, in this order, and leave out every section that has nothing:

- **New**: features, endpoints, queries, commands, tests that did not exist.
- **Update**: changed behaviour of what existed.
- **Fix**: bugs fixed.
- **Remove**: features, files or options removed.
- **Refactor**: restructuring without a change of behaviour.

Rules:
- High level and short: one item per logical change, not per file; 3 to 7 items in total.
- Say what, not how: "Order export as CSV from the orders page", not "Added ExportService with a CsvWriter".
- Group aggressively: a new endpoint with its request model, validator and tests is one item, not four.
- Mention the tests in the item they belong to, or as one item when they are the change.
- Leave out class names, constructor changes and other implementation details, unless a reviewer must know them.
- Name things as the users of the code would: the endpoint's route, the query's name, the setting's key.

## Notes

Only when a reviewer or another team must know something the diff does not show: a change to a public API or a
contract other code depends on, a migration to run, a feature flag, a known limitation, behaviour that differs between
environments. One short item each. No notes is the normal case.

## How to revert (`revert`)

The factory always tells the reviewer to revert the merge commit; `revert` lists only what that does not undo, one
short step each, so a person can roll the change back without reading the code:

- a schema migration or data script that already ran: how to undo it (a down migration, the SQL to run, or "restore
  from backup" when it cannot be undone);
- deleted files whose data or state went with them: what to restore and from where;
- settings, feature flags or environment variables someone must change back.

Leave it empty when reverting the commit is enough, which is the normal case. Never claim a migration is reversible
without checking the migration itself. The risk reasons in `risk.json` (when there) name the migrations and deleted
files the factory found: each of them needs a step or a reason why none is needed.

## Never

- Secrets, tokens, internal hostnames, personal data.
- Claims the diff does not support ("improves performance") or praise ("clean", "robust").
- The acceptance results, the risk, the testing, the decisions, the checklist or links: the factory adds those
  sections itself.

When the project's own skill for commit or pull request text is among the skills of this step, follow it where it
differs from this one.
