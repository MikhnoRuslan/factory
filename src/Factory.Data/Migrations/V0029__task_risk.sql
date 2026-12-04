-- Risk of a task's change (T-041): the level the route and the merge follow, and the assessment behind it.

-- The highest level any assessment of the task gave; null until the first step that writes code.
ALTER TABLE tasks ADD COLUMN risk_level text CHECK (risk_level IN ('low', 'medium', 'high'));

-- The assessment: size tier, changed lines and files, and the reasons (paths, kinds of change, the project's rules).
ALTER TABLE tasks ADD COLUMN risk jsonb;
