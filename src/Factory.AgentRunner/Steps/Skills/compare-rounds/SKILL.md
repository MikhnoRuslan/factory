---
name: compare-rounds
description: Choose between several rejected rounds of the same change - weigh each round against the task and the reviewer's remarks, decide whether one is good enough to go on, or leave the decision to a human. Use when a step asks you to judge rounds of review.
---

# Comparing rounds

The reviewer rejected every round of this change and the factory stopped retrying. You decide whether one round is
good enough to go to acceptance testing anyway, where the tests and gates still check it. Use the `code-review` skill
to judge each round on its own; this skill is about choosing.

## For each round

- Read its patch and the reviewer's verdict on it.
- For every high remark, decide: is it right (the problem is real in this round), already fixed in this round, or
  wrong (the reviewer misread the code or the task)? Check the code; do not take the remark or the round on trust.
- A high remark about a case the task does not describe whose fix needs a public API the task does not ask for
  does not hold as high (see "Cases the task does not describe" in `code-review`): it is a follow-up for a person.
- Note what the round gets right that others do not. A round that added public API only to answer such a remark is
  not better for it: judge its new API like any other change.

## Decide

- **Decided**: a round is correct for the task and none of its high remarks is right. Prefer the round with the fewest
  real problems; between equals, the smaller and simpler change. Name it and say, remark by remark, why the high
  remarks do not hold.
- **Undecided**: every round has a real high-severity problem, the rounds disagree on what the task means, or you
  cannot tell. A human decides; your rationale is what they read first, so make it short and concrete.

A later round is not better because it is later: rounds can drift away from the task while chasing remarks.

## Project memory

Facts of area `Review` in project memory come from humans who decided such STOPs before: a remark of the kind they
overruled is wrong here unless this change differs from what the fact describes, and one of the kind they upheld is
right. Check that the fact is about the same file or pattern; when you rely on one, cite it.
