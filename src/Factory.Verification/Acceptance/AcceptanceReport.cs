using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Verification.Gates;

namespace Factory.Verification.Acceptance;

/// <summary>
/// The result of one acceptance run (ADR-0011): the verdict, how the environment was prepared, the baseline and every
/// gate. Stored as JSON in <c>acceptance_reports</c>; the same JSON is the fix's context package file
/// (<c>acceptance.json</c>), and <see cref="Markdown"/> goes into the UI and the pull request description.
/// </summary>
public sealed record AcceptanceReport(
    int Iteration,
    string Commit,
    string BaseCommit,
    PreparedEnvironment Preparation,
    Baseline? Baseline,
    IReadOnlyList<GateResult> Gates)
{
    /// <summary>Output kept per command or gate in the report: the end, where tools say what failed.</summary>
    public const int MaxOutputChars = 6_000;

    /// <summary>Failed tests listed per gate; the rest is counted.</summary>
    public const int MaxListed = 100;

    /// <summary>
    /// Accepted only when the environment was ready and no gate failed. A gate without a command (not configured) or
    /// turned off does not block, and the report says so.
    /// </summary>
    public bool Passed => Preparation.Status == PreparationStatus.Ready && Gates.All(g => g.Status != GateStatus.Failed);

    public double? Coverage => Gates.FirstOrDefault(g => g.Kind == GateKind.Coverage)?.Score;

    public double? MutationScore => Gates.FirstOrDefault(g => g.Kind == GateKind.Mutation)?.Score;

    public string Summary
    {
        get
        {
            if (Preparation.Status != PreparationStatus.Ready)
            {
                return Preparation.Error ?? Preparation.Status.ToString();
            }

            var failed = Gates.Where(g => g.Status == GateStatus.Failed).Select(g => AcceptanceGates.Name(g.Kind)).ToList();
            return failed.Count == 0 ? "All gates passed." : $"Failed: {string.Join(", ", failed)}.";
        }
    }

    public string ToJson()
    {
        var report = new JsonObject
        {
            ["iteration"] = Iteration,
            ["commit"] = Commit,
            ["base_commit"] = BaseCommit,
            ["passed"] = Passed,
            ["summary"] = Summary,
            ["preparation"] = new JsonObject
            {
                ["status"] = Snake(Preparation.Status.ToString()),
                ["error"] = Preparation.Error is null ? null : Clean(Preparation.Error),
                ["restore"] = Commands(Preparation.Restore),
                ["build"] = Commands(Preparation.Build),
            },
            ["baseline"] = Baseline is null ? null : new JsonObject { ["commit"] = Baseline.Commit, ["error"] = Baseline.Error },
            ["gates"] = new JsonArray([.. Gates.Select(Gate)]),
            ["markdown"] = Markdown(),
        };
        return report.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    public string Markdown()
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"### Acceptance {(Passed ? "passed" : "failed")} (run {Iteration + 1})\n\n");
        text.Append(CultureInfo.InvariantCulture, $"Commit `{Short(Commit)}` against base `{Short(BaseCommit)}`. {Summary}\n\n");
        if (Preparation.Status != PreparationStatus.Ready)
        {
            var failedCommand = Preparation.Build.Concat(Preparation.Restore).FirstOrDefault(c => !c.Succeeded);
            if (failedCommand is not null)
            {
                text.Append(CultureInfo.InvariantCulture, $"`{failedCommand.Command}` exited with {failedCommand.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "no code"}.\n\n");
            }

            return text.ToString();
        }

        text.Append("| Gate | Status | Details |\n|---|---|---|\n");
        foreach (var gate in Gates)
        {
            text.Append(CultureInfo.InvariantCulture, $"| {AcceptanceGates.Name(gate.Kind)} | {Status(gate.Status)} | {gate.Summary.Replace("|", "\\|", StringComparison.Ordinal)} |\n");
        }

        foreach (var gate in Gates.Where(g => g.Status == GateStatus.Failed))
        {
            text.Append(CultureInfo.InvariantCulture, $"\n**{AcceptanceGates.Name(gate.Kind)}**\n\n");
            foreach (var failure in gate.NewFailures.Take(20))
            {
                text.Append(CultureInfo.InvariantCulture, $"- `{failure}`\n");
            }

            if (gate.NewFailures.Count > 20)
            {
                text.Append(CultureInfo.InvariantCulture, $"- and {gate.NewFailures.Count - 20} more\n");
            }
        }

        // Removals Implement declared (T-043): they pass the integrity gate, and a human sees why each was made.
        var removed = Gates.SelectMany(g => g.Findings ?? []).Where(f => f.Rule == TestIntegrity.RemovedRule).ToList();
        if (removed.Count > 0)
        {
            text.Append("\n**Tests removed as declared**\n\n");
            foreach (var finding in removed.Take(20))
            {
                text.Append(CultureInfo.InvariantCulture, $"- {finding.Message}\n");
            }
        }

        if (Baseline?.Error is { } baselineError)
        {
            text.Append(CultureInfo.InvariantCulture, $"\nNo baseline: {baselineError} Every failure counts as new.\n");
        }

        return text.ToString();
    }

    private static JsonObject Gate(GateResult gate)
    {
        var json = new JsonObject
        {
            ["kind"] = AcceptanceGates.Name(gate.Kind),
            ["status"] = Snake(gate.Status.ToString()),
            ["command"] = gate.Command,
            ["duration_s"] = Math.Round(gate.Duration.TotalSeconds, 1),
            ["summary"] = Clean(gate.Summary),
            ["failed"] = List(gate.Failed),
            ["new_failures"] = List(gate.NewFailures),
            ["known_failures"] = List(gate.KnownFailures),
            ["flaky"] = List(gate.Flaky),
        };
        if (gate.Failed.Count > MaxListed)
        {
            json["failed_total"] = gate.Failed.Count;
        }

        // The tests that prove a bug fix, for the Testing section of the pull request: they fail before the change.
        if (gate.Kind == GateKind.Regression && gate.Tests is { } proving)
        {
            json["proving_tests"] = List(proving);
        }

        if (gate.Score is { } score)
        {
            json["score"] = Math.Round(score, 2);
        }

        if (gate.Threshold is { } threshold)
        {
            json["threshold"] = threshold;
        }

        if (gate.Escaped is { Count: > 0 } escaped)
        {
            json["escaped_mutants"] = new JsonArray([.. escaped.Take(MaxListed).Select(m => (JsonNode)new JsonObject
            {
                ["path"] = m.Path,
                ["line"] = m.Line,
                ["status"] = m.Status,
                ["mutator"] = m.Mutator,
                ["replacement"] = m.Replacement,
            })]);
        }

        if (gate.Findings is { Count: > 0 } findings)
        {
            json["findings"] = new JsonArray([.. findings.Take(MaxListed).Select(f => (JsonNode)new JsonObject
            {
                ["rule"] = Clean(f.Rule),
                ["severity"] = Snake(f.Severity.ToString()),
                ["message"] = Clean(f.Message),
                ["path"] = f.Path,
                ["line"] = f.Line,
                ["package"] = f.Package,
                ["blocking"] = f.Blocking,
                ["known"] = f.Known,
            })]);
        }

        // The output is what a fix needs; a gate that passed does not need it.
        if (gate.Status == GateStatus.Failed && gate.Output.Length > 0)
        {
            json["output"] = Tail(gate.Output);
        }

        return json;
    }

    private static JsonArray Commands(IReadOnlyList<CommandRun> runs) =>
        new([.. runs.Select(r => (JsonNode)new JsonObject
        {
            ["command"] = r.Command,
            ["exit_code"] = r.ExitCode,
            ["timed_out"] = r.TimedOut,
            ["duration_s"] = Math.Round(r.Duration.TotalSeconds, 1),
            ["output"] = r.Succeeded ? null : Tail(r.Output),
        })]);

    private static JsonArray List(IReadOnlyList<string> items) => new([.. items.Take(MaxListed).Select(i => (JsonNode)JsonValue.Create(Clean(i)))]);

    private static string Tail(string output) => Clean(output.Length > MaxOutputChars ? "…" + output[^MaxOutputChars..] : output);

    /// <summary>PostgreSQL's jsonb takes no NUL character, which a tool's output can contain.</summary>
    private static string Clean(string text) => text.Contains('\0', StringComparison.Ordinal) ? text.Replace("\0", "", StringComparison.Ordinal) : text;

    private static string Short(string commit) => commit.Length > 10 ? commit[..10] : commit;

    private static string Snake(string value) => JsonNamingPolicy.SnakeCaseLower.ConvertName(value);

    private static string Status(GateStatus status) => status switch
    {
        GateStatus.Passed => "passed",
        GateStatus.Failed => "**failed**",
        GateStatus.Skipped => "skipped",
        _ => "not configured",
    };
}
