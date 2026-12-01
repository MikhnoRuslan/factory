using System.Text.Json.Nodes;
using Factory.Api.Api;
using Factory.Domain.Profiles;

namespace Factory.Api.Tests;

/// <summary>The settings screen's profile against the factory.yaml document (T-021), without a database.</summary>
public sealed class ProfileViewsTests
{
    private const string Yaml = """
        version: 2
        custom_steps:
          - { name: lint, after: implement, kind: command, run: ./lint.sh, timeout: 5m }
          - { name: docs, after: implement, kind: command, run: ./docs.sh }
        hooks:
          - { step: lint, when: pre, run: ./prepare.sh }
          - { step: docs, when: post, run: ./publish.sh }
        skills:
          - { path: skills/style, steps: [implement, lint, docs] }
        """;

    [Fact]
    public void Renamed_custom_step_keeps_its_hooks_and_skills_and_a_removed_one_takes_them_along()
    {
        var loaded = ProfileLoader.FromYaml(Yaml);
        Assert.True(loaded.IsValid, string.Join("; ", loaded.Errors));
        var dto = ProfileViews.ToDto(1, 1, loaded.Profile!, null);
        var edited = dto with { CustomSteps = [dto.CustomSteps[0] with { Name = "check" }] };

        var document = ProfileViews.Apply(loaded.Document!, edited);

        var result = ProfileLoader.FromJson(document.ToJsonString());
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Equal(["implement", "check"], result.Profile!.Skills.Single().Steps);
        Assert.Equal(("check", "./prepare.sh"), (result.Profile.Hooks.Single().Step, result.Profile.Hooks.Single().Run));
        Assert.Equal("5m", result.Profile.CustomSteps.Single().Timeout);
    }

    [Fact]
    public void Loader_errors_get_the_settings_screen_paths()
    {
        Assert.Equal("thresholds.maxRounds", ProfileViews.ToDto(new ProfileError("steps.critic.max_rounds", "range")).Path);
        Assert.Equal("steps[3].enabled", ProfileViews.ToDto(new ProfileError("steps.implement.enabled", "fundamental_step")).Path);
        Assert.Equal("gates[7].enabled", ProfileViews.ToDto(new ProfileError("acceptance.security.sast.enabled", "gate_mandatory")).Path);
        Assert.Equal("customSteps[1].after", ProfileViews.ToDto(new ProfileError("custom_steps[1].after", "after_outside_stage")).Path);
    }

    [Fact]
    public void Unchanged_screen_leaves_the_document_valid_and_keeps_what_it_does_not_show()
    {
        var loaded = ProfileLoader.FromYaml(Yaml);
        var document = ProfileViews.Apply(loaded.Document!, ProfileViews.ToDto(1, 1, loaded.Profile!, null));

        Assert.True(ProfileLoader.FromJson(document.ToJsonString()).IsValid);
        Assert.Equal(loaded.Document!["hooks"]!.ToJsonString(), document["hooks"]!.ToJsonString());
        Assert.Equal(JsonValue.Create("./lint.sh")!.ToJsonString(), document["custom_steps"]![0]!["run"]!.ToJsonString());
    }
}
