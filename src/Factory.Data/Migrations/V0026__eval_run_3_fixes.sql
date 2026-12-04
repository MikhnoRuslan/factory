-- Fixes after eval run 3 (T-037).

-- Refinement may refuse a task (contradictory, against the project's rules, forbidden paths), and Implement may say
-- during a fix that a human must decide: both stop the task for a human with their own code.
ALTER TABLE tasks DROP CONSTRAINT tasks_stop_code_check;
ALTER TABLE tasks ADD CONSTRAINT tasks_stop_code_check CHECK (stop_code IN
    ('critic_rejected', 'judge_undecided', 'fixes_exhausted', 'custom_step_failed', 'step_failed', 'branch_conflict',
     'task_blocked', 'needs_human'));

-- The eval harness marks the case it drives as alive every few seconds. A gap in the marks is time the factory was
-- down: on its return the gap is added to paused_seconds, like a pause, so it does not count as the case's time.
ALTER TABLE eval_case_results ADD COLUMN alive_at timestamptz;
