using Factory.AgentRunner.Agents;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;

namespace Factory.AgentRunner.Tests;

/// <summary>Which agent CLIs a profile needs (T-035): those of its enabled steps' models.</summary>
public sealed class AgentReadinessTests
{
    [Fact]
    public void The_default_profile_needs_both_clis()
    {
        var profile = ProfileLoader.Defaults().Profile!;

        Assert.Equal([Executor.Claude, Executor.Codex], AgentReadiness.Executors(profile).Order());
    }

    [Fact]
    public void Steps_that_are_off_need_no_cli()
    {
        var document = ProfileDocument.Defaults();
        var steps = document["steps"]!;
        steps["planning"]!["second_plan"]!["enabled"] = false;
        steps["critic"]!["enabled"] = false;
        steps["judge"]!["enabled"] = false;
        document["acceptance"]!["security"]!["security_review"]!["enabled"] = false;
        var profile = ProfileLoader.FromJson(document.ToJsonString()).Profile!;

        Assert.Equal([Executor.Claude], AgentReadiness.Executors(profile));
    }
}
