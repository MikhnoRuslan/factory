using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Memory;
using Factory.Domain.Pipeline;
using Factory.Workspace;

namespace Factory.AgentRunner.Memory;

/// <summary>
/// Gives a step its project memory (ADR-0018, T-032): writes <c>.factory-run/memory/</c> from the project's active
/// facts, picked by the files of the approved plan and of the change so far, and records the receipt. A rerun of the
/// step gets the snapshot it was given the first time.
/// </summary>
public sealed class MemoryContext(MemoryRepository memory, HumanActionRepository steps, WorkspaceManager git)
{
    public const string Folder = WorkspaceManager.RunFolder + "/memory";

    public async Task<MemoryPackage> WriteAsync(StepContext context, CancellationToken cancellationToken)
    {
        var claim = context.Claim;
        var snapshot = await memory.SnapshotAsync(claim.StepRunId, cancellationToken);
        var facts = snapshot is null
            ? await memory.ListAsync(context.Project.Id, cancellationToken)
            : [.. snapshot.Select(f => f with { Status = FactStatus.Active })];
        // A snapshot was within the budget when it was given: it is given whole again, not cut by today's ranking.
        var budget = snapshot is null ? context.Profile.Memory.BudgetTokens : int.MaxValue / MemoryPackages.CharsPerToken;
        var package = MemoryPackages.Build(facts, claim.Step.Kind, await PathsAsync(context, cancellationToken), budget);

        var folder = Path.Combine(context.Workspace.Path, WorkspaceManager.RunFolder, "memory");
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        foreach (var file in package.Files)
        {
            var path = Path.Combine(folder, file.Name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, file.Content, cancellationToken);
        }

        if (snapshot is null)
        {
            await memory.GiveAsync(context.Task.Id, claim.StepRunId, package.Given, cancellationToken);
        }

        return package;
    }

    /// <summary>The files the task is about: those of the approved plan and those the change touched so far, deleted ones included.</summary>
    private async Task<IReadOnlyCollection<string>> PathsAsync(StepContext context, CancellationToken cancellationToken)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);

        // A plan being written again was rejected: its files are not the task's.
        var plan = context.Claim.Step.Kind is StepKind.Refinement or StepKind.Planning
            ? null
            : (await steps.ListStepRunsAsync(context.Task.Id, cancellationToken))
                .LastOrDefault(r => r.Step == StepRef.Planning && r.Status == StepRunStatus.Succeeded && r.ResultJson is not null);
        if (plan is not null && JsonNode.Parse(plan.ResultJson!)?["files"] is JsonArray files)
        {
            foreach (var file in files)
            {
                if (file is JsonValue value && value.TryGetValue<string>(out var path) && ScopeGlob.Normalize(path) is { Length: > 0 } normalized)
                {
                    paths.Add(normalized);
                }
            }
        }

        foreach (var changed in await git.TouchedPathsAsync(context.Workspace, context.Workspace.BaseCommit, cancellationToken))
        {
            paths.Add(changed);
        }

        return paths;
    }
}
