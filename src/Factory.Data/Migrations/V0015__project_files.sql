-- Files the factory stores for a project (T-036): profile files, skills and agent rules of projects that keep
-- .factory/ and .claude/ out of git. A project reads them either from the repository or from the factory, never both.

ALTER TABLE projects ADD COLUMN files_source text NOT NULL DEFAULT 'repo' CHECK (files_source IN ('repo', 'factory'));

-- Every change is a new immutable version holding the whole tree; the current one is the highest version.
CREATE TABLE project_file_versions (
    id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    project_id  bigint      NOT NULL REFERENCES projects (id),
    version     int         NOT NULL CHECK (version > 0),
    origin      text        NOT NULL CHECK (origin IN ('import', 'ui')),
    created_at  timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT project_file_versions_version_key UNIQUE (project_id, version)
);

-- Paths from the repository root (.factory/skills/review/SKILL.md, AGENTS.md); content as bytes, scripts executable.
CREATE TABLE project_files (
    version_id  bigint  NOT NULL REFERENCES project_file_versions (id),
    path        text    NOT NULL,
    content     bytea   NOT NULL,
    executable  boolean NOT NULL DEFAULT false,
    PRIMARY KEY (version_id, path)
);

-- The file version a step worked with (null: the repository's files), to compare runs and evals.
ALTER TABLE step_runs ADD COLUMN files_version int;
