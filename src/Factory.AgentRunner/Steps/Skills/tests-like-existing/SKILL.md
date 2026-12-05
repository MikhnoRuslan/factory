---
name: tests-like-existing
description: Write tests for a change in the style of the project's existing tests - same framework, naming, fixtures, assertion style and layout, no new test libraries - covering the behaviour, edge cases and failure paths of the new code. Use when a step asks you to write tests for a change.
---

# Tests like the existing ones

Your tests join a suite the team already maintains. They must read like the tests next to them, and they must catch
real mistakes in the change.

## Learn the project's way first

The factory puts examples of the project's tests near the changed code in `test-examples/` of the context folder.
Read them, and open more tests in the same test project if you need to. Take from them:

- **Framework and runner**: the same test framework, assertion library and mocking library. Never add a new test
  library or package.
- **Place**: the test project or folder and file layout the examples use; mirror the production code's path the way
  they do.
- **Naming**: of files, classes and test methods (sentence-style, `Method_State_Result`, `describe`/`it`, ...).
- **Fixtures and helpers**: builders, factories, shared fixtures, test containers, fake clocks. Reuse them instead of
  writing new ones.
- **Assertion style**: one behaviour per test or several, exact values or matchers, how errors are asserted.
- **Kind of test**: if the neighbours are integration tests against a real database or HTTP pipeline, write that kind;
  if they are unit tests with fakes, write those.

If a project skill about tests is loaded, it wins over the examples.

## What to cover

- The behaviour the task asks for, through the public surface of the code (API, service, component), not its
  private details.
- Edge cases of the new code: empty and single-element input, boundaries, nulls, duplicates, large values, time zones
  and culture when relevant.
- Failure paths: invalid input, missing data, permission denied, a dependency that fails.
- The regressions the plan lists as risks.

Leave out what the plan excludes (a plan that says null input is out of scope gets no null test) and what the
implementer removed to fix a reviewer's remark: a test outside the plan is a remark of the next review.

## Rules

- Do not change production code, except to make it testable without changing its behaviour (and say so).
- Tests are deterministic: no real network, no sleeps, no dependence on the current time or on test order.
- Assert the exact outcome. A test that passes when the code is wrong is worse than no test.
- Run the new tests and make sure they pass; run the surrounding test class or file too.
- List every test you added.
