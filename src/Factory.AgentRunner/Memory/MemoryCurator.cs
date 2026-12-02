using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.AgentRunner.Agents;
using Factory.Data;
using Factory.Domain.Memory;
using Factory.Domain.Pipeline;
using Json.Schema;

namespace Factory.AgentRunner.Memory;

/// <summary>A memory model (the curator, lint) could not answer now: a limit, a failed session. The work waits for the next pass.</summary>
public sealed class CuratorUnavailableException(string message) : Exception(message);

/// <summary>Files a task's candidates: one decision per candidate, in their order; a candidate it could not file is dropped.</summary>
public interface IMemoryCurator
{
    Task<IReadOnlyList<CuratorDecision>> CurateAsync(
        long taskId, IReadOnlyList<MemoryCandidate> candidates, IReadOnlyList<MemoryFact> active, CancellationToken cancellationToken);
}

public sealed record MemoryOptions
{
    public bool Enabled { get; init; } = true;

    /// <summary>How often ended tasks are looked for.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The curator's model (ADR-0018: Haiku), as profiles write model names.</summary>
    public string CuratorModel { get; init; } = "haiku-5.5";

    public TimeSpan CuratorTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Active facts shown to the curator to find duplicates and contradictions in, the most cited first.</summary>
    public int MaxFacts { get; init; } = 400;

    /// <summary>Candidates given to the curator at once; the rest of a task's wait for the next pass.</summary>
    public int MaxCandidates { get; init; } = 30;

    /// <summary>How often projects are looked at for a lint that is due by their profile's schedule.</summary>
    public TimeSpan LintInterval { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>
/// The curator as a Claude session (ADR-0018: Haiku, after the task, no effect on its route or outcome). It works on
/// the data in its prompt only: an empty folder, read-only tools. Its instructions are the system prompt and the
/// candidates and facts the message, so what a task wrote cannot pose as an instruction. A candidate the answer leaves
/// out is asked about once more, then dropped. Its tokens count for the task without a step.
/// </summary>
public sealed class AgentCurator(MemorySession session)
    : IMemoryCurator
{
    private static readonly string Prompt = Steps.StepContracts.Resource("Prompts.curator.md");
    private static readonly string Schema = Steps.StepContracts.Resource("Schemas.curator.schema.json");
    private static readonly JsonSchema Parsed = JsonSchema.FromText(Schema);

    private const int Attempts = 2;

    public async Task<IReadOnlyList<CuratorDecision>> CurateAsync(
        long taskId, IReadOnlyList<MemoryCandidate> candidates, IReadOnlyList<MemoryFact> active, CancellationToken cancellationToken)
    {
        var decisions = new CuratorDecision?[candidates.Count];
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var missing = Enumerable.Range(0, candidates.Count).Where(i => decisions[i] is null).ToList();
            if (missing.Count == 0)
            {
                break;
            }

            var answered = await AskAsync(taskId, [.. missing.Select(i => candidates[i])], active, cancellationToken);
            for (var i = 0; i < missing.Count; i++)
            {
                decisions[missing[i]] = answered[i];
            }
        }

        return [.. decisions.Select(d => d ?? new CuratorDecision(CuratorVerdict.Drop))];
    }

    private async Task<IReadOnlyList<CuratorDecision?>> AskAsync(
        long taskId, IReadOnlyList<MemoryCandidate> candidates, IReadOnlyList<MemoryFact> active, CancellationToken cancellationToken)
    {
        // An answer off the schema files nothing: the candidates are asked about again, then dropped.
        var output = await session.RunAsync("curator", Prompt, BuildPrompt(candidates, active), Schema, Parsed,
            new MemoryAccount(taskId, candidates[0].ProjectId), cancellationToken);
        return output is { } answer ? Read(answer, candidates.Count) : new CuratorDecision?[candidates.Count];
    }

    /// <summary>The curator's answer by candidate; null for a candidate it left out or answered more than once.</summary>
    public static IReadOnlyList<CuratorDecision?> Read(JsonElement output, int count)
    {
        var decisions = new CuratorDecision?[count];
        var answers = new int[count];
        foreach (var item in output.GetProperty("decisions").EnumerateArray())
        {
            if (!item.GetProperty("candidate").TryGetInt32(out var index) || index < 1 || index > count)
            {
                continue;
            }

            if (++answers[index - 1] > 1)
            {
                decisions[index - 1] = null;
                continue;
            }

            string? Str(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var verdict = Str("verdict") switch
            {
                "new" => CuratorVerdict.New,
                "duplicate_of" => CuratorVerdict.DuplicateOf,
                "contradicts" => CuratorVerdict.Contradicts,
                _ => CuratorVerdict.Drop,
            };
            var scope = item.TryGetProperty("scope", out var s) && s.ValueKind == JsonValueKind.Array
                ? s.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : null;
            decisions[index - 1] = new CuratorDecision(verdict, Str("type") is { } type ? MemoryMarkdown.ParseType(type) : null,
                Str("area"), Str("text"), scope, FactIds.Parse(Str("fact_id")), Str("note"));
        }

        return decisions;
    }

    /// <summary>The curator's instructions, given as its system prompt.</summary>
    public static string Instructions => Prompt;

    /// <summary>The message: the active facts and the candidates, as data.</summary>
    public static string BuildPrompt(IReadOnlyList<MemoryCandidate> candidates, IReadOnlyList<MemoryFact> active)
    {
        var facts = new JsonArray([.. active.Select(f => (JsonNode)new JsonObject
        {
            ["id"] = FactIds.Format(f.Id),
            ["type"] = MemoryMarkdown.TypeName(f.Type),
            ["area"] = f.Area,
            ["text"] = f.Text,
            ["scope"] = new JsonArray([.. f.Scope.Select(p => (JsonNode)p)]),
        })]);
        var items = new JsonArray([.. candidates.Select((c, i) => (JsonNode)new JsonObject
        {
            ["candidate"] = i + 1,
            ["source"] = DbValues.FactSourceKind.ToDb(c.Source.Kind),
            ["type"] = c.Type is { } type ? MemoryMarkdown.TypeName(type) : null,
            ["area"] = c.Area,
            ["text"] = c.Text,
            ["scope"] = new JsonArray([.. c.Scope.Select(p => (JsonNode)p)]),
            ["evidence"] = JsonNode.Parse(MemoryRepository.WriteEvidence(c.Evidence)),
        })]);
        var options = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        return new StringBuilder("File the candidates below as your instructions say.\n")
            .Append("\n## Active facts\n\n```json\n").Append(facts.ToJsonString(options)).Append("\n```\n")
            .Append("\n## Candidates\n\n```json\n").Append(items.ToJsonString(options)).Append("\n```\n")
            .ToString();
    }
}
