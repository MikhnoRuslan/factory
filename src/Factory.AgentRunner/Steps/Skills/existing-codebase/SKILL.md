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
when it is right. Do not start over: change what the remarks are about.

- **Stay within the round's bounds.** `review.json` has a `scope`: the files the remarks name. Change those files and
  their tests, nothing else. What earlier rounds made and the reviewer accepted is not rewritten; a change outside the
  bounds becomes a remark of the next round.
- **Fix the class, not the instance.** When a remark names a kind of mistake, find and fix every place it occurs in
  the change, not only the line quoted.
- **Answer every remark** in `remark_replies` by its id: `fixed` with what you did, or `disputed` with the reason the
  code is right as it is, checkable in the code. The reviewer reads only these answers, not your `notes`; a disputed
  remark is checked against your reason, so make it concrete.
- When a remark asks for something the task does not require or contradicts the task, dispute it: the task wins.

## A human's hint

When `hint.md` is there, a human restarted the work with it. It wins over the plan where they differ.
