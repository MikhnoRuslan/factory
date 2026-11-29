-- .factory/ changed in the repository and waits for a human to import it (ADR-0009). One row per project: a newer
-- commit replaces the row; importing or a repository that matches the profile again removes it.
CREATE TABLE profile_repo_changes (
    project_id   bigint      PRIMARY KEY REFERENCES projects (id),
    repo_commit  text        NOT NULL,
    -- The profile to import (canonical document) and the diff against the current profile shown in the UI.
    profile      jsonb,
    diff         text,
    -- Why .factory/ at this commit cannot be imported: profile errors as [{path, code, params, line}].
    errors       jsonb,
    detected_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT profile_repo_changes_check_kind CHECK (
        (profile IS NOT NULL AND diff IS NOT NULL AND errors IS NULL)
        OR (profile IS NULL AND diff IS NULL AND errors IS NOT NULL))
);
