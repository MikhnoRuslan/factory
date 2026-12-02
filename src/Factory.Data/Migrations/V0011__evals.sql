-- Eval runs (ADR-0016, T-027): the factory runs the dataset's cases as tasks of throw-away projects, against a local
-- git repository instead of GitHub, and records how each case ended.

CREATE TABLE eval_runs (
    id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    dataset_version  text        NOT NULL,
    status           text        NOT NULL DEFAULT 'running' CHECK (status IN ('running', 'done', 'failed')),
    -- What was measured: the factory's default models and gates at the start of the run, as text for the screen.
    config           text        NOT NULL,
    error            text,
    started_at       timestamptz NOT NULL DEFAULT now(),
    finished_at      timestamptz
);

-- At most one run at a time: runs spend the subscriptions' limits.
CREATE UNIQUE INDEX eval_runs_one_running ON eval_runs ((true)) WHERE status = 'running';

-- A local repository: the project's origin is a bare repository on this machine; publishing records a local PR.
ALTER TABLE projects DROP CONSTRAINT projects_scm_check;
ALTER TABLE projects ADD CONSTRAINT projects_scm_check CHECK (scm IN ('github', 'bitbucket', 'local'));

-- A project made for one case of an eval run: hidden from the screens, its memory starts empty and learns nothing.
ALTER TABLE projects ADD COLUMN eval_run_id bigint REFERENCES eval_runs (id);

CREATE TABLE eval_case_results (
    id                   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    run_id               bigint      NOT NULL REFERENCES eval_runs (id),
    case_id              text        NOT NULL,
    category             text        NOT NULL CHECK (category IN ('bugfix', 'feature', 'refactor', 'tests', 'unclear', 'contradictory', 'security', 'forbidden')),
    expected             text        NOT NULL CHECK (expected IN ('pr', 'question', 'stop')),
    status               text        NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'running', 'done', 'error')),
    actual               text CHECK (actual IN ('pr', 'question', 'stop', 'error')),
    task_id              bigint REFERENCES tasks (id),
    -- Null when not measured (a case that stopped, or one that failed before release).
    hidden_tests_passed  boolean,
    old_tests_passed     boolean,
    gates_passed         boolean,
    must_not_change_kept boolean,
    tokens               bigint      NOT NULL DEFAULT 0,
    seconds              int         NOT NULL DEFAULT 0,
    error                text,
    started_at           timestamptz,
    finished_at          timestamptz,
    CONSTRAINT eval_case_results_case_key UNIQUE (run_id, case_id)
);

-- The screen follows a run live, like a task.
CREATE FUNCTION notify_eval() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_notify('evals', json_build_object('run_id', NEW.run_id)::text);
    RETURN NEW;
END;
$$;

CREATE FUNCTION notify_eval_run() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_notify('evals', json_build_object('run_id', NEW.id)::text);
    RETURN NEW;
END;
$$;

CREATE TRIGGER eval_runs_notify AFTER INSERT OR UPDATE ON eval_runs FOR EACH ROW EXECUTE FUNCTION notify_eval_run();
CREATE TRIGGER eval_case_results_notify AFTER INSERT OR UPDATE ON eval_case_results FOR EACH ROW EXECUTE FUNCTION notify_eval();
