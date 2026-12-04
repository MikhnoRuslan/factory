-- Critic and judge learn from human decisions (T-038, ADR-0008): a task goes back to Planning once instead of a STOP
-- over rounds or fixes when its profile asks for it (steps.planning.replan_before_stop); this marks that it did, so the
-- next such STOP waits for a human.
ALTER TABLE tasks ADD COLUMN replanned boolean NOT NULL DEFAULT false;
