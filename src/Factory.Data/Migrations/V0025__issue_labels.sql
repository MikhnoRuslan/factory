-- Issue labels (T-012, T-013, clarified 2026-12-04): Jira issues and GitHub Issues carry the same labels, and the factory
-- writes nothing else into an issue: questions, plans and STOPs are answered in its Inbox, people learn of them by mail.
-- The record of what an issue shows now serves both trackers, without the comment it used to point at.
ALTER TABLE jira_issues RENAME TO issue_labels;
ALTER TABLE issue_labels RENAME CONSTRAINT jira_issues_pkey TO issue_labels_pkey;
ALTER TABLE issue_labels RENAME CONSTRAINT jira_issues_task_id_fkey TO issue_labels_task_id_fkey;
ALTER TABLE issue_labels DROP COLUMN comment_id;

-- The state is now just which label the issue shows, without the run or the time of a comment.
UPDATE issue_labels SET state = CASE split_part(state, ':', 1)
    WHEN 'plan' THEN 'question'
    WHEN 'ended' THEN 'failed'
    ELSE split_part(state, ':', 1)
END;

-- A GitHub issue whose task failed or was cancelled may be handed to the factory again too: the factory takes the
-- trigger label off, so adding it once more is a person's decision, not a loop.
DROP INDEX tasks_external_ref_key;
CREATE UNIQUE INDEX tasks_external_ref_key ON tasks (project_id, source, external_ref)
    WHERE external_ref IS NOT NULL AND status NOT IN ('stopped', 'cancelled');
