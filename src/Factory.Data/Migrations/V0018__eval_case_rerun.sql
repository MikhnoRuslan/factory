-- A person reruns one case of a run instead of the whole set (T-027). A case of a going run is put back in line; a
-- finished run is reopened for that case only and gets its old status back once the case ended.

-- The cases a reopened run takes; null for a run that takes all its unfinished cases.
ALTER TABLE eval_runs ADD COLUMN only_cases text[];
-- The status a reopened run had and returns to when it ends; null for a run that was never reopened.
ALTER TABLE eval_runs ADD COLUMN reopened_from text CHECK (reopened_from IN ('done', 'failed', 'cancelled'));

-- Which try of the case this is: a rerun starts a new one in a project and folder of its own.
ALTER TABLE eval_case_results ADD COLUMN attempt int NOT NULL DEFAULT 1 CHECK (attempt >= 1);
