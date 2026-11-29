-- Step contracts (T-008): the commit the task's worktree must be moved to before its next step — the round the
-- judge or a human took (its commit), or the base commit after a restart. Cleared once the worktree got there.
ALTER TABLE tasks ADD COLUMN reset_to text;
