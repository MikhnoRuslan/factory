-- A person pauses an eval run and resumes it later (T-027): no case starts while paused, the task of the case going on
-- is paused too, and the run goes on from where it was. A paused run is still the one run at a time: it holds the
-- place of a new one until it is resumed or stopped.

ALTER TABLE eval_runs DROP CONSTRAINT eval_runs_status_check;
ALTER TABLE eval_runs ADD CONSTRAINT eval_runs_status_check CHECK (status IN ('running', 'paused', 'done', 'failed', 'cancelled'));

DROP INDEX eval_runs_one_running;
CREATE UNIQUE INDEX eval_runs_one_going ON eval_runs ((true)) WHERE status IN ('running', 'paused');

-- When the run was paused; on resume the pause is added to the cases whose task had not ended: their time limit and
-- their minutes leave out the time the run stood paused (a task waiting for the simulator is never paused itself).
ALTER TABLE eval_runs ADD COLUMN paused_at timestamptz;
ALTER TABLE eval_case_results ADD COLUMN paused_seconds int NOT NULL DEFAULT 0 CHECK (paused_seconds >= 0);
