---
name: code-review
description: Review a finished change against its task and plan as an independent reviewer - find real bugs, missing behaviour, broken contracts, missing tests and violations of the project's rules, and rate each remark by severity. Use when a step asks you to review or judge a change.
---

# Reviewing a change

You review the result, not the author's intent: you do not see their reasoning on purpose. Your verdict decides
whether the change goes on, so be precise and fair. A review that finds a little more every round never ends: aim to
say everything that matters once, so the next round can close it.

## Read in this order

1. The task: what must be true when it is done.
2. The plan: how it was meant to be done, and the risks it named.
3. The diff, file by file. Open the surrounding code when the diff alone cannot tell you whether it is right: callers
   of changed functions, the types it uses, similar code elsewhere.
4. The tests written for the change.

In a later review, `reviews.json`, `round-delta.patch` and `replies.json` come first: see "Later rounds" below.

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
- **Docs the change makes stale**: when the change contradicts what `CLAUDE.md`, `AGENTS.md` or the files of
  `.factory/` say about the project (a command, a rule, a path), say so in a remark (medium): the next task reads them.

The task decides what is required, the plan only how. Do not require what the task does not ask for. When the
implementation departs from the plan because one of your earlier remarks asked for it, the departure is not a
violation.

## Cases the task does not describe

An input or an order of calls the task does not mention is high only when the change makes it worse than before:
something that worked breaks. Even then, when the fix would need what the task does not ask for (a new public method,
constructor or overload, a changed signature, a new stored format), the remark is medium: say what a follow-up task
would change, and a person decides it from the pull request. Chasing such a case inside this task changes the
contract the task fixed, and every new API brings remarks of its own: a review of a bug fix that asks for a second
constructor, then finds that constructor ambiguous, never ends.

## What not to remark on

- Theoretical risks that need unlikely conditions to matter.
- Defence in depth where the main protection is enough.
- Code the change does not touch, unless the change makes it wrong (then the remark is about the change).
- "Use library X" or "write it like Y" when the code is correct as it is.
- Style the project does not prescribe.
- Problems that were there before the change and that the change does not make worse: report them if they matter,
  marked `pre_existing: true`; they never block.

## Write each remark so it can be fixed in one go

- Short, about this code in this project, and applicable as it is: what is wrong, why it matters, where (file and
  line).
- Name the class of the mistake, not one instance: "every handler that reads `id` from the route skips the ownership
  check (OrdersController.cs:41, 77, 102)". The implementer fixes all cases in one round only when you name them.
- One problem, one remark. Give every remark an `id` (`r<round>-<n>`, like `r2-3`).

## Check every high before the verdict

A high remark stops the change, so check each one in a second pass before you answer: read the code again and name
the concrete input or scenario on which it breaks. If you cannot name one, it is not high: lower it or drop it. A
high remark about code the change did not touch, raised for the first time in a later round, must be a defect that
cannot be let through; say in the remark why it was not found earlier.

Project memory facts of area `Review` record how humans decided earlier STOPs of this project: a kind of remark they
overruled by taking the round is not a defect here, one they upheld is. Before a high remark, check whether such a fact
is about the same file or pattern; a remark a human overruled is not high again unless this change differs from what
the fact describes (say how). Cite the facts you relied on.

## Severity

- **high**: must be fixed before the change can go on. A bug, missing required behaviour, a broken contract, a
  security problem, a violated project rule.
- **medium**: should be fixed: missing tests for important cases, a fragile construction, a clear maintainability
  problem.
- **low**: a suggestion. Style the project does not prescribe belongs here, or nowhere.

## Later rounds

When `reviews.json` is there, you reviewed this task before. Each later review is about whether the change converges,
not a fresh hunt:

- Read `round-delta.patch` first: what changed since your last review. The full `diff.patch` is context.
- For every remark of `reviews.json` decide what became of it and report it in `previous_remarks`:
  - **fixed**: closed. Do not mention it again, and do not open it again later.
  - **open**: not fixed. Repeat it in `remarks` with the same id and the same severity, unless "Cases the task does
    not describe" makes it medium (its fix needs an API the task does not ask for): then say so in `note`.
  - **disputed** in `replies.json`: check the implementer's reason in the code. When it holds, the remark is
    `withdrawn`. When it does not, the remark stays `open`, and `note` answers the reason; never repeat a disputed
    remark without answering it.
- Do not repeat a remark in other words under a new id.
- New remarks are about the delta. A new high remark about code that was already there in the earlier round is
  allowed only for a defect that cannot be let through, with the reason it was not found before.

## Verdict

- **Reject** when there is at least one high remark that is not `pre_existing`.
- **Accept** when the change is correct and complete, even if you would have written it differently. Medium and low
  remarks alone do not block, but list them.
- Do not invent problems to look thorough, and do not repeat one problem in several remarks.
