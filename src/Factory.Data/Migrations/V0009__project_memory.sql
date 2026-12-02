-- Project memory (T-031, ADR-0018): facts with evidence, their versions, an append-only log, candidates from tasks
-- waiting for the curator, and receipts of what each step was given and cited.

CREATE TABLE memory_facts (
    id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    project_id       bigint      NOT NULL REFERENCES projects (id),
    type             text        NOT NULL CHECK (type IN
                         ('convention', 'command', 'pitfall', 'flaky_test', 'decision', 'overview')),
    area             text        NOT NULL CHECK (char_length(area) BETWEEN 1 AND 80),
    text             text        NOT NULL CHECK (char_length(text) BETWEEN 1 AND 600),
    -- Glob paths the fact is about; empty means the whole project.
    scope            text[]      NOT NULL DEFAULT '{}',
    -- [{kind, ref, quote}]: what the fact rests on, never empty.
    evidence         jsonb       NOT NULL CHECK (jsonb_typeof(evidence) = 'array' AND jsonb_array_length(evidence) > 0),
    source           text        NOT NULL CHECK (source IN
                         ('human_answer', 'human_decision', 'pr_review', 'acceptance', 'agent', 'manual', 'repo')),
    source_task_id   bigint      REFERENCES tasks (id),
    source_step      text,
    source_author    text,
    status           text        NOT NULL CHECK (status IN ('active', 'conflict', 'stale', 'retired')),
    supersedes       bigint      REFERENCES memory_facts (id),
    -- A conflict: the active fact this one contradicts, the curator's note, and what happened to that fact meanwhile.
    conflict_fact_id bigint      REFERENCES memory_facts (id),
    conflict_note    text,
    conflict_change  text        CHECK (conflict_change IN ('target_edited', 'target_replaced', 'target_restored')),
    conflict_from    bigint      REFERENCES memory_facts (id),
    -- Why lint or an agent flagged the fact (shape of StaleReason in the API contract).
    stale_reason     jsonb,
    version          int         NOT NULL DEFAULT 1 CHECK (version > 0),
    given            int         NOT NULL DEFAULT 0 CHECK (given >= 0),
    cited            int         NOT NULL DEFAULT 0 CHECK (cited >= 0),
    last_given_at    timestamptz,
    created_at       timestamptz NOT NULL DEFAULT now(),
    updated_at       timestamptz NOT NULL DEFAULT now(),
    -- Last time a human approved, confirmed, restored or edited the fact, or a task confirmed it again.
    confirmed_at     timestamptz,
    search           tsvector    GENERATED ALWAYS AS (to_tsvector('simple'::regconfig, area || ' ' || text)) STORED,
    CONSTRAINT memory_facts_conflict_check_status CHECK ((status = 'conflict') = (conflict_fact_id IS NOT NULL)),
    CONSTRAINT memory_facts_source_task_check CHECK ((source IN ('manual', 'repo')) = (source_task_id IS NULL))
);

CREATE INDEX memory_facts_project ON memory_facts (project_id, status, id);
CREATE INDEX memory_facts_conflict ON memory_facts (conflict_fact_id) WHERE status = 'conflict';
CREATE INDEX memory_facts_supersedes ON memory_facts (supersedes) WHERE supersedes IS NOT NULL;
CREATE INDEX memory_facts_search ON memory_facts USING gin (search);

-- Every version of a fact as it was written; receipts point here, so a later edit does not rewrite a task's history.
CREATE TABLE memory_fact_versions (
    fact_id     bigint      NOT NULL REFERENCES memory_facts (id),
    version     int         NOT NULL,
    type        text        NOT NULL,
    area        text        NOT NULL,
    text        text        NOT NULL,
    scope       text[]      NOT NULL,
    evidence    jsonb       NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (fact_id, version)
);

-- The memory log: applied, merged, dropped, conflicts and their resolution, edits, checks, exports; who and when.
CREATE TABLE memory_events (
    id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    project_id  bigint      NOT NULL REFERENCES projects (id),
    at          timestamptz NOT NULL DEFAULT now(),
    kind        text        NOT NULL CHECK (kind IN
                    ('learned', 'merged', 'dropped', 'conflict', 'resolved', 'imported', 'edited', 'confirmed',
                     'retired', 'restored', 'flagged', 'added', 'lint', 'exported')),
    actor       text        NOT NULL CHECK (actor IN ('human', 'curator', 'lint', 'orchestrator')),
    -- Who acted when a human did: 'local' in local mode, the user's directory id on a server (ADR-0017).
    actor_name  text,
    fact_id     bigint      REFERENCES memory_facts (id),
    task_id     bigint      REFERENCES tasks (id),
    resolution  text        CHECK (resolution IN ('accept', 'keep_existing', 'keep_both')),
    counts      jsonb,
    note        text
);

CREATE INDEX memory_events_project ON memory_events (project_id, id DESC);

CREATE FUNCTION memory_events_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'memory_events is append-only';
END
$$;

CREATE TRIGGER memory_events_append_only BEFORE UPDATE OR DELETE ON memory_events
    FOR EACH ROW EXECUTE FUNCTION memory_events_append_only();

-- Live updates: one notification per project and transaction (identical payloads are folded by PostgreSQL).
CREATE FUNCTION memory_events_notify() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_notify('memory', json_build_object('project_id', NEW.project_id)::text);
    RETURN NULL;
END
$$;

CREATE TRIGGER memory_events_notify AFTER INSERT ON memory_events
    FOR EACH ROW EXECUTE FUNCTION memory_events_notify();

-- What a task proposed for memory: learnings of its steps (evidence already checked by code), human answers and
-- decisions, acceptance findings, PR review comments. The curator takes the pending ones once the task has ended.
CREATE TABLE memory_candidates (
    id             bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    project_id     bigint      NOT NULL REFERENCES projects (id),
    task_id        bigint      NOT NULL REFERENCES tasks (id),
    step_run_id    bigint,
    source         text        NOT NULL CHECK (source IN ('human_answer', 'human_decision', 'pr_review', 'acceptance', 'agent')),
    source_step    text,
    source_author  text,
    type           text        CHECK (type IN ('convention', 'command', 'pitfall', 'flaky_test', 'decision', 'overview')),
    area           text        NOT NULL,
    text           text        NOT NULL,
    scope          text[]      NOT NULL DEFAULT '{}',
    -- Only the evidence that held up; empty means a guess, which is dropped.
    evidence       jsonb       NOT NULL DEFAULT '[]',
    status         text        NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'applied', 'merged', 'conflict', 'dropped')),
    fact_id        bigint      REFERENCES memory_facts (id),
    created_at     timestamptz NOT NULL DEFAULT now(),
    decided_at     timestamptz,
    CONSTRAINT memory_candidates_step_run_fk FOREIGN KEY (task_id, step_run_id) REFERENCES step_runs (task_id, id),
    CONSTRAINT memory_candidates_decided_check CHECK ((status = 'pending') = (decided_at IS NULL))
);

CREATE INDEX memory_candidates_task ON memory_candidates (task_id, id);
CREATE INDEX memory_candidates_pending ON memory_candidates (task_id) WHERE status = 'pending';

-- Tasks whose human answers, decisions and acceptance findings were turned into candidates; finished tasks from before
-- project memory are left as they are.
CREATE TABLE memory_harvests (
    task_id     bigint      PRIMARY KEY REFERENCES tasks (id),
    at          timestamptz NOT NULL DEFAULT now()
);

INSERT INTO memory_harvests (task_id) SELECT id FROM tasks WHERE status IN ('done', 'stopped', 'cancelled');

-- Per step run: the facts it was given (in the version given) and the ones it cited.
CREATE TABLE memory_receipts (
    step_run_id  bigint  NOT NULL,
    task_id      bigint  NOT NULL REFERENCES tasks (id),
    fact_id      bigint  NOT NULL REFERENCES memory_facts (id),
    version      int     NOT NULL,
    given        boolean NOT NULL DEFAULT false,
    cited        boolean NOT NULL DEFAULT false,
    PRIMARY KEY (step_run_id, fact_id),
    CONSTRAINT memory_receipts_step_run_fk FOREIGN KEY (task_id, step_run_id) REFERENCES step_runs (task_id, id),
    CONSTRAINT memory_receipts_version_fk FOREIGN KEY (fact_id, version) REFERENCES memory_fact_versions (fact_id, version)
);

CREATE INDEX memory_receipts_task ON memory_receipts (task_id);

-- The curator is a session of its own, not a step of the task: its tokens count without a step execution.
ALTER TABLE token_usage ALTER COLUMN step_execution_id DROP NOT NULL;
