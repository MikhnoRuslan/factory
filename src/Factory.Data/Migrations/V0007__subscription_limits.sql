-- Subscription limits (T-028, ADR-0004). An agent that ran into its subscription limit did not fail the step: the step
-- goes back to the queue and waits for the window to reset, and that execution does not count as an attempt.
ALTER TABLE step_runs ADD COLUMN limit_waits int NOT NULL DEFAULT 0 CHECK (limit_waits >= 0);
ALTER TABLE step_runs ADD CONSTRAINT step_runs_limit_waits_attempt_check CHECK (limit_waits <= attempt);

ALTER TABLE step_executions DROP CONSTRAINT step_executions_outcome_check;
ALTER TABLE step_executions ADD CONSTRAINT step_executions_outcome_check
    CHECK (outcome IN ('committed', 'lost_lease', 'failed', 'timeout', 'cancelled', 'rate_limited'));

-- Tokens per provider since a moment (the limits panel shows today's Codex tokens: Codex reports no limits).
CREATE INDEX token_usage_provider_at ON token_usage (provider, at);
