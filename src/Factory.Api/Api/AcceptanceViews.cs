using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Domain;
using Factory.Domain.Pipeline;

namespace Factory.Api.Api;

/// <summary>
/// An acceptance report (ADR-0011) as the task screen shows it: the build, each test gate, coverage, survivors, the
/// security scanners and the security review that ran on the accepted change.
/// </summary>
public static class AcceptanceViews
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["build"] = "Build",
        ["unit"] = "Unit tests",
        ["integration"] = "Integration tests",
        ["property"] = "Property tests",
        ["lint"] = "Lint",
        ["coverage"] = "New-line coverage",
        ["mutation"] = "Mutation score",
        ["integrity"] = "Test integrity",
        ["regression"] = "Bug reproduced by a test",
        ["sast"] = "SAST",
        ["sca"] = "Dependencies (SCA)",
        ["secrets"] = "Secrets",
        ["policies"] = "Project policies",
        ["security_review"] = "Security review",
    };

    private static readonly HashSet<string> SecurityKinds = new(StringComparer.Ordinal) { "sast", "sca", "secrets", "policies" };

    /// <param name="review">The security review step that ran after this acceptance run, if it finished.</param>
    public static AcceptanceReportDto ToDto(AcceptanceReportRow row, StepRun? review = null)
    {
        var report = JsonNode.Parse(row.ReportJson) as JsonObject ?? [];
        var gates = new List<GateDto>();

        // The build is part of preparing the environment, not a gate of its own in the report.
        var preparation = report["preparation"] as JsonObject;
        var prepared = Text(preparation, "status");
        var buildSeconds = (preparation?["build"] as JsonArray)?.OfType<JsonObject>().Sum(c => Number(c, "duration_s")) ?? 0;
        gates.Add(new GateDto("build", Names["build"], "build", prepared == "ready" ? "pass" : "fail", buildSeconds,
            prepared == "ready" ? "" : Text(preparation, "error") ?? prepared ?? ""));

        var escaped = new List<EscapedMutantDto>();
        foreach (var gate in (report["gates"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var kind = Text(gate, "kind") ?? "";
            var known = (gate["known_failures"] as JsonArray)?.Count ?? 0;
            var status = Text(gate, "status") switch
            {
                "failed" => "fail",
                "passed" when known > 0 => "baseline",
                "passed" => "pass",
                _ => "skipped",
            };
            var findings = (gate["findings"] as JsonArray ?? []).OfType<JsonObject>().Select(f => new FindingDto(
                Text(f, "rule") ?? "", Text(f, "severity") ?? "medium", Text(f, "message") ?? "", Text(f, "path"), Line(f), Text(f, "package"),
                Flag(f, "blocking"), Flag(f, "known"))).ToList();
            gates.Add(new GateDto(kind, Names.GetValueOrDefault(kind, kind), SecurityKinds.Contains(kind) ? "security" : "tests", status,
                Number(gate, "duration_s"), Text(gate, "summary") ?? "", findings.Count > 0 ? findings : null));
            escaped.AddRange((gate["escaped_mutants"] as JsonArray ?? []).OfType<JsonObject>().Select(m => new EscapedMutantDto(
                Text(m, "path") ?? "", (int)Number(m, "line"), Text(m, "mutator") ?? "", Text(m, "replacement") ?? "")));
        }

        if (review is { ResultJson: { } json })
        {
            gates.Add(SecurityReview(review, JsonNode.Parse(json) as JsonObject ?? []));
        }

        return new AcceptanceReportDto(
            TaskViews.Id(row.TaskId), row.Iteration, gates, (double)(row.NewLineCoverage ?? 0), (double)(row.MutationScore ?? 0), escaped);
    }

    /// <summary>The finished security review that checked the change of this acceptance run: the first one after it.</summary>
    public static StepRun? ReviewOf(AcceptanceReportRow row, IEnumerable<StepRun> runs) =>
        runs.Where(r => r.Id > row.StepRunId).OrderBy(r => r.Id)
            .TakeWhile(r => r.Step.Kind != StepKind.Acceptance)
            .FirstOrDefault(r => r.Step == StepRef.SecurityReview && r.Status == StepRunStatus.Succeeded);

    private static GateDto SecurityReview(StepRun review, JsonObject result)
    {
        var findings = (result["findings"] as JsonArray ?? []).OfType<JsonObject>().Select(f => new FindingDto(
            Text(f, "category") ?? "", Text(f, "severity") ?? "medium", Text(f, "text") ?? "", Text(f, "file"), Line(f), null,
            Flag(f, "blocking"), !Flag(f, "introduced"), Flag(f, "needs_decision"))).ToList();
        var seconds = review is { StartedAt: { } start, FinishedAt: { } end } ? (end - start).TotalSeconds : 0;
        return new GateDto("security_review", Names["security_review"], "security", review.Verdict == "fail" ? "fail" : "pass",
            Math.Round(seconds, 1), Text(result, "summary") ?? "", findings.Count > 0 ? findings : null);
    }

    private static string? Text(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double Number(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<double>(out var number) ? number : 0;

    private static int? Line(JsonObject node) => node["line"] is JsonValue value && value.TryGetValue<int>(out var line) ? line : null;

    private static bool Flag(JsonObject node, string name) => node[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}
