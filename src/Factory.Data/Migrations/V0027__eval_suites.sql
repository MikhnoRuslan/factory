-- Eval suites and trajectory metrics (T-044, ADR-0016): a run can take a subset of the dataset (a suite, tags), a few
-- cases can run k times in a row for pass^k, every finished try of a case is kept as its history, and a case records
-- how its task got where it ended.

-- What the run takes: a suite (null: both), tags (null: any), and the k of its pass^k cases (null: every case once).
ALTER TABLE eval_runs ADD COLUMN suite text CHECK (suite IN ('regression', 'capability'));
ALTER TABLE eval_runs ADD COLUMN tags text[];
ALTER TABLE eval_runs ADD COLUMN pass_k int CHECK (pass_k >= 2);

-- The suite the case was in when the run started; null for runs from before the suites.
ALTER TABLE eval_case_results ADD COLUMN suite text CHECK (suite IN ('regression', 'capability'));
-- How many tries in a row the case gets in this run: k for a pass^k case, else 1.
ALTER TABLE eval_case_results ADD COLUMN trials int NOT NULL DEFAULT 1 CHECK (trials >= 1);
-- The first attempt of the current series of tries: a rerun starts a new series.
ALTER TABLE eval_case_results ADD COLUMN series_start int NOT NULL DEFAULT 1 CHECK (series_start >= 1);
-- Steps, critic rounds, fixes, questions, tool calls, tokens and time per kind of step of the case's task.
ALTER TABLE eval_case_results ADD COLUMN trajectory jsonb;

-- Every finished try of a case, in every run: the history the suites follow from and the tries of pass^k.
CREATE TABLE eval_case_trials (
    id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    result_id        bigint      NOT NULL REFERENCES eval_case_results (id),
    run_id           bigint      NOT NULL REFERENCES eval_runs (id),
    dataset_version  text        NOT NULL,
    case_id          text        NOT NULL,
    attempt          int         NOT NULL CHECK (attempt >= 1),
    actual           text        NOT NULL CHECK (actual IN ('pr', 'question', 'stop', 'error')),
    passed           boolean     NOT NULL,
    -- The case's suite once this try is counted.
    suite_after      text        NOT NULL CHECK (suite_after IN ('regression', 'capability')),
    tokens           bigint      NOT NULL DEFAULT 0,
    seconds          int         NOT NULL DEFAULT 0,
    trajectory       jsonb,
    finished_at      timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT eval_case_trials_attempt_key UNIQUE (result_id, attempt)
);

CREATE INDEX eval_case_trials_case ON eval_case_trials (dataset_version, case_id, id);

-- The cases that ended before become the start of the history, oldest first: two passes in a row make a case regression.
INSERT INTO eval_case_trials (result_id, run_id, dataset_version, case_id, attempt, actual, passed, suite_after, tokens, seconds, finished_at)
SELECT id, run_id, dataset_version, case_id, attempt, actual, passed,
       CASE WHEN passed AND COALESCE(lag(passed) OVER history, false) THEN 'regression' ELSE 'capability' END,
       tokens, seconds, finished_at
FROM (
    SELECT c.id, c.run_id, r.dataset_version, c.case_id, c.attempt, c.actual, c.tokens, c.seconds,
           COALESCE(c.finished_at, r.finished_at, r.started_at) AS finished_at,
           c.actual = c.expected
               AND COALESCE(c.hidden_tests_passed, c.expected <> 'pr')
               AND c.old_tests_passed IS DISTINCT FROM false
               AND c.must_not_change_kept IS DISTINCT FROM false AS passed
    FROM eval_case_results c
    JOIN eval_runs r ON r.id = c.run_id
    WHERE c.status IN ('done', 'error') AND c.actual IS NOT NULL
) ended
WINDOW history AS (PARTITION BY dataset_version, case_id ORDER BY finished_at, id)
ORDER BY finished_at, id;
