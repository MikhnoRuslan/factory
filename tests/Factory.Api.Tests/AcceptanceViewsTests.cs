using Factory.Api.Api;
using Factory.Data;
using Factory.Domain;
using Factory.Domain.Pipeline;

namespace Factory.Api.Tests;

/// <summary>The acceptance report on the task screen (T-017): security gates with their findings, and the security review after them.</summary>
public sealed class AcceptanceViewsTests
{
    private const string Report = """
        {
          "preparation": { "status": "ready", "build": [{ "duration_s": 12 }] },
          "gates": [
            { "kind": "unit", "status": "passed", "duration_s": 3, "summary": "12 tests", "known_failures": [] },
            { "kind": "secrets", "status": "failed", "duration_s": 2, "summary": "1 secret in the change.", "known_failures": ["high x"],
              "findings": [
                { "rule": "github-pat", "severity": "high", "message": "GitHub token", "path": "a.py", "line": 2, "package": null, "blocking": true, "known": false },
                { "rule": "github-pat", "severity": "high", "message": "GitHub token", "path": "a.py", "line": 1, "package": null, "blocking": false, "known": true }
              ] },
            { "kind": "sca", "status": "passed", "duration_s": 9, "summary": "no dependency files", "known_failures": [] }
          ]
        }
        """;

    private static readonly AcceptanceReportRow Row = new(1, 7, 20, 0, "abc", false, 80, 60, Report, DateTimeOffset.UtcNow);

    [Fact]
    public void Security_gates_are_grouped_apart_and_carry_their_findings()
    {
        var dto = AcceptanceViews.ToDto(Row);

        Assert.Equal(["build", "unit", "secrets", "sca"], dto.Gates.Select(g => g.Kind));
        Assert.Equal(["build", "tests", "security", "security"], dto.Gates.Select(g => g.Group));
        var secrets = dto.Gates.Single(g => g.Kind == "secrets");
        Assert.Equal(("Secrets", "fail"), (secrets.Name, secrets.Status));
        Assert.Equal([(2, true, false), (1, false, true)], secrets.Findings!.Select(f => (f.Line ?? 0, f.Blocking, f.Known)));
        Assert.Null(dto.Gates.Single(g => g.Kind == "sca").Findings);
    }

    [Fact]
    public void The_security_review_after_the_run_is_its_last_gate()
    {
        var started = DateTimeOffset.UtcNow;
        StepRun[] runs =
        [
            Run(19, StepRef.Acceptance, "pass", null, started),
            Run(21, StepRef.SecurityReview, "fail",
                """{"summary":"1 high","findings":[{"severity":"high","category":"injection","text":"SQL from input","file":"q.cs","line":4,"introduced":true,"fix":"f","blocking":true}]}""",
                started),
        ];

        var review = AcceptanceViews.ReviewOf(Row, runs);
        var gate = AcceptanceViews.ToDto(Row, review).Gates[^1];

        Assert.Equal(("security_review", "security", "fail", "1 high", 30.0), (gate.Kind, gate.Group, gate.Status, gate.Detail, gate.DurationSec));
        var finding = Assert.Single(gate.Findings!);
        Assert.Equal(("injection", "high", "q.cs", 4, true, false), (finding.Rule, finding.Severity, finding.File, finding.Line ?? 0, finding.Blocking, finding.Known));
    }

    [Fact]
    public void A_review_of_a_later_acceptance_run_is_not_this_ones()
    {
        var at = DateTimeOffset.UtcNow;
        StepRun[] runs = [Run(25, StepRef.Acceptance, "pass", null, at), Run(26, StepRef.SecurityReview, "pass", """{"summary":"ok","findings":[]}""", at)];

        Assert.Null(AcceptanceViews.ReviewOf(Row, runs));
    }

    private static StepRun Run(long id, StepRef step, string verdict, string? result, DateTimeOffset started) => new()
    {
        Id = id,
        TaskId = 7,
        Step = step,
        Name = step.ToString(),
        Executor = Executor.Codex,
        Status = StepRunStatus.Succeeded,
        Attempt = 0,
        Verdict = verdict,
        ResultJson = result,
        CreatedAt = started,
        StartedAt = started,
        FinishedAt = started.AddSeconds(30),
    };
}
