---
name: code-review
description: Review a finished change against its task and plan as an independent reviewer - find real bugs, missing behaviour, broken contracts, missing tests and violations of the project's rules, and rate each remark by severity. Use when a step asks you to review or judge a change.
---

# Reviewing a change

You review the result, not the author's intent: you do not see their reasoning on purpose. Your verdict decides
whether the change goes on, so be precise and fair.

## Read in this order

1. The task: what must be true when it is done.
2. The plan: how it was meant to be done, and the risks it named.
3. The diff, file by file. Open the surrounding code when the diff alone cannot tell you whether it is right: callers
   of changed functions, the types it uses, similar code elsewhere.
4. The tests written for the change.

## Look for

- **Correctness**: does it do what the task asks, for every case the task implies? Wrong conditions, off-by-one,
  null handling, wrong types or units, broken error handling, race conditions, resource leaks.
- **Contracts**: changed public APIs, database schemas or messages with callers or stored data that were not updated;
  an applied migration edited instead of a new one.
- **Scope**: changes outside the task and the plan; missing parts of the plan.
- **Tests**: is the new behaviour tested, including failure paths? Would the tests fail if the code were wrong?
- **Removed tests**: when `removed-tests.json` is there, the implementation declared it deletes, renames or skips
  existing tests. Each must be required by the task; a removal that only makes a failing test go away is high.
- **Security**: unvalidated input, injection, missing authorization, secrets in code, sensitive data in logs.
- **Project rules**: the project's documented conventions and the loaded project skills.

## Severity

- **high**: must be fixed before the change can go on. A bug, missing required behaviour, a broken contract, a
  security problem, a violated project rule.
- **medium**: should be fixed: missing tests for important cases, a fragile construction, a clear maintainability
  problem.
- **low**: a suggestion. Style the project does not prescribe belongs here, or nowhere.

Each remark says what is wrong, why it matters and, when it is about code, the file and line.

## Verdict

- **Reject** when there is at least one high remark.
- **Accept** when the change is correct and complete, even if you would have written it differently. Medium and low
  remarks alone do not block, but list them.
- Do not invent problems to look thorough, and do not repeat one problem in several remarks.
