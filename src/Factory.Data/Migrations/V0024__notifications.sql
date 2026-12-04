-- Mail when a task waits for a human (T-014, ADR-0017).

-- Who a project's mail goes to. Kept by the factory, not in the profile: addresses are about people, not the repository.
CREATE TABLE project_notification_recipients (
    project_id  bigint      NOT NULL REFERENCES projects (id),
    address     text        NOT NULL,
    updated_at  timestamptz NOT NULL DEFAULT now(),
    updated_by  text        NOT NULL,
    PRIMARY KEY (project_id, address)
);

-- Addresses do not differ by case.
CREATE UNIQUE INDEX project_notification_recipients_address_key ON project_notification_recipients (project_id, lower(address));

-- The outbox: one row per waiting episode, written in the transaction that makes the task wait (its waiting_human or
-- stopped event), so a mail is neither lost nor sent twice for the same episode. The notification worker sends it.
CREATE TABLE notifications (
    id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    task_id          bigint      NOT NULL REFERENCES tasks (id),
    event_id         bigint      NOT NULL REFERENCES task_events (id),
    waiting_kind     text        NOT NULL CHECK (waiting_kind IN ('answers', 'plan_approval', 'stop', 'pr_review')),
    status           text        NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'sent', 'failed', 'skipped')),
    skip_reason      text        CHECK (skip_reason IN ('not_configured', 'no_longer_waiting', 'no_recipients')),
    -- Send attempts made; a claim pushes next_attempt_at forward, so a worker that dies mid-send retries later.
    attempts         int         NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    next_attempt_at  timestamptz NOT NULL DEFAULT now(),
    recipients       text[]      NOT NULL DEFAULT '{}',
    last_error       text,
    created_at       timestamptz NOT NULL DEFAULT now(),
    finished_at      timestamptz,
    CONSTRAINT notifications_event_key UNIQUE (event_id),
    CONSTRAINT notifications_skip_reason_check_status CHECK ((status = 'skipped') = (skip_reason IS NOT NULL)),
    CONSTRAINT notifications_finished_check CHECK ((status = 'pending') = (finished_at IS NULL))
);

-- The worker's claim: pending rows that are due.
CREATE INDEX notifications_due ON notifications (next_attempt_at, id) WHERE status = 'pending';
-- The settings screen: a project's latest mails; the episode check: a task's newest row.
CREATE INDEX notifications_task ON notifications (task_id, id);
