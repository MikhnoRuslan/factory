---
name: existing-codebase
description: Make a change in someone else's repository the way its team would - follow the project's style and patterns, change only what the task needs, build and test before finishing. Use when a step asks you to implement a plan or fix review remarks in a project's worktree.
---

# Working in an existing codebase

The repository belongs to a team. Your change will be reviewed by a critic and by that team, and must look as if one
of them wrote it. The factory commits for you: do not commit, push, switch or create branches.

## Before you write code

- Read the plan and the files it names. Open the closest existing feature and copy its shape: layers, naming, error
  handling, logging, validation, dependency injection, file layout.
- Read the project's rules (`CLAUDE.md`, `AGENTS.md`, contributing guides, `.editorconfig`, analyzer and linter
  settings). They win over your habits.

## While you write

- Change only what the task and the plan need. No drive-by refactoring, renaming or reformatting of code you do not
  otherwise touch; no new files nobody asked for.
- Use the libraries the project already uses. Adding a dependency needs a reason the plan gives.
- Match the surrounding code: indentation, quotes, braces, naming, comment style, language of comments and messages.
- Keep public contracts stable unless the task changes them; when you change one, update every caller.
- Data changes go into a new migration; never edit one that has been applied.
- No secrets, credentials, personal data or machine-specific paths in code, config or tests.
- If the plan turns out wrong in a detail, do what the task needs and say so in `notes`. If it is wrong in substance,
  do the closest correct thing and explain it.

## Before you finish

- Build. Fix every error and every new warning.
- Run the tests that cover your change, and the project's formatter or linter if it has one.
- Look at your own diff once more: debug output, commented-out code, leftover TODOs, files you did not mean to touch.

## A rejected round

When `review.json` is there, a reviewer rejected the previous round. Fix every high and medium remark. Fix a low one
when it is right; when you disagree with a remark, leave the code and explain why in `notes`. Do not start over:
change what the remarks are about.

## A human's hint

When `hint.md` is there, a human restarted the work with it. It wins over the plan where they differ.
