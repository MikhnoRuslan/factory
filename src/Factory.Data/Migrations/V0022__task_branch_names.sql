-- Branch names by ticket (T-047). A manual task may ask for a branch name of its own; the name the task gets is chosen
-- with its base commit (a taken name gets a suffix) and kept in branch. One branch belongs to one task of a project.
ALTER TABLE tasks
    ADD COLUMN branch_request text,
    ADD COLUMN pushed_commit  text;

CREATE UNIQUE INDEX tasks_branch_key ON tasks (project_id, branch) WHERE branch IS NOT NULL;

-- A push the remote refused because someone else moved the branch stops the task for a human.
ALTER TABLE tasks DROP CONSTRAINT tasks_stop_code_check;
ALTER TABLE tasks ADD CONSTRAINT tasks_stop_code_check CHECK (stop_code IN
    ('critic_rejected', 'judge_undecided', 'fixes_exhausted', 'custom_step_failed', 'step_failed', 'branch_conflict'));
