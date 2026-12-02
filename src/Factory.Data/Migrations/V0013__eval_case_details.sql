-- What the measurement of a case saw (T-027): the files that broke the case's scope, the tail of the output of the
-- project's own tests and of the hidden ones when they failed, the mutants the task's tests let through. A person reads
-- it on the Evals screen to see why a case failed without rerunning it.

ALTER TABLE eval_case_results ADD COLUMN details jsonb;
