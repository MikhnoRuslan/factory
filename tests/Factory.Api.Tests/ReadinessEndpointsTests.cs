using System.Text.Json.Nodes;
using Factory.Api.Api;
using Factory.Data;
using Factory.Domain.Readiness;

namespace Factory.Api.Tests;

/// <summary>The readiness check as the settings screen gets it, and a fix written into the profile (T-035).</summary>
public sealed class ReadinessEndpointsTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private static ProjectCheck Check(ProjectCheckStatus status, int version, IReadOnlyList<ReadinessItem>? items = null, string? error = null) =>
        new(4, status, version, "abc", items is null ? null : ReadinessJson.Write(items), error, At, At, At);

    [Fact]
    public void A_project_never_checked_has_no_check()
    {
        var dto = ReadinessEndpoints.ToDto(4, 2, null);

        Assert.Equal("none", dto.Status);
        Assert.Null(dto.Verdict);
        Assert.False(dto.Stale);
        Assert.Empty(dto.Items);
    }

    [Fact]
    public void A_done_check_has_the_verdict_of_its_items_and_is_stale_after_a_profile_change()
    {
        ReadinessItem[] items =
        [
            new(ReadinessGroup.Gates, "gate.unit", ReadinessStatus.Warning, "no_command", Fix: new ReadinessFix("acceptance.tests.unit.command", "x")),
            new(ReadinessGroup.Access, "scm.fetch", ReadinessStatus.Ok, "fetched"),
        ];

        var current = ReadinessEndpoints.ToDto(4, 3, Check(ProjectCheckStatus.Done, 3, items));
        var stale = ReadinessEndpoints.ToDto(4, 4, Check(ProjectCheckStatus.Done, 3, items));

        Assert.Equal("done", current.Status);
        Assert.Equal("warning", current.Verdict);
        Assert.False(current.Stale);
        Assert.True(stale.Stale);
        Assert.Equal("gates", current.Items[0].Group);
        Assert.Equal("acceptance.tests.unit.command", current.Items[0].Fix!.Path);
    }

    [Fact]
    public void A_running_check_is_not_stale_and_has_no_verdict_yet()
    {
        var dto = ReadinessEndpoints.ToDto(4, 5, Check(ProjectCheckStatus.Running, 3));

        Assert.Equal("running", dto.Status);
        Assert.Null(dto.Verdict);
        Assert.False(dto.Stale);
    }

    [Fact]
    public void A_running_check_shows_what_it_found_so_far_instead_of_the_previous_report()
    {
        var previous = new ReadinessItem(ReadinessGroup.Gates, "gate.unit", ReadinessStatus.Failed, "gate_broken");
        var fetched = new ReadinessItem(ReadinessGroup.Access, "scm.fetch", ReadinessStatus.Ok, "fetched");
        var progress = new ReadinessProgress(ReadinessGroup.Agents, [ReadinessGroup.Access], [fetched]);

        var running = ReadinessEndpoints.ToDto(4, 3, Check(ProjectCheckStatus.Running, 3, [previous]) with { ProgressJson = ReadinessJson.Write(progress) });
        var requested = ReadinessEndpoints.ToDto(4, 3, Check(ProjectCheckStatus.Requested, 3, [previous]));

        Assert.Equal(("agents", "scm.fetch"), (running.Running, Assert.Single(running.Items).Key));
        Assert.Equal(["access"], running.Checked!);
        Assert.Empty(requested.Items);
        Assert.Null(requested.Running);
    }

    [Fact]
    public void A_check_that_could_not_run_fails()
    {
        var dto = ReadinessEndpoints.ToDto(4, 3, Check(ProjectCheckStatus.Failed, 3, error: "fetch failed"));

        Assert.Equal("failed", dto.Verdict);
        Assert.Equal("fetch failed", dto.Error);
    }

    [Fact]
    public void A_fix_writes_its_value_and_makes_the_objects_on_the_way()
    {
        var document = JsonNode.Parse("""{"acceptance": {"tests": {"unit": {"enabled": true}}}}""")!.AsObject();

        ReadinessEndpoints.Apply(document, new ReadinessFix("acceptance.tests.unit.command", "dotnet test"));
        ReadinessEndpoints.Apply(document, new ReadinessFix("acceptance.tests.lint.command", "dotnet format"));

        Assert.Equal("dotnet test", (string?)document["acceptance"]!["tests"]!["unit"]!["command"]);
        Assert.True((bool)document["acceptance"]!["tests"]!["unit"]!["enabled"]!);
        Assert.Equal("dotnet format", (string?)document["acceptance"]!["tests"]!["lint"]!["command"]);
    }
}
