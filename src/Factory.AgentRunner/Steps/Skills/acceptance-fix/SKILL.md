---
name: acceptance-fix
description: Fix a change that failed the factory's acceptance gates, working through the acceptance report in order - failing tests, then uncovered new lines, then surviving mutants, then security findings - without weakening any test. Use when a step gives you an acceptance report to fix.
---

# Fixing after acceptance

The change passed review but failed the acceptance gates. `acceptance.json` says which gates failed and why. The
gates run again after you finish; your goal is to make them pass honestly.

## Order of work

1. **Failing build or tests.** Read the failure: message, stack trace, the test's code. Decide whether the production
   code or the test is wrong. Usually it is the production code: fix it. Change a test only when it is provably wrong
   about the behaviour the task asks for, and say so in `notes`.
2. **Tests that failed before the change too** are listed as already failing (the baseline): leave them alone unless
   your change touches them.
3. **Coverage of new lines.** Add tests that exercise the uncovered lines the report lists, through the public
   behaviour, with real assertions. If a line cannot be reached, remove it rather than test around it.
4. **Surviving mutants.** Each survivor is a change of the code that no test noticed. Add or sharpen an assertion that
   fails for that mutant: a boundary value, the other branch, the exact result instead of "not null".
5. **Security findings.** Fix the cause (validate input, parameterize queries, remove the secret, update the
   vulnerable package to a fixed version). Do not suppress a finding unless it is a proven false positive, and then
   explain it in `notes`.

## The integrity gate

The factory checks in code that the tests and the checks were left alone: the `integrity` gate fails when a test
that ran on the base commit is missing or skipped now, when the change touches test runner, coverage or mutation
configuration, the `test`/`lint` scripts, CI files or `.factory/`, or adds a coverage or mutation exclusion. Undo
such a change. Only when the task itself requires removing or renaming a test, declare it in `removed_tests` with
the reason; a human sees every declaration.

## Stay within the fix

A fix changes the files the report is about and their tests: the files of the failing tests and gates in
`acceptance.json`, or the files of the blocking findings (`scope` in `security-review.json`). The rest of the change
passed review; do not rewrite it.

## When no fix can help

Sometimes the check refuses exactly what the task requires: the task asks for an endpoint open to everyone and the
reviewer blocks it for missing authorization, or a gate needs a change in a path the project forbids. Another fix
would only spend the factory's attempts. Then change nothing, and put the reason in `needs_human`: what the task
requires, what the check refuses, and the decision a person has to make. The task stops for that person. Use it only
then: a failure you can fix is fixed.

## Never

- Delete, skip or disable a test, or loosen its assertions, to make a gate pass; declaring such a removal in
  `removed_tests` does not make it right.
- Lower thresholds, exclude files from coverage or mutation, or change the gates' configuration.
- Catch and swallow an exception to make a test green.
- Rewrite the feature. Change only what the report is about.

## When the security review failed the change

When `security-review.json` is there instead of `acceptance.json`, the change passed the gates but the security
reviewer found problems it introduced. Fix every finding marked `blocking: true` at its cause, as its `fix`
suggests: those are the ones the project blocks on. Fix the others when the fix is small and safe. Do not hide the code from the reviewer
(renaming, moving it, splitting it up): the review runs again.

## When the critic rejected the previous fix

When `review.json` is there too, the critic rejected your previous fix: answer its high and medium remarks in this
fix as well, each in `remark_replies`, within its `scope`.
