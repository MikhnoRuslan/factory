-- A person stops an eval run that spends limits for nothing (T-027): no further case starts and the task of the case
-- going on is cancelled. A cancelled run, like a failed one, is never a baseline.

ALTER TABLE eval_runs DROP CONSTRAINT eval_runs_status_check;
ALTER TABLE eval_runs ADD CONSTRAINT eval_runs_status_check CHECK (status IN ('running', 'done', 'failed', 'cancelled'));
