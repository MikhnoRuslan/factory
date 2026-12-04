-- Jira intake (T-013). An issue whose task failed or was cancelled may be handed to the factory again: adding the
-- trigger label once more starts a new attempt, a new task with the same reference. Unfinished and done tasks stay
-- unique per issue, and GitHub issues keep one task each (their label stays on, a second task would loop).
DROP INDEX tasks_external_ref_key;
CREATE UNIQUE INDEX tasks_external_ref_key ON tasks (project_id, source, external_ref)
    WHERE external_ref IS NOT NULL AND (source <> 'jira' OR status NOT IN ('stopped', 'cancelled'));

-- What the issue of a Jira task last showed of it: the result label, the state its last comment was about, and the
-- task's updated_at then, so a pass looks only at tasks that changed since.
CREATE TABLE jira_issues (
    task_id          bigint      PRIMARY KEY REFERENCES tasks (id) ON DELETE CASCADE,
    -- The state shown, e.g. 'running', 'question:42' (the Refinement run asked), 'blocked', 'failed', 'done'.
    state            text        NOT NULL,
    -- The result label the factory left on the issue; null when it left none.
    label            text,
    -- The factory's comment about that state; replies after it are read when the trigger label comes back.
    comment_id       bigint,
    task_updated_at  timestamptz NOT NULL
);
