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
    public void Custom_agent_step_chooses_its_skills_and_drops_them_when_it_becomes_a_command()
    {
        var loaded = ProfileLoader.FromYaml("""
            version: 2
            custom_steps:
              - { name: review, after: implement, kind: agent, model: sonnet-5.5, prompt: prompts/review.md }
            skills:
              - { path: skills/style, steps: [implement, review] }
              - { path: skills/api, steps: [review] }
            """);
        Assert.True(loaded.IsValid, string.Join("; ", loaded.Errors));
        var dto = ProfileViews.ToDto(1, 1, loaded.Profile!, null, ProfileViews.SkillOptions(loaded.Profile!, null));
        Assert.Equal(["skills/style", "skills/api"], dto.CustomSteps[0].Skills);
        Assert.Equal(["api", "style"], dto.SkillOptions!.Select(o => o.Name));

        // style stays only on implement, api goes away with its last step, docs gets an entry.
        var chosen = ProfileLoader.FromJson(ProfileViews.Apply(loaded.Document!, dto with
        {
            CustomSteps = [dto.CustomSteps[0] with { Skills = ["skills/docs/"] }],
        }).ToJsonString());
        Assert.True(chosen.IsValid, string.Join("; ", chosen.Errors));
        Assert.Equal([("skills/style", "implement"), ("skills/docs", "review")], chosen.Profile!.Skills.Select(s => (s.Path, string.Join(',', s.Steps))));

        var command = ProfileLoader.FromJson(ProfileViews.Apply(loaded.Document!, dto with
        {
            CustomSteps = [dto.CustomSteps[0] with { Kind = "command", Run = "./review.sh", Skills = null }],
        }).ToJsonString());
        Assert.True(command.IsValid, string.Join("; ", command.Errors));
        Assert.Equal([("skills/style", "implement")], command.Profile!.Skills.Select(s => (s.Path, string.Join(',', s.Steps))));

        // A removed step takes along the binding it was the only step of: the schema wants at least one.
        var removed = ProfileLoader.FromJson(ProfileViews.Apply(loaded.Document!, dto with { CustomSteps = [] }).ToJsonString());
        Assert.True(removed.IsValid, string.Join("; ", removed.Errors));
        Assert.Equal([("skills/style", "implement")], removed.Profile!.Skills.Select(s => (s.Path, string.Join(',', s.Steps))));

        // A path is kept as the profile keeps it, whatever form the screen sent.
        var normalized = ProfileLoader.FromJson(ProfileViews.Apply(loaded.Document!, dto with
        {
            CustomSteps = [dto.CustomSteps[0] with { Skills = [".factory/skills/style/", "skills/api"] }],
        }).ToJsonString());
        Assert.Equal(
            [("skills/style", "implement,review"), ("skills/api", "review")],
            normalized.Profile!.Skills.Select(s => (s.Path, string.Join(',', s.Steps))));
    }

    [Fact]
    public void Loader_errors_get_the_settings_screen_paths()
    {
        Assert.Equal("thresholds.maxRounds", ProfileViews.ToDto(new ProfileError("steps.critic.max_rounds", "range")).Path);
        Assert.Equal("steps[3].enabled", ProfileViews.ToDto(new ProfileError("steps.implement.enabled", "fundamental_step")).Path);
        Assert.Equal("gates[7].enabled", ProfileViews.ToDto(new ProfileError("acceptance.security.sast.enabled", "gate_mandatory")).Path);
        Assert.Equal("customSteps[1].after", ProfileViews.ToDto(new ProfileError("custom_steps[1].after", "after_outside_stage")).Path);
        Assert.Equal(
            ("forbiddenPaths[2]", ProfileErrorCodes.ForbiddenPathEmpty),
            ProfileViews.ToDto(new ProfileError("acceptance.security.policies.forbidden_paths[2]", ProfileErrorCodes.Empty)) is var e ? (e.Path, e.Code) : default);
    }

    [Fact]
    public void Forbidden_paths_are_shown_saved_trimmed_and_checked()
    {
        var loaded = ProfileLoader.FromYaml("""
            version: 2
            acceptance:
              security:
                policies: { forbidden_paths: ["infra/prod/**"], allowed_licenses: [MIT] }
            """);
        Assert.True(loaded.IsValid, string.Join("; ", loaded.Errors));
        var dto = ProfileViews.ToDto(1, 1, loaded.Profile!, null);
        Assert.Equal(["infra/prod/**"], dto.ForbiddenPaths);

        var saved = ProfileLoader.FromJson(ProfileViews.Apply(loaded.Document!, dto with { ForbiddenPaths = [" .github/workflows/ ", "/secrets.json"] }).ToJsonString());
        Assert.True(saved.IsValid, string.Join("; ", saved.Errors));
        Assert.Equal([".github/workflows/", "/secrets.json"], saved.Profile!.Acceptance.Security.Policies.ForbiddenPaths);
        Assert.Equal(["MIT"], saved.Profile.Acceptance.Security.Policies.AllowedLicenses);

        // Left out, the paths stay as they are.
        var kept = ProfileLoader.FromJson(ProfileViews.Apply(loaded.Document!, dto with { ForbiddenPaths = null }).ToJsonString());
        Assert.Equal(["infra/prod/**"], kept.Profile!.Acceptance.Security.Policies.ForbiddenPaths);

        // A blank line is trimmed to an empty one, which the schema refuses at the line's index.
        var blank = ProfileLoader.FromJson(ProfileViews.Apply(loaded.Document!, dto with { ForbiddenPaths = ["infra/**", "  "] }).ToJsonString());
        Assert.Equal([("forbiddenPaths[1]", ProfileErrorCodes.ForbiddenPathEmpty)], blank.Errors.Select(ProfileViews.ToDto).Select(x => (x.Path, x.Code)));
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
