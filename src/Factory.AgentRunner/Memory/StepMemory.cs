using System.Globalization;
using System.Text.Json;
using Factory.Data;
using Factory.Domain.Memory;
using Factory.Workspace;

namespace Factory.AgentRunner.Memory;

/// <summary>
/// What a step's answer says about project memory (ADR-0018): <c>learnings</c> become candidates for the curator with
/// only the evidence that held up; a <c>contradiction</c> with evidence flags the fact; <c>memory_cited</c> is counted
/// for the facts of the task's project. Evidence is checked while the step's worktree is still there, against the
/// step's commit; the result is saved in the transaction that completes the step.
/// </summary>
public sealed class StepMemory(WorkspaceManager git, AgentRunnerOptions options)
{
    /// <summary>More than this many learnings from one step are not read: a step is not a knowledge dump.</summary>
    public const int MaxLearnings = 20;

    public async Task<StepLearnings> ReadAsync(StepContext context, JsonElement answer, CancellationToken cancellationToken)
    {
        var claim = context.Claim;
        var commit = await git.HeadAsync(context.Workspace, cancellationToken);
        var verifier = EvidenceVerifier.AtCommit(git, context.Workspace, commit, context.Task, Logs(claim), context.Project.RepoUrl);
        return await ReadAsync(verifier, context, answer, cancellationToken);
    }

    private static async Task<StepLearnings> ReadAsync(EvidenceVerifier verifier, StepContext context, JsonElement answer, CancellationToken cancellationToken)
    {
        var claim = context.Claim;
        var source = new FactSource(FactSourceKind.Agent, context.Task.Id, claim.Step.Kind);
        var candidates = new List<NewCandidate>();
        var contradictions = new List<StepContradiction>();
        foreach (var learning in Items(answer, "learnings").Take(MaxLearnings))
        {
            var verified = await verifier.VerifyAsync(Evidence(learning), cancellationToken);
            var area = Str(learning, "area") ?? "";
            var text = Str(learning, "text") ?? "";
            if (Str(learning, "kind") == "contradiction")
            {
                var factId = FactIds.Parse(Str(learning, "fact_id"));
                var note = Str(learning, "note") is { Length: > 0 } n ? n : text;
                if (factId is null || note.Length == 0)
                {
                    continue;
                }

                if (verified.Count > 0)
                {
                    contradictions.Add(new StepContradiction(factId.Value, note));
                    continue;
                }

                // Not backed by anything that held up: logged as a dropped guess, the fact stays as it is.
                candidates.Add(new NewCandidate(source, null, area.Length > 0 ? area : "Memory",
                    $"{FactIds.Format(factId.Value)} is contradicted: {note}", [], [], claim.StepRunId));
                continue;
            }

            if (text.Length == 0)
            {
                continue;
            }

            candidates.Add(new NewCandidate(source, ParseType(Str(learning, "type")), area.Length > 0 ? area : "General", text,
                Strings(learning, "scope"), verified, claim.StepRunId));
        }

        var cited = Items(answer, "memory_cited")
            .Select(c => c.ValueKind == JsonValueKind.String ? FactIds.Parse(c.GetString()) : null)
            .OfType<long>()
            .Distinct()
            .ToList();
        return new StepLearnings(candidates, contradictions, cited);
    }

    /// <summary>The raw logs of the step's attempt: the run, its rerun, the sessions of a two-plan Planning.</summary>
    private string[] Logs(Factory.Data.Queue.ClaimedStep claim)
    {
        var folder = Path.Combine(options.DataDirectory, "logs", claim.TaskId.ToString(CultureInfo.InvariantCulture));
        var attempt = string.Create(CultureInfo.InvariantCulture, $"{claim.StepRunId}-{claim.Attempt}");
        return Directory.Exists(folder)
            ? [.. Directory.GetFiles(folder, attempt + "*.jsonl.gz").Where(f => Path.GetFileName(f) is var name
                && (name == attempt + ".jsonl.gz" || name.StartsWith(attempt + "-", StringComparison.Ordinal)))]
            : [];
    }

    private static JsonElement[] Items(JsonElement answer, string name) =>
        answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array
            ? [.. items.EnumerateArray()]
            : [];

    private static List<Evidence> Evidence(JsonElement learning) =>
        [.. Items(learning, "evidence")
            .Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => (Kind: Str(e, "kind"), Ref: Str(e, "ref"), Quote: Str(e, "quote")))
            .Where(e => e.Ref is not null)
            .Select(e => new Evidence(e.Kind switch
            {
                "code" => EvidenceKind.Code,
                "ticket" => EvidenceKind.Ticket,
                "log" => EvidenceKind.Log,
                "doc" => EvidenceKind.Doc,
                // An agent cannot claim a human or a PR comment: those come from the factory's own records.
                _ => EvidenceKind.Human,
            }, e.Ref!, e.Quote))
            .Where(e => e.Kind != EvidenceKind.Human)];

    private static FactType? ParseType(string? type) => type is null ? null : MemoryMarkdown.ParseType(type);

    private static List<string> Strings(JsonElement element, string name) =>
        [.. Items(element, name).Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!.Trim()).Where(s => s.Length > 0)];

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim()
            : null;
}
