-- Factory DB, initial schema (T-002, ADR-0001, ADR-0003).
-- Statuses and kinds are text with CHECK constraints rather than PostgreSQL enums: adding or removing a value is a
-- plain constraint swap in a later migration. Timestamps are timestamptz; ids are identity bigints.

-- ---------- projects and profiles ----------

CREATE TABLE projects (
    id              bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name            text        NOT NULL,
    color           text        NOT NULL,
    scm             text        NOT NULL CHECK (scm IN ('github', 'bitbucket')),
    repo_url        text        NOT NULL,
    default_branch  text        NOT NULL,
    created_at      timestamptz NOT NULL DEFAULT now(),
    updated_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT projects_name_key UNIQUE (name),
    CONSTRAINT projects_repo_url_key UNIQUE (repo_url)
);

-- Every saved profile is a new version; the current profile is the highest version (ADR-0009).
-- Merge policy, parallelism, steps, gates and thresholds all live in the profile document.
CREATE TABLE project_profiles (
    id           bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    project_id   bigint      NOT NULL REFERENCES projects (id),
    version      int         NOT NULL CHECK (version > 0),
    source       text        NOT NULL CHECK (source IN ('default', 'repo', 'ui')),
    -- Commit of .factory/ the profile was imported from (source = 'repo').
    repo_commit  text,
    profile      jsonb       NOT NULL,
    created_at   timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT project_profiles_version_key UNIQUE (project_id, version)
);

-- ---------- tasks ----------

CREATE TABLE tasks (
    id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    project_id       bigint      NOT NULL REFERENCES projects (id),
    source           text        NOT NULL CHECK (source IN ('manual', 'jira', 'github')),
    -- Ticket key or issue reference for jira/github tasks; a repeated webhook must not create a second task.
    external_ref     text,
    title            text        NOT NULL,
    description      text        NOT NULL,
    status           text        NOT NULL CHECK (status IN
                         ('queued', 'running', 'waiting_human', 'paused', 'done', 'stopped', 'cancelled')),
    -- Step to enqueue when the task is admitted to a project slot.
    next_step        text,
    waiting_kind     text        CHECK (waiting_kind IN ('answers', 'plan_approval', 'stop', 'pr_review')),
    -- What the human is asked: questions, plan, decision context (shape of WaitingInfo in the API contract).
    waiting          jsonb,
    waiting_since    timestamptz,
    pause_requested  boolean     NOT NULL DEFAULT false,
    critic_round     int         NOT NULL DEFAULT 0 CHECK (critic_round >= 0),
    fix_count        int         NOT NULL DEFAULT 0 CHECK (fix_count >= 0),
    in_fix           boolean     NOT NULL DEFAULT false,
    -- Profile version the task runs with; fixed at admission so a profile edit does not change a running task.
    profile_version  int,
    branch           text,
    base_commit      text,
    outcome          text        CHECK (outcome IN ('merged', 'pr_open', 'branch_ready', 'stopped', 'cancelled')),
    stop_reason      text,
    pr_url           text,
    created_at       timestamptz NOT NULL DEFAULT now(),
    updated_at       timestamptz NOT NULL DEFAULT now(),
    finished_at      timestamptz,
    CONSTRAINT tasks_waiting_kind_check_status CHECK ((status = 'waiting_human') = (waiting_kind IS NOT NULL)),
    CONSTRAINT tasks_external_ref_check_source CHECK ((source = 'manual') = (external_ref IS NULL)),
    CONSTRAINT tasks_profile_fk FOREIGN KEY (project_id, profile_version)
        REFERENCES project_profiles (project_id, version)
);

CREATE UNIQUE INDEX tasks_external_ref_key ON tasks (project_id, source, external_ref) WHERE external_ref IS NOT NULL;
-- Admission (queued tasks per project, oldest first) and the project screen.
CREATE INDEX tasks_project_status ON tasks (project_id, status, id);
-- Dashboard and task lists: newest first.
CREATE INDEX tasks_created ON tasks (created_at DESC, id DESC);
-- Inbox: tasks waiting for a human.
CREATE INDEX tasks_waiting ON tasks (waiting_since) WHERE status = 'waiting_human';

-- ---------- step queue ----------

-- One logical step of a task. Doubles as the work queue: workers claim queued rows with FOR UPDATE SKIP LOCKED and
-- hold a lease while running (ADR-0001, PoC-3).
CREATE TABLE step_runs (
    id            bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    task_id       bigint      NOT NULL REFERENCES tasks (id),
    kind          text        NOT NULL CHECK (kind IN
                      ('refinement', 'planning', 'plan_approval', 'implement', 'write_tests', 'critic', 'judge',
                       'acceptance', 'publish', 'custom')),
    -- Display name; for custom steps the name from the profile.
    name          text        NOT NULL,
    executor      text        NOT NULL CHECK (executor IN ('claude', 'codex', 'tool', 'human', 'orchestrator')),
    model         text,
    effort        text        CHECK (effort IN ('low', 'medium', 'high', 'xhigh')),
    status        text        NOT NULL CHECK (status IN
                      ('queued', 'running', 'succeeded', 'failed', 'skipped', 'cancelled')),
    round         int,
    fix           int,
    attempt       int         NOT NULL DEFAULT 0 CHECK (attempt >= 0),
    lease_owner   text,
    lease_until   timestamptz,
    -- Commit the worktree is reset to before a retry of this step.
    start_commit  text,
    verdict       text,
    -- Step result JSON validated against the step schema (ADR-0007).
    result        jsonb,
    error         text,
    created_at    timestamptz NOT NULL DEFAULT now(),
    started_at    timestamptz,
    finished_at   timestamptz,
    -- A running step holds a lease; finishing or requeueing a step clears both lease fields in the same update.
    CONSTRAINT step_runs_lease_check CHECK (
        (status = 'running' AND lease_owner IS NOT NULL AND lease_until IS NOT NULL)
        OR (status <> 'running' AND lease_owner IS NULL AND lease_until IS NULL)),
    -- Target of composite foreign keys: a row that names a task and a step must name a step of that task.
    CONSTRAINT step_runs_task_key UNIQUE (task_id, id)
);

-- Claiming: the oldest queued step; reclaiming: running steps whose lease expired.
CREATE INDEX step_runs_claim ON step_runs (status, id);
CREATE INDEX step_runs_lease ON step_runs (lease_until) WHERE status = 'running';
CREATE INDEX step_runs_task ON step_runs (task_id, id);

-- Every physical execution of a step run, including the ones that died mid-way (finished_at stays null).
CREATE TABLE step_executions (
    id                bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    step_run_id       bigint      NOT NULL REFERENCES step_runs (id),
    attempt           int         NOT NULL CHECK (attempt > 0),
    worker            text        NOT NULL,
    cli_version       text,
    agent_session_id  text,
    -- Raw CLI stream (stream-json / jsonl, gzip) on disk, relative to the factory data folder; see agent_logs.
    raw_log_path      text,
    exit_code         int,
    outcome           text        CHECK (outcome IN ('committed', 'lost_lease', 'failed', 'timeout', 'cancelled')),
    started_at        timestamptz NOT NULL DEFAULT now(),
    heartbeat_at      timestamptz,
    finished_at       timestamptz,
    CONSTRAINT step_executions_attempt_key UNIQUE (step_run_id, attempt),
    CONSTRAINT step_executions_step_run_key UNIQUE (step_run_id, id)
);

-- Append-only journal of task transitions and human actions. Writers hold the task row lock, so ids follow commit
-- order within a task.
CREATE TABLE task_events (
    id           bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    task_id      bigint      NOT NULL REFERENCES tasks (id),
    at           timestamptz NOT NULL DEFAULT now(),
    kind         text        NOT NULL,
    actor        text        NOT NULL CHECK (actor IN ('orchestrator', 'worker', 'human', 'system')),
    step_run_id  bigint,
    detail       jsonb,
    CONSTRAINT task_events_step_run_fk FOREIGN KEY (task_id, step_run_id) REFERENCES step_runs (task_id, id)
);

CREATE INDEX task_events_task ON task_events (task_id, id);

-- ---------- agent output ----------

-- Log lines the UI shows: one row per tool call, message, result or error, condensed from the CLI stream.
-- The full raw stream is a file referenced from step_executions.raw_log_path, so this table stays small.
CREATE TABLE agent_logs (
    id                 bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    task_id            bigint      NOT NULL REFERENCES tasks (id),
    step_run_id        bigint      NOT NULL,
    step_execution_id  bigint      NOT NULL,
    at                 timestamptz NOT NULL DEFAULT now(),
    kind               text        NOT NULL CHECK (kind IN ('tool', 'message', 'result', 'error')),
    text               text        NOT NULL,
    CONSTRAINT agent_logs_step_run_fk FOREIGN KEY (task_id, step_run_id) REFERENCES step_runs (task_id, id),
    CONSTRAINT agent_logs_execution_fk FOREIGN KEY (step_run_id, step_execution_id)
        REFERENCES step_executions (step_run_id, id)
);

CREATE INDEX agent_logs_task ON agent_logs (task_id, id);
CREATE INDEX agent_logs_step_run ON agent_logs (step_run_id, id);

-- Token counters per execution, as the CLI reports them (PoC-1: all four counters matter for limits).
CREATE TABLE token_usage (
    id                  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    step_execution_id   bigint        NOT NULL REFERENCES step_executions (id),
    task_id             bigint        NOT NULL REFERENCES tasks (id),
    project_id          bigint        NOT NULL REFERENCES projects (id),
    provider            text          NOT NULL CHECK (provider IN ('claude', 'codex')),
    model               text          NOT NULL,
    input_tokens        bigint        NOT NULL DEFAULT 0 CHECK (input_tokens >= 0),
    cache_read_tokens   bigint        NOT NULL DEFAULT 0 CHECK (cache_read_tokens >= 0),
    cache_write_tokens  bigint        NOT NULL DEFAULT 0 CHECK (cache_write_tokens >= 0),
    output_tokens       bigint        NOT NULL DEFAULT 0 CHECK (output_tokens >= 0),
    -- Equivalent API price the CLI reports; nothing is charged on a subscription.
    cost_usd            numeric(12,6),
    at                  timestamptz   NOT NULL DEFAULT now()
);

CREATE INDEX token_usage_task ON token_usage (task_id);
-- Daily statistics per provider.
CREATE INDEX token_usage_at ON token_usage (at, provider);

-- Subscription limit readings (Claude reports 5-hour and 7-day windows; Codex reports nothing, PoC-1).
CREATE TABLE rate_limit_snapshots (
    id            bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    provider      text          NOT NULL CHECK (provider IN ('claude', 'codex')),
    limit_window  text          NOT NULL CHECK (limit_window IN ('five_hour', 'seven_day')),
    used_percent  numeric(5,2)  NOT NULL CHECK (used_percent >= 0),
    status        text          NOT NULL CHECK (status IN ('allowed', 'near_limit', 'blocked')),
    resets_at     timestamptz,
    at            timestamptz   NOT NULL DEFAULT now()
);

CREATE INDEX rate_limit_snapshots_latest ON rate_limit_snapshots (provider, limit_window, at DESC);

-- ---------- acceptance and humans ----------

-- One report per acceptance run of a task; iteration 0 is the first run, then one per fix (ADR-0011).
CREATE TABLE acceptance_reports (
    id                 bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    task_id            bigint        NOT NULL REFERENCES tasks (id),
    step_run_id        bigint        NOT NULL,
    iteration          int           NOT NULL CHECK (iteration >= 0),
    commit_sha         text          NOT NULL,
    passed             boolean       NOT NULL,
    new_line_coverage  numeric(5,2),
    mutation_score     numeric(5,2),
    -- Gates with status, duration and detail, escaped mutants, baseline comparison.
    report             jsonb         NOT NULL,
    created_at         timestamptz   NOT NULL DEFAULT now(),
    CONSTRAINT acceptance_reports_iteration_key UNIQUE (task_id, iteration),
    CONSTRAINT acceptance_reports_step_run_fk FOREIGN KEY (task_id, step_run_id) REFERENCES step_runs (task_id, id)
);

-- What a human did to a task. The orchestrator consumes each action once, in the same transaction as the transition.
CREATE TABLE human_actions (
    id           bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    task_id      bigint      NOT NULL REFERENCES tasks (id),
    kind         text        NOT NULL CHECK (kind IN
                     ('answer_questions', 'approve_plan', 'request_plan_changes', 'resolve_stop',
                      'pause', 'resume', 'cancel')),
    payload      jsonb,
    -- Who acted: 'local' in local mode, the user's directory id on a server (ADR-0017).
    actor        text        NOT NULL,
    at           timestamptz NOT NULL DEFAULT now(),
    consumed_at  timestamptz
);

CREATE INDEX human_actions_task ON human_actions (task_id, id);
CREATE INDEX human_actions_pending ON human_actions (id) WHERE consumed_at IS NULL;
