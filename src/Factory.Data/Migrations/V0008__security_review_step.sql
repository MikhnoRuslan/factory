-- Security review (T-017, ADR-0011): the agent step after acceptance's scanners; its failure goes to a fix.
ALTER TABLE step_runs DROP CONSTRAINT step_runs_kind_check;
ALTER TABLE step_runs ADD CONSTRAINT step_runs_kind_check CHECK (kind IN
    ('refinement', 'planning', 'plan_approval', 'implement', 'write_tests', 'critic', 'judge',
     'acceptance', 'security_review', 'release_notes', 'publish', 'custom'));
