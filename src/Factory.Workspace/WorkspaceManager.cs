using System.Globalization;
using System.Text.RegularExpressions;
using Factory.Domain;
using Factory.Domain.Risk;

namespace Factory.Workspace;

public sealed record WorkspaceOptions
{
    /// <summary>Holds <c>repos/&lt;project&gt;.git</c> (one bare repository per project) and <c>worktrees/&lt;project&gt;/&lt;task&gt;</c>.</summary>
    public required string Root { get; init; }

    public string GitCommand { get; init; } = "git";

    /// <summary>Author and committer of the factory's commits.</summary>
    public string AuthorName { get; init; } = "Dark Factory";

    public string AuthorEmail { get; init; } = "factory@localhost";

    /// <summary>How long an operation waits for another one on the same repository (a fetch can take a while).</summary>
    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// What a task needs to get its workspace. <see cref="BaseCommit"/> and <see cref="Branch"/> are the ones stored for the
/// task, if any; without a branch the task gets <c>factory/&lt;task&gt;</c>.
/// </summary>
public sealed record WorkspaceRequest(long ProjectId, long TaskId, string RepoUrl, string DefaultBranch, string? BaseCommit = null, string? Branch = null);

/// <summary>
/// A task's worktree: its folder, its branch and the commit it started from. <see cref="PushedCommit"/> is what the
/// factory last pushed to the branch (null before the first push): a push expects the remote to still have it.
/// </summary>
public sealed record TaskWorkspace(long ProjectId, long TaskId, string Path, string Branch, string BaseCommit, string? PushedCommit = null);

/// <summary>A repository before it is connected: its branches and the default one (HEAD on the remote).</summary>
public sealed record RemoteRepository(string DefaultBranch, IReadOnlyList<string> Branches);

/// <summary>A branch's files the factory reads on connect: <c>.factory/</c> by path inside it, and whether <c>AGENTS.md</c> exists.</summary>
public sealed record RemoteSnapshot(string Commit, IReadOnlyDictionary<string, string> FactoryFiles, bool HasAgentsMd);

/// <summary>
/// Git worktree per task (ADR-0013, PoC-2). Each project has one bare repository that holds the remote's branches only
/// as remote-tracking refs, so its local branches are the factory's task branches and nothing else. Each task gets a
/// worktree with its own branch from its base commit. The factory commits each round and fix, and resets the worktree
/// to a step's start commit before the step is retried. Removing a worktree keeps the branch.
/// </summary>
/// <remarks>
/// Two locks, both files, so they hold across processes: the repository lock for operations on shared refs and the
/// worktree list (fetch, worktree add and remove), and the task lock that whoever works in a worktree holds — the
/// worker while it prepares and runs a step, the cleanup while it removes the worktree.
/// </remarks>
public sealed partial class WorkspaceManager
{
    private readonly WorkspaceOptions _options;
    private readonly string _root;
    private readonly GitRunner _git;
    private readonly IGitCredentials? _credentials;

    /// <param name="options">Where the repositories and worktrees live, and how the factory commits.</param>
    /// <param name="credentials">Credentials for fetch and push; null means the machine's own git credentials.</param>
    public WorkspaceManager(WorkspaceOptions options, IGitCredentials? credentials = null)
    {
        _options = options;
        _credentials = credentials;
        _root = Path.GetFullPath(options.Root);
        _git = new GitRunner(options.GitCommand);

        // Git runs with the root as its working directory for commands that name the repository with --git-dir.
        Directory.CreateDirectory(_root);
    }

    /// <summary>The branch of a task with neither a ticket nor a name of its own (T-047).</summary>
    public static string BranchName(long taskId) => TaskBranches.Default(taskId);

    public string WorktreePath(long projectId, long taskId) => Path.Combine(_root, "worktrees", Id(projectId), Id(taskId));

    public string RepositoryPath(long projectId) => Path.Combine(_root, "repos", $"{Id(projectId)}.git");

    /// <summary>
    /// The task's lock. Hold it while working in the worktree: a stale worker that wakes up cannot reset a worktree
    /// the next attempt is using, and the cleanup does not delete it under a running agent.
    /// </summary>
    public Task<IAsyncDisposable> LockTaskAsync(long projectId, long taskId, CancellationToken cancellationToken = default) =>
        LockAsync($"task-{Id(projectId)}-{Id(taskId)}", cancellationToken);

    /// <summary>
    /// The commit a new task starts from: the default branch, fetched just now. The caller stores it for the task
    /// before the worktree is created, so a worktree created later (after a crash, a cleanup, on another machine)
    /// starts from exactly the same commit.
    /// </summary>
    public async Task<string> ResolveBaseAsync(long projectId, string repoUrl, string defaultBranch, CancellationToken cancellationToken = default)
    {
        await RequireBranchNameAsync(defaultBranch, cancellationToken);
        var repository = RepositoryPath(projectId);
        await using var repositoryLock = await LockRepositoryAsync(projectId, cancellationToken);
        await EnsureRepositoryAsync(repository, repoUrl, cancellationToken);
        return await FetchBaseAsync(repository, defaultBranch, cancellationToken);
    }

    /// <summary>
    /// Returns the task's worktree, creating it if needed: on the task branch if it exists (the task ran before),
    /// otherwise on a new task branch from the stored base commit, or from the default branch fetched now when the
    /// task has none yet. Safe to call again: an existing worktree is returned as is, whatever it has checked out
    /// (a retry restores the branch with <see cref="ResetAsync"/>).
    /// </summary>
    public async Task<TaskWorkspace> EnsureAsync(WorkspaceRequest request, CancellationToken cancellationToken = default)
    {
        await RequireBranchNameAsync(request.DefaultBranch, cancellationToken);
        if (request.BaseCommit is not null)
        {
            RequireCommit(request.BaseCommit);
        }

        var path = WorktreePath(request.ProjectId, request.TaskId);
        var branch = request.Branch ?? BranchName(request.TaskId);
        await RequireBranchNameAsync(branch, cancellationToken);
        var repository = RepositoryPath(request.ProjectId);

        await using var repositoryLock = await LockRepositoryAsync(request.ProjectId, cancellationToken);
        await EnsureRepositoryAsync(repository, request.RepoUrl, cancellationToken);

        if (await IsWorktreeOfAsync(path, repository, cancellationToken))
        {
            var existingBase = request.BaseCommit
                ?? await GitDirAsync(repository, cancellationToken, "merge-base", branch, $"refs/remotes/origin/{request.DefaultBranch}");
            return new TaskWorkspace(request.ProjectId, request.TaskId, path, branch, existingBase);
        }

        var baseCommit = request.BaseCommit ?? await FetchBaseAsync(repository, request.DefaultBranch, cancellationToken);

        // A folder left by a crash, a manual delete or an add killed half-way must not block `worktree add`.
        await RemoveWorktreeAsync(repository, path, cancellationToken);
        var partial = path + ".partial";
        await RemoveWorktreeAsync(repository, partial, cancellationToken);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        if (await BranchExistsAsync(repository, branch, cancellationToken))
        {
            await GitDirAsync(repository, cancellationToken, "worktree", "add", "--quiet", partial, branch);
        }
        else
        {
            if (!await CommitExistsAsync(repository, baseCommit, cancellationToken))
            {
                // A cache older than the stored base: get it from the remote first.
                await RemoteAsync(repository, cancellationToken, "fetch", "--quiet", "origin");
            }

            await GitDirAsync(repository, cancellationToken, "worktree", "add", "--quiet", "-b", branch, partial, baseCommit);
        }

        // Checked out completely under a temporary name, then moved in: a worktree at the final path is never half-made.
        await GitDirAsync(repository, cancellationToken, "worktree", "move", partial, path);
        return new TaskWorkspace(request.ProjectId, request.TaskId, path, branch, baseCommit);
    }

    /// <summary>
    /// A detached worktree of <paramref name="commit"/> (<c>worktrees/&lt;project&gt;/base-&lt;commit&gt;</c>), for the
    /// acceptance baseline on a task's base commit. Callers hold <see cref="LockBaseAsync"/> and remove it with
    /// <see cref="RemoveBaseAsync"/> when done; it is never committed to. Its task id is 0.
    /// </summary>
    public async Task<TaskWorkspace> EnsureBaseAsync(long projectId, string repoUrl, string commit, CancellationToken cancellationToken = default)
    {
        RequireCommit(commit);
        var path = BasePath(projectId, commit);
        var repository = RepositoryPath(projectId);
        await using var repositoryLock = await LockRepositoryAsync(projectId, cancellationToken);
        await EnsureRepositoryAsync(repository, repoUrl, cancellationToken);
        if (!await IsWorktreeOfAsync(path, repository, cancellationToken))
        {
            if (!await CommitExistsAsync(repository, commit, cancellationToken))
            {
                await RemoteAsync(repository, cancellationToken, "fetch", "--quiet", "origin");
            }

            await RemoveWorktreeAsync(repository, path, cancellationToken);
            var partial = path + ".partial";
            await RemoveWorktreeAsync(repository, partial, cancellationToken);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await GitDirAsync(repository, cancellationToken, "worktree", "add", "--quiet", "--detach", partial, commit);
            await GitDirAsync(repository, cancellationToken, "worktree", "move", partial, path);
        }

        return new TaskWorkspace(projectId, 0, path, "", commit);
    }

    /// <summary>
    /// The lock of a base commit's worktree: one baseline run per commit at a time, across processes. A baseline can
    /// take as long as the project's tests, so the caller says how long to wait.
    /// </summary>
    public async Task<IAsyncDisposable> LockBaseAsync(long projectId, string commit, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var locks = Path.Combine(_root, "locks");
        Directory.CreateDirectory(locks);
        return await RepositoryLock.AcquireAsync(Path.Combine(locks, $"base-{Id(projectId)}-{RequireCommit(commit)}.lock"), timeout, cancellationToken);
    }

    public async Task RemoveBaseAsync(long projectId, string commit, CancellationToken cancellationToken = default)
    {
        var path = BasePath(projectId, commit);
        await using var repositoryLock = await LockRepositoryAsync(projectId, cancellationToken);
        var repository = RepositoryPath(projectId);
        if (await IsRepositoryAsync(repository, cancellationToken))
        {
            await RemoveWorktreeAsync(repository, path, cancellationToken);
        }
        else
        {
            DeleteDirectory(path);
        }
    }

    private string BasePath(long projectId, string commit) => Path.Combine(_root, "worktrees", Id(projectId), $"base-{RequireCommit(commit)}");

    /// <summary>The commit the worktree is on; a step records it before it starts.</summary>
    public Task<string> HeadAsync(TaskWorkspace workspace, CancellationToken cancellationToken = default) =>
        _git.RunAsync(workspace.Path, ["rev-parse", "HEAD"], cancellationToken);

    /// <summary>
    /// Commits everything in the worktree (a round or a fix) and returns the commit. A round without changes still
    /// gets a commit, so every round has one to compare and to pick. Repository hooks do not run: the factory has its
    /// own hooks (ADR-0014).
    /// </summary>
    public async Task<string> CommitAsync(TaskWorkspace workspace, string message, CancellationToken cancellationToken = default)
    {
        // The factory's own files are never committed, even if a repository tracks or un-ignores them: the run folder,
        // Codex's step skills and the rules override (T-036) a crashed session may have left. An override the project
        // tracks itself is the project's file (the factory never writes over one), so its changes are committed.
        await _git.RunAsync(workspace.Path, ["add", "--all"], cancellationToken);
        var trackedOverride = await _git.RunAsync(workspace.Path, ["ls-tree", "--name-only", "HEAD", "--", CodexRulesOverride], cancellationToken);
        string[] owned = trackedOverride.Length == 0
            ? [RunFolder, $":(glob){SkillFolders}/**", CodexRulesOverride]
            : [RunFolder, $":(glob){SkillFolders}/**"];
        await _git.RunAsync(workspace.Path, ["reset", "--quiet", "--", .. owned], cancellationToken);
        await _git.RunAsync(workspace.Path,
        [
            "-c", $"user.name={_options.AuthorName}", "-c", $"user.email={_options.AuthorEmail}",
            "commit", "--allow-empty", "--no-verify", "--quiet", "-m", message,
        ], cancellationToken);
        return await HeadAsync(workspace, cancellationToken);
    }

    /// <summary>
    /// Pushes the task branch to the remote and returns the pushed commit. The factory may rewrite its own branch (a
    /// retry or a taken round does), but only while the remote has what the factory left there: the push expects the
    /// branch to be missing before the first push and at <see cref="TaskWorkspace.PushedCommit"/> after it
    /// (<c>--force-with-lease</c>). A branch someone else created or moved meanwhile is never overwritten:
    /// <see cref="BranchConflictException"/>. Local pre-push hooks do not run.
    /// </summary>
    public async Task<string> PushAsync(TaskWorkspace workspace, CancellationToken cancellationToken = default)
    {
        var repository = RepositoryPath(workspace.ProjectId);
        var reference = $"refs/heads/{workspace.Branch}";
        await using var repositoryLock = await LockRepositoryAsync(workspace.ProjectId, cancellationToken);
        var commit = await GitDirAsync(repository, cancellationToken, "rev-parse", "--verify", "--end-of-options", $"{reference}^{{commit}}");
        var expected = workspace.PushedCommit is { } pushed ? RequireCommit(pushed) : null;

        // The resolved commit, not the branch: a commit or reset in between cannot make the push differ from the result.
        var result = await TryRemoteAsync(repository, cancellationToken,
            "push", "--quiet", "--no-verify", $"--force-with-lease={reference}:{expected ?? ""}", "origin", $"{commit}:{reference}");
        if (result.ExitCode == 0)
        {
            return commit;
        }

        // Refused or failed: what the remote has now tells which. The commit already there is a push that went through
        // before a crash kept the factory from recording it.
        var found = await RemoteBranchAsync(repository, workspace.Branch, cancellationToken);
        if (found == commit)
        {
            return commit;
        }

        // The factory's branch is gone (deleted after its PR was merged, or by hand): nobody else's work is on it, so it
        // is pushed again as new rather than stopping the task.
        if (found is null && expected is not null)
        {
            var again = await TryRemoteAsync(repository, cancellationToken,
                "push", "--quiet", "--no-verify", $"--force-with-lease={reference}:", "origin", $"{commit}:{reference}");
            if (again.ExitCode == 0)
            {
                return commit;
            }

            found = await RemoteBranchAsync(repository, workspace.Branch, cancellationToken);
            expected = null;
        }

        if (found != expected)
        {
            throw new BranchConflictException(workspace.Branch, expected, found);
        }

        throw new GitException("push", result.ExitCode, result.Error);
    }

    /// <summary>
    /// Whether a task choosing its branch name can have <paramref name="branch"/> (T-047), looking at the branches of the
    /// remote and of the factory's clone (task branches never pushed): free, taken (the name, or a branch under it like
    /// <c>name/x</c>: a suffix helps), or blocked by a branch the name would be under (<c>feature</c> for
    /// <c>feature/ABC-1</c>: git cannot create it, and no suffix helps).
    /// </summary>
    public async Task<BranchUse> BranchUseAsync(long projectId, string repoUrl, string branch, CancellationToken cancellationToken = default)
    {
        await RequireBranchNameAsync(branch, cancellationToken);
        var repository = RepositoryPath(projectId);
        string local;
        await using (await LockRepositoryAsync(projectId, cancellationToken))
        {
            await EnsureRepositoryAsync(repository, repoUrl, cancellationToken);
            local = await GitDirAsync(repository, cancellationToken, "for-each-ref", "--format=%(refname)", "refs/heads/");
        }

        var remote = await RemoteAsync(repository, cancellationToken, "ls-remote", "--heads", "origin");
        var names = local.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(remote.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t') is [_, var name] ? name.Trim() : ""))
            .Where(r => r.StartsWith("refs/heads/", StringComparison.Ordinal))
            .Select(r => r["refs/heads/".Length..]);
        return TaskBranches.Use(branch, names);
    }

    /// <summary>The commit a branch of the remote is at, or null when the remote has no such branch.</summary>
    private async Task<string?> RemoteBranchAsync(string repository, string branch, CancellationToken cancellationToken)
    {
        var output = await RemoteAsync(repository, cancellationToken, "ls-remote", "--heads", "origin", $"refs/heads/{branch}");
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.Split('\t') is [var sha, var name] && name == $"refs/heads/{branch}")
            {
                return sha;
            }
        }

        return null;
    }

    /// <summary>
    /// Puts the worktree back to a commit before a step is retried (PoC-3): the task branch points at it again and is
    /// checked out, tracked changes are reverted, untracked and ignored files are deleted, in submodules too. The retry
    /// starts clean even if the dead agent committed, switched branches or left build output behind.
    /// </summary>
    public async Task ResetAsync(TaskWorkspace workspace, string commit, CancellationToken cancellationToken = default)
    {
        RequireCommit(commit);
        await _git.RunAsync(workspace.Path, ["checkout", "--quiet", "--force", "--recurse-submodules", "-B", workspace.Branch, commit], cancellationToken);
        await _git.RunAsync(workspace.Path, ["clean", "-ffdx", "--quiet"], cancellationToken);
        await _git.RunAsync(workspace.Path, ["submodule", "--quiet", "foreach", "--recursive", "git clean -ffdx --quiet"], cancellationToken);
    }

    /// <summary>
    /// Removes the task's worktree after the task ended; its branch stays in the repository. Returns false without
    /// waiting when someone still works in it (holds the task lock), for example the agent of a just cancelled task.
    /// </summary>
    public async Task<bool> TryRemoveAsync(long projectId, long taskId, CancellationToken cancellationToken = default)
    {
        await using var taskLock = await TryLockAsync($"task-{Id(projectId)}-{Id(taskId)}");
        if (taskLock is null)
        {
            return false;
        }

        var path = WorktreePath(projectId, taskId);
        await using var repositoryLock = await LockRepositoryAsync(projectId, cancellationToken);
        var repository = RepositoryPath(projectId);
        if (await IsRepositoryAsync(repository, cancellationToken))
        {
            await RemoveWorktreeAsync(repository, path, cancellationToken);
            await RemoveWorktreeAsync(repository, path + ".partial", cancellationToken);
        }
        else
        {
            DeleteDirectory(path);
        }

        return true;
    }

    /// <summary>
    /// Deletes what this machine keeps for a deleted project: its worktrees (tasks and readiness bases) and the factory's
    /// clone of its repository. The remote repository is not touched. A worktree someone still works in (the agent of a
    /// cancelled task holds its task lock) stays, and so does the clone it needs: false then, and
    /// <see cref="WorkspaceJanitor"/> finishes later.
    /// </summary>
    public async Task<bool> RemoveProjectAsync(long projectId, CancellationToken cancellationToken = default)
    {
        var worktrees = Path.Combine(_root, "worktrees", Id(projectId));
        var busy = false;
        if (Directory.Exists(worktrees))
        {
            foreach (var directory in Directory.EnumerateDirectories(worktrees))
            {
                var name = Path.GetFileName(directory);
                var task = name.EndsWith(".partial", StringComparison.Ordinal) ? name[..^".partial".Length] : name;
                if (!long.TryParse(task, NumberStyles.None, CultureInfo.InvariantCulture, out var taskId))
                {
                    // A readiness base: the check of a deleted project is not running.
                    DeleteDirectory(directory);
                    continue;
                }

                await using var taskLock = await TryLockAsync($"task-{Id(projectId)}-{Id(taskId)}");
                if (taskLock is null)
                {
                    busy = true;
                    continue;
                }

                DeleteDirectory(directory);
            }
        }

        if (busy)
        {
            return false;
        }

        await using var repositoryLock = await LockRepositoryAsync(projectId, cancellationToken);
        DeleteDirectory(worktrees);
        DeleteDirectory(RepositoryPath(projectId));
        DeleteDirectory(RepositoryPath(projectId) + ".partial");
        return true;
    }

    /// <summary>Projects that have a clone or worktrees on this machine.</summary>
    public IReadOnlyList<long> ListProjectFolders()
    {
        var ids = new SortedSet<long>();
        foreach (var (folder, suffix) in new[] { ("repos", ".git"), ("repos", ".git.partial"), ("worktrees", "") })
        {
            var root = Path.Combine(_root, folder);
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(directory);
                if (name.EndsWith(suffix, StringComparison.Ordinal)
                    && long.TryParse(name[..^suffix.Length], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                {
                    ids.Add(id);
                }
            }
        }

        return [.. ids];
    }

    /// <summary>Task ids that have a worktree folder on this machine, by project.</summary>
    public IReadOnlyList<(long ProjectId, long TaskId)> ListWorktrees()
    {
        var root = Path.Combine(_root, "worktrees");
        if (!Directory.Exists(root))
        {
            return [];
        }

        var result = new List<(long, long)>();
        foreach (var projectDirectory in Directory.EnumerateDirectories(root))
        {
            if (!long.TryParse(Path.GetFileName(projectDirectory), NumberStyles.None, CultureInfo.InvariantCulture, out var projectId))
            {
                continue;
            }

            foreach (var taskDirectory in Directory.EnumerateDirectories(projectDirectory))
            {
                if (long.TryParse(Path.GetFileName(taskDirectory), NumberStyles.None, CultureInfo.InvariantCulture, out var taskId))
                {
                    result.Add((projectId, taskId));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Files the factory writes into a worktree and never commits: the step's context package and the generated
    /// compose copy (ADR-0007, ADR-0013). Listed in the repository's own exclude file, shared by all its worktrees.
    /// </summary>
    public const string RunFolder = ".factory-run";

    /// <summary>
    /// Creates the project's bare repository, or recreates one that is not a valid repository (an empty folder, a
    /// clone killed half-way). Branches of the remote land in <c>refs/remotes/origin/*</c> only: a branch named like a
    /// task branch on the remote never becomes a local task branch.
    /// </summary>
    private async Task EnsureRepositoryAsync(string repository, string repoUrl, CancellationToken cancellationToken)
    {
        if (await IsRepositoryAsync(repository, cancellationToken))
        {
            // The project's URL may have changed since the clone (a moved or renamed repository).
            if (await RemoteUrlAsync(repository, cancellationToken) != repoUrl)
            {
                await GitDirAsync(repository, cancellationToken, "remote", "set-url", "--", "origin", repoUrl);
            }

            await EnsureExcludedAsync(repository, cancellationToken);
            return;
        }

        DeleteDirectory(repository);
        var partial = repository + ".partial";
        DeleteDirectory(partial);
        Directory.CreateDirectory(partial);
        await _git.RunAsync(partial, ["init", "--bare", "--quiet", partial], cancellationToken);
        await GitDirAsync(partial, cancellationToken, "config", "core.longpaths", "true");
        await GitDirAsync(partial, cancellationToken, "remote", "add", "--", "origin", repoUrl);
        await GitDirAsync(partial, cancellationToken, "config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*");
        await RemoteAsync(partial, cancellationToken, "fetch", "--quiet", "origin");
        Directory.Move(partial, repository);
        await EnsureExcludedAsync(repository, cancellationToken);
    }

    /// <summary>The factory's Codex skill folders of a step (T-033): written for one session, never committed.</summary>
    public const string SkillFolders = ".agents/skills/factory-*";

    /// <summary>
    /// Agent rules the factory stores for a project (T-036), given to Codex for one session as the file it prefers to
    /// <c>AGENTS.md</c>; never committed.
    /// </summary>
    public const string CodexRulesOverride = "AGENTS.override.md";

    private static async Task EnsureExcludedAsync(string repository, CancellationToken cancellationToken)
    {
        var exclude = Path.Combine(repository, "info", "exclude");
        var existing = File.Exists(exclude) ? await File.ReadAllLinesAsync(exclude, cancellationToken) : [];
        var missing = new[] { $"/{RunFolder}/", $"/{SkillFolders}/", $"/{CodexRulesOverride}" }.Where(l => !existing.Contains(l)).ToList();

        if (missing.Count == 0)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
        await File.AppendAllTextAsync(exclude, $"\n# Dark Factory: never committed\n{string.Join('\n', missing)}\n", cancellationToken);
    }

    /// <summary>The change between two commits as a patch; <paramref name="to"/> null means the worktree's HEAD.</summary>
    public Task<string> DiffAsync(TaskWorkspace workspace, string from, string? to = null, CancellationToken cancellationToken = default) =>
        DiffAsync(workspace, from, to, null, cancellationToken);

    /// <summary>Same, with <paramref name="unified"/> lines of context (0: only the changed lines, for line-level gates).</summary>
    public Task<string> DiffAsync(TaskWorkspace workspace, string from, string? to, int? unified, CancellationToken cancellationToken = default) =>
        _git.RunAsync(workspace.Path,
        [
            "diff", "--no-color", "--no-ext-diff", .. unified is { } lines ? new[] { $"-U{lines.ToString(CultureInfo.InvariantCulture)}" } : [],
            RequireCommit(from), to is null ? "HEAD" : RequireCommit(to), "--", ".", $":(exclude){RunFolder}",
        ], cancellationToken);

    /// <summary>
    /// The change between two commits as a patch without the files in <paramref name="exclude"/> (repository paths,
    /// taken literally): the diff the critic and the judge read without lock or generated files (T-041).
    /// </summary>
    public Task<string> DiffWithoutAsync(TaskWorkspace workspace, string from, string? to, IReadOnlyCollection<string> exclude, CancellationToken cancellationToken = default) =>
        _git.RunAsync(workspace.Path,
        [
            "diff", "--no-color", "--no-ext-diff", RequireCommit(from), to is null ? "HEAD" : RequireCommit(to), "--", ".", $":(exclude){RunFolder}",
            .. exclude.Select(path => $":(exclude,literal){path}"),
        ], cancellationToken);

    /// <summary>
    /// The files changed between <paramref name="from"/> and <paramref name="to"/> (null: HEAD) with their changed
    /// lines and kind of change, renames detected; each file is marked generated when its first lines say so (read at
    /// <paramref name="to"/>). What the risk of a change is assessed from (T-041).
    /// </summary>
    public async Task<IReadOnlyList<ChangedFile>> ChangedFileStatsAsync(
        TaskWorkspace workspace, string from, string? to = null, CancellationToken cancellationToken = default)
    {
        var target = to is null ? "HEAD" : RequireCommit(to);
        string[] range = [RequireCommit(from), target, "--", ".", $":(exclude){RunFolder}"];
        var statuses = Paths(await _git.RunAsync(workspace.Path, ["-c", "core.quotePath=false", "diff", "--name-status", "-z", "-M", .. range], cancellationToken));
        var numbers = Paths(await _git.RunAsync(workspace.Path, ["-c", "core.quotePath=false", "diff", "--numstat", "-z", "-M", .. range], cancellationToken));
        var lines = ParseNumstat(numbers);

        var files = new List<ChangedFile>();
        for (var i = 0; i < statuses.Length;)
        {
            // A rename or copy gives its old and new path; other changes one path.
            var status = statuses[i];
            var width = status.StartsWith('R') || status.StartsWith('C') ? 3 : 2;
            if (i + width > statuses.Length)
            {
                break;
            }

            var path = statuses[i + width - 1];
            var oldPath = width == 3 ? statuses[i + 1] : null;
            i += width;
            var kind = status[0] switch
            {
                'A' or 'C' => DiffChangeKind.Added,
                'D' => DiffChangeKind.Deleted,
                'R' => DiffChangeKind.Renamed,
                _ => DiffChangeKind.Modified,
            };
            var (added, deleted) = lines.GetValueOrDefault(path);
            var generated = kind != DiffChangeKind.Deleted && await IsGeneratedAsync(workspace, to, path, cancellationToken);
            files.Add(new ChangedFile(path, kind, added, deleted, generated, kind == DiffChangeKind.Renamed ? oldPath : null));
        }

        return files;
    }

    /// <summary>Lines added and deleted per path from <c>git diff --numstat -z</c>; binary files count none.</summary>
    internal static Dictionary<string, (int Added, int Deleted)> ParseNumstat(string[] fields)
    {
        var result = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        for (var i = 0; i < fields.Length; i++)
        {
            // A path may hold tabs itself (-z does not quote it): only the first two tabs split.
            var parts = fields[i].Split('\t', 3);
            if (parts.Length < 3)
            {
                continue;
            }

            var added = int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a) ? a : 0;
            var deleted = int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var d) ? d : 0;

            // A rename leaves the path empty and gives the old and the new path as the next two fields.
            string path;
            if (parts[2].Length == 0 && i + 2 < fields.Length)
            {
                path = fields[i + 2];
                i += 2;
            }
            else
            {
                path = parts[2];
            }

            result[path] = (added, deleted);
        }

        return result;
    }

    private async Task<bool> IsGeneratedAsync(TaskWorkspace workspace, string? commit, string path, CancellationToken cancellationToken)
    {
        if (commit is null)
        {
            var file = Path.Combine(workspace.Path, path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(file) || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            using var reader = new StreamReader(file);
            var first = new List<string>();
            while (first.Count < DiffNoise.MarkerLines && await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                first.Add(line);
            }

            return DiffNoise.IsGenerated(first);
        }

        var text = path.StartsWith('-') || path.Contains(':', StringComparison.Ordinal) ? null : await ReadAtAsync(workspace, commit, path, cancellationToken);
        return text is not null && DiffNoise.IsGenerated(text.Split('\n', DiffNoise.MarkerLines + 1).Take(DiffNoise.MarkerLines));
    }

    /// <summary>The files git tracks in the worktree, as repository paths with forward slashes.</summary>
    public async Task<IReadOnlyList<string>> ListFilesAsync(TaskWorkspace workspace, CancellationToken cancellationToken = default) =>
        Paths(await _git.RunAsync(workspace.Path, ["-c", "core.quotePath=false", "ls-files", "-z"], cancellationToken));

    /// <summary>The files changed between <paramref name="from"/> and the worktree's HEAD, without deleted ones.</summary>
    public async Task<IReadOnlyList<string>> ChangedFilesAsync(TaskWorkspace workspace, string from, CancellationToken cancellationToken = default) =>
        Paths(await _git.RunAsync(workspace.Path,
            ["-c", "core.quotePath=false", "diff", "--name-only", "-z", "--diff-filter=d", RequireCommit(from), "HEAD", "--", ".", $":(exclude){RunFolder}"],
            cancellationToken));

    /// <summary>
    /// Every path changed between <paramref name="from"/> and HEAD, deleted ones and both sides of a rename included:
    /// what a policy on paths must see.
    /// </summary>
    public async Task<IReadOnlyList<string>> TouchedPathsAsync(TaskWorkspace workspace, string from, CancellationToken cancellationToken = default) =>
        [.. Paths(await _git.RunAsync(workspace.Path,
            ["-c", "core.quotePath=false", "diff", "--name-only", "-z", "--no-renames", RequireCommit(from), "HEAD", "--", ".", $":(exclude){RunFolder}"],
            cancellationToken)).Distinct(StringComparer.Ordinal)];

    /// <summary>The files of a commit of the project's repository (fetched by <see cref="ResolveBaseAsync"/>).</summary>
    public async Task<IReadOnlyList<string>> ListFilesAtAsync(long projectId, string commit, CancellationToken cancellationToken = default) =>
        Paths(await _git.RunAsync(RepositoryPath(projectId),
            ["-c", "core.quotePath=false", "ls-tree", "-r", "-z", "--name-only", RequireCommit(commit)], cancellationToken));

    /// <summary>The last commit of <paramref name="commit"/>'s history made before <paramref name="at"/>, or null when none was.</summary>
    public async Task<string?> CommitBeforeAsync(long projectId, string commit, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        var result = await _git.TryRunAsync(RepositoryPath(projectId),
            ["rev-list", "-1", $"--before={at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}", RequireCommit(commit)], cancellationToken);
        var found = result.Output.Trim();
        return result.ExitCode == 0 && found.Length > 0 ? found : null;
    }

    /// <summary>The paths changed between two commits of the project's repository, deleted ones included.</summary>
    public async Task<IReadOnlyList<string>> ChangedBetweenAsync(long projectId, string from, string to, CancellationToken cancellationToken = default) =>
        Paths(await _git.RunAsync(RepositoryPath(projectId),
            ["-c", "core.quotePath=false", "diff", "--name-only", "-z", "--no-renames", RequireCommit(from), RequireCommit(to)], cancellationToken));

    /// <summary>A file's content at a commit, or null when the commit has no such file (a directory is not a file).</summary>
    public async Task<string?> ReadAtAsync(TaskWorkspace workspace, string commit, string path, CancellationToken cancellationToken = default)
    {
        if (path.Length == 0 || path.StartsWith('-') || path.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{path}' is not a repository path.", nameof(path));
        }

        var result = await _git.TryRunAsync(workspace.Path, ["cat-file", "blob", $"{RequireCommit(commit)}:{path}"], cancellationToken);
        return result.ExitCode == 0 ? result.Output : null;
    }

    private static string[] Paths(string output) => output.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Fetches and returns the default branch's commit; the caller holds the repository lock.</summary>
    private async Task<string> FetchBaseAsync(string repository, string defaultBranch, CancellationToken cancellationToken)
    {
        await RemoteAsync(repository, cancellationToken, "fetch", "--prune", "--quiet", "origin");
        return await GitDirAsync(repository, cancellationToken, "rev-parse", "--verify", "--end-of-options", $"refs/remotes/origin/{defaultBranch}^{{commit}}");
    }

    private async Task<bool> IsRepositoryAsync(string repository, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(repository))
        {
            return false;
        }

        var result = await _git.TryRunAsync(_root, ["--git-dir", repository, "rev-parse", "--is-bare-repository"], cancellationToken);
        return result.ExitCode == 0 && result.Output.Trim() == "true";
    }

    /// <summary>A complete worktree registered in this repository (not a stray folder or another repository's checkout).</summary>
    private async Task<bool> IsWorktreeOfAsync(string path, string repository, CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(path, ".git")))
        {
            return false;
        }

        var result = await _git.TryRunAsync(path, ["rev-parse", "--path-format=absolute", "--git-common-dir"], cancellationToken);
        return result.ExitCode == 0
            && string.Equals(Path.GetFullPath(result.Output.Trim()).TrimEnd(Path.DirectorySeparatorChar, '/'),
                repository.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }

    private async Task RemoveWorktreeAsync(string repository, string path, CancellationToken cancellationToken)
    {
        // Double --force also removes a locked registration (an add killed while initializing).
        await _git.TryRunAsync(_root, ["--git-dir", repository, "worktree", "remove", "--force", "--force", path], cancellationToken);
        DeleteDirectory(path);
        await GitDirAsync(repository, cancellationToken, "worktree", "prune");
    }

    private async Task<bool> BranchExistsAsync(string repository, string branch, CancellationToken cancellationToken) =>
        (await _git.TryRunAsync(_root, ["--git-dir", repository, "show-ref", "--verify", "--quiet", $"refs/heads/{branch}"], cancellationToken)).ExitCode == 0;

    private async Task<bool> CommitExistsAsync(string repository, string commit, CancellationToken cancellationToken) =>
        (await _git.TryRunAsync(_root, ["--git-dir", repository, "cat-file", "-e", $"{commit}^{{commit}}"], cancellationToken)).ExitCode == 0;

    private Task<string> GitDirAsync(string repository, CancellationToken cancellationToken, params string[] arguments) =>
        _git.RunAsync(_root, ["--git-dir", repository, .. arguments], cancellationToken);

    /// <summary>
    /// What a repository offers before it is connected (T-021): its branches and the one HEAD points to. Throws
    /// <see cref="GitException"/> when the URL cannot be read with the factory's credentials.
    /// </summary>
    public async Task<RemoteRepository> InspectRemoteAsync(string url, CancellationToken cancellationToken = default)
    {
        RequireRemoteUrl(url);
        Directory.CreateDirectory(_root);
        var output = await _git.RunAsync(_root, ["ls-remote", "--symref", url, "HEAD", "refs/heads/*"], _credentials?.ConfigFor(url), cancellationToken);
        string? head = null;
        var branches = new List<string>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // "ref: refs/heads/main\tHEAD" names the default branch; "<sha>\trefs/heads/x" lists the branches.
            if (line.StartsWith("ref: refs/heads/", StringComparison.Ordinal) && line.EndsWith("\tHEAD", StringComparison.Ordinal))
            {
                head = line["ref: refs/heads/".Length..^"\tHEAD".Length];
            }
            else if (line.Split('\t') is [_, var reference] && reference.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                branches.Add(reference["refs/heads/".Length..]);
            }
        }

        return new RemoteRepository(head ?? branches.FirstOrDefault() ?? "", branches);
    }

    /// <summary>
    /// The files of a branch the factory reads when it connects a repository: <c>.factory/</c> (paths relative to it)
    /// and whether <c>AGENTS.md</c> is in the root. Fetches one commit into a scratch repository that is removed after.
    /// </summary>
    /// <param name="readFactoryFiles">Read the contents of <c>.factory/</c> (to import it); otherwise only the paths are listed and the contents are empty.</param>
    /// <param name="maxFileBytes">A file under <c>.factory/</c> larger than this is refused with <see cref="InvalidDataException"/>.</param>
    public async Task<RemoteSnapshot> ReadRemoteAsync(
        string url, string branch, bool readFactoryFiles = true, long maxFileBytes = 256 * 1024, CancellationToken cancellationToken = default)
    {
        RequireRemoteUrl(url);
        await RequireBranchNameAsync(branch, cancellationToken);
        var scratch = Path.Combine(_root, "inspect", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            await _git.RunAsync(scratch, ["init", "--bare", "--quiet", "."], cancellationToken);
            await _git.RunAsync(scratch, ["fetch", "--quiet", "--depth", "1", url, $"refs/heads/{branch}"], _credentials?.ConfigFor(url), cancellationToken);
            var commit = (await _git.RunAsync(scratch, ["rev-parse", "--verify", "FETCH_HEAD^{commit}"], cancellationToken)).Trim();
            // "<mode> <type> <object> <size>\t<path>" per entry; the size keeps a large file out of memory.
            var listing = await _git.RunAsync(scratch, ["-c", "core.quotePath=false", "ls-tree", "-r", "-z", "-l", commit], cancellationToken);
            var entries = listing.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(e => e.Split('\t', 2))
                .Where(e => e.Length == 2)
                .Select(e => (Path: e[1], Size: long.TryParse(e[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1], out var size) ? size : 0))
                .ToList();
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (path, size) in entries.Where(e => e.Path.StartsWith(".factory/", StringComparison.Ordinal)))
            {
                if (readFactoryFiles && size > maxFileBytes)
                {
                    throw new InvalidDataException($"'{path}' is larger than {maxFileBytes} bytes.");
                }

                files[path[".factory/".Length..]] = readFactoryFiles ? await _git.RunAsync(scratch, ["show", $"{commit}:{path}"], cancellationToken) : "";
            }

            return new RemoteSnapshot(commit, files, entries.Any(e => e.Path == "AGENTS.md"));
        }
        finally
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(scratch, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(scratch, recursive: true);
            }
            catch (IOException)
            {
                // A scratch folder left behind is harmless; the next inspection uses a new one.
            }
        }
    }

    /// <summary>A repository URL the factory passes to git: never an option, never a transport git would run a command for.</summary>
    private static void RequireRemoteUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.StartsWith('-') || url.Contains("::", StringComparison.Ordinal) || url.Any(char.IsControl))
        {
            throw new ArgumentException($"'{url}' is not a repository URL.", nameof(url));
        }
    }

    /// <summary>A git command that talks to origin, with the credentials for origin's URL as the repository has it.</summary>
    private async Task<string> RemoteAsync(string repository, CancellationToken cancellationToken, params string[] arguments)
    {
        var url = await RemoteUrlAsync(repository, cancellationToken);
        var config = url is null ? null : _credentials?.ConfigFor(url);
        return await _git.RunAsync(_root, ["--git-dir", repository, .. arguments], config, cancellationToken);
    }

    /// <summary>Same as <see cref="RemoteAsync"/>, with the exit code instead of an exception.</summary>
    private async Task<GitResult> TryRemoteAsync(string repository, CancellationToken cancellationToken, params string[] arguments)
    {
        var url = await RemoteUrlAsync(repository, cancellationToken);
        var config = url is null ? null : _credentials?.ConfigFor(url);
        return await _git.TryRunAsync(_root, ["--git-dir", repository, .. arguments], config, cancellationToken);
    }

    private async Task<string?> RemoteUrlAsync(string repository, CancellationToken cancellationToken)
    {
        var result = await _git.TryRunAsync(_root, ["--git-dir", repository, "config", "--get", "remote.origin.url"], cancellationToken);
        return result.ExitCode == 0 ? result.Output.Trim() : null;
    }

    /// <summary>A branch name from the project settings: a valid ref name, never an option or a revision expression.</summary>
    private async Task RequireBranchNameAsync(string branch, CancellationToken cancellationToken)
    {
        var result = await _git.TryRunAsync(_root, ["check-ref-format", $"refs/heads/{branch}"], cancellationToken);
        if (branch.StartsWith('-') || result.ExitCode != 0)
        {
            throw new ArgumentException($"'{branch}' is not a valid branch name.", nameof(branch));
        }
    }

    private static string RequireCommit(string commit) =>
        CommitPattern().IsMatch(commit) ? commit : throw new ArgumentException($"'{commit}' is not a commit id.", nameof(commit));

    private Task<IAsyncDisposable> LockRepositoryAsync(long projectId, CancellationToken cancellationToken) =>
        LockAsync($"repo-{Id(projectId)}", cancellationToken);

    private async Task<IAsyncDisposable> LockAsync(string name, CancellationToken cancellationToken)
    {
        var locks = Path.Combine(_root, "locks");
        Directory.CreateDirectory(locks);
        return await RepositoryLock.AcquireAsync(Path.Combine(locks, name + ".lock"), _options.LockTimeout, cancellationToken);
    }

    private async Task<IAsyncDisposable?> TryLockAsync(string name)
    {
        var locks = Path.Combine(_root, "locks");
        Directory.CreateDirectory(locks);
        return await RepositoryLock.TryAcquireAsync(Path.Combine(locks, name + ".lock"));
    }

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Deletes a folder even when git made files read-only (packs on Windows). Links and junctions are not followed:
    /// clearing attributes stops at them, and deleting removes the link, not its target.
    /// </summary>
    public static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        foreach (var file in Directory.EnumerateFiles(path, "*", options))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }

    [GeneratedRegex("^[0-9a-f]{40}([0-9a-f]{24})?$")]
    private static partial Regex CommitPattern();
}
