-- The readiness check of a project (T-035): the latest one only. A person asks for it (or connecting a project and
-- importing its profile do); the Verification worker runs it and keeps the items it found. A check is out of date when
-- the profile has a newer version than the one it checked.

CREATE TABLE project_checks (
    project_id      bigint      PRIMARY KEY REFERENCES projects (id) ON DELETE CASCADE,
    status          text        NOT NULL CHECK (status IN ('requested', 'running', 'done', 'failed')),
    profile_version int         NOT NULL,
    commit          text,
    report          jsonb,
    error           text,
    requested_at    timestamptz NOT NULL DEFAULT now(),
    started_at      timestamptz,
    finished_at     timestamptz,
    -- Asked for again while running (a profile import, a fix): the check runs once more when it finishes.
    rerun           boolean     NOT NULL DEFAULT false
);

-- The settings screen follows a check live.
CREATE FUNCTION notify_project_check() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_notify('project_checks', json_build_object('project_id', NEW.project_id)::text);
    RETURN NEW;
END;
$$;

CREATE TRIGGER project_checks_notify AFTER INSERT OR UPDATE ON project_checks
    FOR EACH ROW EXECUTE FUNCTION notify_project_check();
