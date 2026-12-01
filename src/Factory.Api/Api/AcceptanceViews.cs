using System.Text.Json.Nodes;
using Factory.Data;

namespace Factory.Api.Api;

/// <summary>An acceptance report (ADR-0011) as the task screen shows it: the build, each test gate, coverage, survivors.</summary>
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
    };

    public static AcceptanceReportDto ToDto(AcceptanceReportRow row)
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
            gates.Add(new GateDto(kind, Names.GetValueOrDefault(kind, kind), "tests", status, Number(gate, "duration_s"), Text(gate, "summary") ?? ""));
            escaped.AddRange((gate["escaped_mutants"] as JsonArray ?? []).OfType<JsonObject>().Select(m => new EscapedMutantDto(
                Text(m, "path") ?? "", (int)Number(m, "line"), Text(m, "mutator") ?? "", Text(m, "replacement") ?? "")));
        }

        return new AcceptanceReportDto(
            TaskViews.Id(row.TaskId), row.Iteration, gates, (double)(row.NewLineCoverage ?? 0), (double)(row.MutationScore ?? 0), escaped);
    }

    private static string? Text(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double Number(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<double>(out var number) ? number : 0;
}
