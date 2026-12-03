-- A running readiness check shows how far it got (T-035): the group it checks now, the groups it finished and their
-- items. Empty before it starts and once it ends, when the report holds the items.
ALTER TABLE project_checks ADD COLUMN progress jsonb;
