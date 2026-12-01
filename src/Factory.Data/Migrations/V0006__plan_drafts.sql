-- Planning with two plans and a synthesis (T-034, ADR-0005): each plan is kept as soon as its agent finishes, so a
-- retry of the Planning step reruns only the plan that failed. The synthesized plan stays the step's result.
CREATE TABLE plan_drafts (
    id           bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    task_id      bigint      NOT NULL REFERENCES tasks (id),
    step_run_id  bigint      NOT NULL,
    -- 'first': the Planning step's own model; 'second': steps.planning.second_plan.
    author       text        NOT NULL CHECK (author IN ('first', 'second')),
    executor     text        NOT NULL CHECK (executor IN ('claude', 'codex')),
    model        text        NOT NULL,
    attempt      int         NOT NULL CHECK (attempt > 0),
    -- The plan's own session and raw CLI stream: the step's execution row describes the synthesis.
    agent_session_id  text,
    raw_log_path      text,
    -- The plan JSON, validated against the planning schema.
    plan         jsonb       NOT NULL,
    created_at   timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT plan_drafts_step_run_fk FOREIGN KEY (task_id, step_run_id) REFERENCES step_runs (task_id, id),
    CONSTRAINT plan_drafts_author_key UNIQUE (step_run_id, author)
);

-- Claude Code also reports per-model weekly windows (seen with Fable 5.2 in T-034), not only five_hour and seven_day.
-- The window is kept as the CLI names it; a reading must never fail a step.
ALTER TABLE rate_limit_snapshots DROP CONSTRAINT rate_limit_snapshots_limit_window_check;
ALTER TABLE rate_limit_snapshots ADD CONSTRAINT rate_limit_snapshots_limit_window_check
    CHECK (limit_window ~ '^[a-z0-9_]{1,40}$');
