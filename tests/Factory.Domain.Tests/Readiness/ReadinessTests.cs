using Factory.Domain.Readiness;

namespace Factory.Domain.Tests.Readiness;

/// <summary>The verdict and the stored shape of a readiness check (T-035).</summary>
public sealed class ReadinessTests
{
    private static ReadinessItem Item(ReadinessStatus status, string key = "gate.unit") => new(ReadinessGroup.Gates, key, status, "code");

    [Fact]
    public void The_verdict_is_the_worst_status_and_ignores_what_is_off()
    {
        Assert.Equal(ReadinessStatus.Ok, ReadinessVerdict.Of([]));
        Assert.Equal(ReadinessStatus.Ok, ReadinessVerdict.Of([Item(ReadinessStatus.Ok), Item(ReadinessStatus.Off)]));
        Assert.Equal(ReadinessStatus.Warning, ReadinessVerdict.Of([Item(ReadinessStatus.Ok), Item(ReadinessStatus.Warning)]));
        Assert.Equal(ReadinessStatus.Failed, ReadinessVerdict.Of([Item(ReadinessStatus.Warning), Item(ReadinessStatus.Failed), Item(ReadinessStatus.Ok)]));
    }

    [Fact]
    public void Items_survive_the_round_trip_through_json()
    {
        ReadinessItem[] items =
        [
            new(ReadinessGroup.Gates, "gate.unit", ReadinessStatus.Warning, "no_command",
                Fix: new ReadinessFix("acceptance.tests.unit.command", "dotnet test")),
            new(ReadinessGroup.Agents, "agent.codex", ReadinessStatus.Failed, "not_installed",
                new Dictionary<string, string> { ["command"] = "codex" }, "not found"),
        ];

        var json = ReadinessJson.Write(items);
        var read = ReadinessJson.Read(json);

        Assert.Contains("\"status\":\"warning\"", json, StringComparison.Ordinal);
        Assert.Equal(2, read.Count);
        Assert.Equal(items[0].Fix, read[0].Fix);
        Assert.Equal("codex", read[1].Params!["command"]);
        Assert.Equal("not found", read[1].Output);
    }

    [Fact]
    public void Unreadable_json_gives_no_items()
    {
        Assert.Empty(ReadinessJson.Read(null));
        Assert.Empty(ReadinessJson.Read("{\"old\": true}"));
    }
}
