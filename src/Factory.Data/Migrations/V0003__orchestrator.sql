-- Orchestrator (T-005).

-- Why a task stopped, as a code the UI renders; stop_reason keeps the message for logs.
-- chosen_round: the critic round a human took after a STOP; acceptance and publish work on its commit.
ALTER TABLE tasks
    ADD COLUMN stop_code text CHECK (stop_code IN
        ('critic_rejected', 'judge_undecided', 'fixes_exhausted', 'custom_step_failed', 'step_failed')),
    ADD COLUMN chosen_round int CHECK (chosen_round > 0);

-- How the orchestrator handled a human action: applied, or rejected because the task was no longer in a state that
-- allows it (the API checks first, but the task can move on in between).
ALTER TABLE human_actions
    ADD COLUMN result text CHECK (result IN ('applied', 'rejected')),
    ADD COLUMN error  text;

-- Nothing consumed actions before the orchestrator; should a row exist, its outcome is unknown, not a rejection.
UPDATE human_actions SET result = 'applied' WHERE consumed_at IS NOT NULL;

ALTER TABLE human_actions
    ADD CONSTRAINT human_actions_result_check_consumed CHECK ((consumed_at IS NULL) = (result IS NULL)),
    ADD CONSTRAINT human_actions_error_check_result CHECK ((result = 'rejected') = (error IS NOT NULL));

-- Pending actions in order, per task.
CREATE INDEX human_actions_pending_task ON human_actions (task_id, id) WHERE consumed_at IS NULL;
