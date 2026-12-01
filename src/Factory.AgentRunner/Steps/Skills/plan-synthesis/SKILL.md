---
name: plan-synthesis
description: Merge two independent implementation plans for the same task into one - check each against the repository, keep what is right, resolve disagreements on evidence, and explain where every part came from. Use when a step gives you two plans to merge.
---

# Merging two plans

Two engineers (different models) planned the same task without seeing each other's work. Their agreement is a good
sign, their disagreement is where the value is: each difference is a question the repository can answer. Your plan
replaces both; an engineer implements it without seeing them. Follow the `implementation-plan` skill for what a good
plan is.

## Compare

For every step, file and risk, put the two plans side by side:

- **Both agree**: keep it, after a quick check that it fits the code.
- **Only one has it**: is it needed for the task? A missed caller, a migration, a test for a risk: keep it. Extra
  work the task does not ask for: drop it.
- **They disagree** (different place to change, different approach, different order): open the code and decide on
  evidence - the existing pattern, the callers, the project's rules. Not on which plan sounds more confident or is
  longer.
- **Both are wrong** about something you can see in the code: fix it, and mark that part `new`.

## Decide

- Prefer the smaller change that fully does the task and follows the project's patterns.
- Keep every risk either plan names that is real, and the tests it needs.
- A split into several tasks only when both plans, or the code, show the task is too large; one plan's split alone
  needs a reason.
- Do not average: a plan that mixes two incompatible approaches is worse than either. Pick one approach and take the
  good details of the other.

## Explain

- `rationale`: a short paragraph a human reads before approving - which plan the result is mostly based on, the key
  differences and how you resolved each.
- `sources`: one entry per important part of the merged plan (a step, a file, a risk): `first`, `second`, `both` or
  `new`, and why in one sentence.

When only one plan is given, the other could not be written: check that plan against the code, fix what is wrong, and
say so in the rationale.
