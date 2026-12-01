-- Release notes (T-019, ADR-0014): the built-in step before Publish PR in which an agent writes the commit message and
-- the pull request text.
ALTER TABLE step_runs DROP CONSTRAINT step_runs_kind_check;
ALTER TABLE step_runs ADD CONSTRAINT step_runs_kind_check CHECK (kind IN
    ('refinement', 'planning', 'plan_approval', 'implement', 'write_tests', 'critic', 'judge',
     'acceptance', 'release_notes', 'publish', 'custom'));
