-- A project connected by a path on this machine is a local working copy (T-039): earlier it was recorded as GitHub,
-- and the readiness check could not parse its path as a GitHub URL. Eval projects are local already.
UPDATE projects
SET scm = 'local'
WHERE scm = 'github'
  AND (repo_url ~ '^[A-Za-z]:[\\/]' OR repo_url LIKE '/%');
