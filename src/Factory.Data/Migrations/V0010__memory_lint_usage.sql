-- Project memory lint (T-032): the lint model's tokens belong to a project, not to a task.
ALTER TABLE token_usage ALTER COLUMN task_id DROP NOT NULL;
