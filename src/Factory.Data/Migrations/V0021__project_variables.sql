-- Environment variables the factory sets for a project's commands and, when allowed, its agents (T-045). Kept here,
-- never in the repository. Values are encrypted by the factory (AES-GCM) with a key outside the database.
CREATE TABLE project_variables (
    project_id  bigint      NOT NULL REFERENCES projects (id),
    name        text        NOT NULL,
    value       bytea       NOT NULL,
    secret      boolean     NOT NULL,
    for_agents  boolean     NOT NULL,
    updated_at  timestamptz NOT NULL DEFAULT now(),
    updated_by  text        NOT NULL,
    PRIMARY KEY (project_id, name)
);

-- Windows reads environment names without case: Db and DB cannot both be set.
CREATE UNIQUE INDEX project_variables_name_key ON project_variables (project_id, lower(name));
