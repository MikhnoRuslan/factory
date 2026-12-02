using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Domain.Memory;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Workspace;
using Json.Schema;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.AgentRunner.Memory;

/// <summary>Finds contradicting and near-duplicate pairs among a project's active facts.</summary>
public interface IMemoryLintModel
{
    Task<IReadOnlyList<LintPair>> FindAsync(long projectId, IReadOnlyList<MemoryFact> active, CancellationToken cancellationToken);
}

/// <summary>The lint model as a Haiku session (ADR-0018); its tokens count for the project.</summary>
public sealed class AgentLintModel(MemorySession session, MemoryOptions options) : IMemoryLintModel
{
    private static readonly string Instructions = Steps.StepContracts.Resource("Prompts.memory_lint.md");
    private static readonly string Schema = Steps.StepContracts.Resource("Schemas.memory_lint.schema.json");
    private static readonly JsonSchema Parsed = JsonSchema.FromText(Schema);

    public async Task<IReadOnlyList<LintPair>> FindAsync(long projectId, IReadOnlyList<MemoryFact> active, CancellationToken cancellationToken)
    {
        if (active.Count < 2)
        {
            return [];
        }

        // More facts than the model sees: a different sample each pass, so no pair stays unseen for good.
        var shown = active.Count <= options.MaxFacts ? active : [.. active.OrderBy(_ => Random.Shared.Next()).Take(options.MaxFacts)];
        var output = await session.RunAsync("lint", Instructions, BuildMessage(shown), Schema, Parsed,
            new MemoryAccount(null, projectId), cancellationToken);
        return output is { } answer ? Read(answer) : [];
    }

    public static string BuildMessage(IReadOnlyList<MemoryFact> facts)
    {
        var items = new JsonArray([.. facts.Select(f => (JsonNode)new JsonObject
        {
            ["id"] = FactIds.Format(f.Id),
            ["type"] = MemoryMarkdown.TypeName(f.Type),
            ["area"] = f.Area,
            ["text"] = f.Text,
            ["scope"] = new JsonArray([.. f.Scope.Select(p => (JsonNode)p)]),
        })]);
        var json = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        return new StringBuilder("Check the facts below as your instructions say.\n\n## Active facts\n\n```json\n")
            .Append(items.ToJsonString(json)).Append("\n```\n").ToString();
    }

    public static IReadOnlyList<LintPair> Read(JsonElement output) =>
        [.. output.GetProperty("pairs").EnumerateArray()
            .Select(p => (Kind: Str(p, "kind"), Fact: FactIds.Parse(Str(p, "fact_id")), Other: FactIds.Parse(Str(p, "other_id")), Note: Str(p, "note") ?? ""))
            .Where(p => p.Fact is not null && p.Other is not null && p.Kind is "contradiction" or "duplicate")
            .Select(p => new LintPair(p.Kind == "contradiction" ? LintPairKind.Contradiction : LintPairKind.Duplicate, p.Fact!.Value, p.Other!.Value, p.Note))];

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

public sealed record LintResult(int Checked, int Flagged);

/// <summary>
/// The memory lint of a project (ADR-0018): by code against the default branch fetched now (gone paths, scope files that
/// changed a lot, facts unused for half a year), then by the model over what is still active (contradictions, near
/// duplicates). Flagged facts become <c>stale</c>; the pass is logged. While Claude is paused by its limit, the model
/// part is skipped. One pass per project at a time.
/// </summary>
public sealed partial class MemoryLinter(
    MemoryRepository memory,
    ProjectRepository projects,
    WorkspaceManager git,
    IMemoryLintModel model,
    SubscriptionLimits limits,
    TimeProvider time,
    ILogger<MemoryLinter> logger)
{
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _running = new();

    /// <summary>Null when the project does not exist.</summary>
    public async Task<LintResult?> LintAsync(long projectId, CancellationToken cancellationToken)
    {
        var project = await projects.GetAsync(projectId, cancellationToken);
        if (project is null)
        {
            return null;
        }

        var gate = _running.GetOrAdd(projectId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var active = (await memory.ListAsync(projectId, cancellationToken)).Where(f => f.Status == FactStatus.Active).ToList();
            var flags = new List<LintFlag>();
            if (active.Count > 0)
            {
                var head = await git.ResolveBaseAsync(projectId, project.RepoUrl, project.DefaultBranch, cancellationToken);
                var files = (await git.ListFilesAtAsync(projectId, head, cancellationToken)).ToHashSet(StringComparer.Ordinal);
                var changes = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
                var now = time.GetUtcNow();
                foreach (var fact in active)
                {
                    var before = await git.CommitBeforeAsync(projectId, head, MemoryLintRules.Since(fact), cancellationToken);
                    HashSet<string>? changed = null;
                    if (before is not null && !changes.TryGetValue(before, out changed))
                    {
                        changed = before == head ? [] : (await git.ChangedBetweenAsync(projectId, before, head, cancellationToken)).ToHashSet(StringComparer.Ordinal);
                        changes[before] = changed;
                    }

                    if (MemoryLintRules.Check(fact, files, changed, now) is { } reason)
                    {
                        flags.Add(new LintFlag(fact.Id, reason));
                    }
                }

                flags.AddRange(await ModelFlagsAsync(projectId, [.. active.Where(f => flags.All(x => x.FactId != f.Id))], cancellationToken));
            }

            var versions = active.ToDictionary(f => f.Id, f => f.Version);
            var flagged = await memory.LintedAsync(projectId, active.Count, [.. flags.Select(f => f with { Version = versions[f.FactId] })], cancellationToken);
            LogLinted(projectId, active.Count, flagged);
            return new LintResult(active.Count, flagged);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IReadOnlyList<LintFlag>> ModelFlagsAsync(long projectId, IReadOnlyList<MemoryFact> active, CancellationToken cancellationToken)
    {
        if (active.Count < 2)
        {
            return [];
        }

        if ((await limits.PausedExecutorsAsync(cancellationToken)).Contains(Executor.Claude))
        {
            LogModelSkipped(projectId, "Claude is paused by its subscription limit");
            return [];
        }

        try
        {
            var pairs = await model.FindAsync(projectId, active, cancellationToken);
            return MemoryLintRules.Flags(pairs, active.Select(f => f.Id).ToHashSet());
        }
        catch (CuratorUnavailableException e)
        {
            LogModelSkipped(projectId, e.Message);
            return [];
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Memory lint of project {ProjectId}: {Checked} facts checked, {Flagged} flagged")]
    private partial void LogLinted(long projectId, int @checked, int flagged);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Memory lint of project {ProjectId} ran without the model: {Reason}")]
    private partial void LogModelSkipped(long projectId, string reason);
}

/// <summary>Runs the memory lint of each project on its profile's schedule (<c>memory.lint</c>: daily, weekly, manual).</summary>
public sealed partial class MemoryLintWorker(
    MemoryLinter linter,
    MemoryRepository memory,
    ProjectRepository projects,
    ProfileRepository profiles,
    MemoryOptions options,
    TimeProvider time,
    ILogger<MemoryLintWorker> logger) : BackgroundService
{
    /// <summary>One pass: lints the projects whose lint is due. Returns how many it linted.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var linted = 0;
        foreach (var project in await projects.ListAsync(cancellationToken))
        {
            try
            {
                var stored = await profiles.GetCurrentAsync(project.Id, cancellationToken);
                var schedule = stored is null ? null : ProfileLoader.FromJson(stored.ProfileJson).Profile?.Memory.Lint;
                if (Period(schedule) is not { } period
                    || (await memory.LastLintAsync(project.Id, cancellationToken) is { } last && time.GetUtcNow() - last < period)
                    || !(await memory.ListAsync(project.Id, cancellationToken)).Any(f => f.Status == FactStatus.Active))
                {
                    continue;
                }

                await linter.LintAsync(project.Id, cancellationToken);
                linted++;
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                LogLintFailed(project.Id, e);
            }
        }

        return linted;
    }

    public static TimeSpan? Period(MemoryLint? schedule) => schedule switch
    {
        MemoryLint.Daily => TimeSpan.FromDays(1),
        MemoryLint.Weekly => TimeSpan.FromDays(7),
        _ => null,
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnceAsync(stoppingToken);
            await Task.Delay(options.LintInterval, time, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Memory lint of project {ProjectId} failed; will retry")]
    private partial void LogLintFailed(long projectId, Exception exception);
}
