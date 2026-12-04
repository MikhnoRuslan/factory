using System.Text.Json.Nodes;
using Factory.Domain.Profiles;
using static Factory.Domain.Tests.Profiles.ProfileTestData;

namespace Factory.Domain.Tests.Profiles;

/// <summary>Export as factory.yaml and migration of the format between versions.</summary>
public sealed class ProfileExportTests
{
    [Fact]
    public void Exported_file_loads_back_to_the_same_profile()
    {
        var document = Load(MiroExample).Document!;

        var yaml = ProfileYaml.Write(document);

        Assert.True(JsonNode.DeepEquals(document, Load(yaml).Document), yaml);
    }

    [Fact]
    public void Export_reads_like_the_format_example()
    {
        var yaml = ProfileYaml.Write(Load(MiroExample).Document!, header: "Exported from Dark Factory");

        Assert.StartsWith("# Exported from Dark Factory\nversion: 5\n\nproject:\n", yaml, StringComparison.Ordinal);
        Assert.Contains("\n    mutation: {enabled: true, min_score: 50}\n", yaml, StringComparison.Ordinal);
        Assert.Contains("\n  sources: [manual, jira, github]\n", yaml, StringComparison.Ordinal);
        Assert.Contains("\ncustom_steps:\n- name: api-contract-check\n", yaml, StringComparison.Ordinal);
        Assert.Contains("\n  reviewers: [team-lead]\n", yaml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"true\"")]
    [InlineData("\"42\"")]
    [InlineData("\"1.5\"")]
    [InlineData("\"null\"")]
    [InlineData("\"~\"")]
    [InlineData("\"a: b\"")]
    [InlineData("\"#comment\"")]
    [InlineData("\"line one\\nline two\"")]
    [InlineData("\"echo one\\n\\necho two\"")]
    [InlineData("\"crlf\\r\\nline\"")]
    public void Strings_that_look_like_other_values_survive_the_round_trip(string json)
    {
        var document = Load(MiroExample).Document!;
        document["custom_steps"]![0]!["description"] = JsonNode.Parse(json);

        var reloaded = Load(ProfileYaml.Write(document));

        Assert.Equal(JsonNode.Parse(json)!.GetValue<string>(), (string?)reloaded.Document!["custom_steps"]![0]!["description"]);
    }

    [Fact]
    public void Diff_shows_a_change_of_blank_lines_in_a_value()
    {
        var before = Load(MiroExample).Document!;
        var after = (JsonObject)before.DeepClone();
        before["environment"]!["build"] = "echo one\n\necho two";
        after["environment"]!["build"] = "echo one\necho two";

        var diff = ProfileDiff.Compare(before, after);

        Assert.Equal(["environment.build"], diff.ChangedPaths);
        Assert.Contains("+  build: \"echo one\\necho two\"", diff.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Defaults_export_loads_back_to_the_defaults()
    {
        var defaults = ProfileLoader.Defaults().Document!;

        Assert.True(JsonNode.DeepEquals(defaults, Load(ProfileYaml.Write(defaults)).Document));
    }

    [Fact]
    public void Older_format_version_is_migrated_before_validation()
    {
        var format = new ProfileFormat(2, [new ProfileMigration(1, "critic.max_rounds moved under steps", document =>
        {
            if (document["critic"] is JsonObject critic)
            {
                document.Remove("critic");
                var steps = document["steps"] as JsonObject ?? [];
                document["steps"] = steps;
                steps["critic"] = new JsonObject { ["max_rounds"] = critic["max_rounds"]!.DeepClone() };
            }
        })]);

        var result = ProfileLoader.FromYaml("version: 1\ncritic:\n  max_rounds: 4", format);

        Assert.Empty(result.Errors);
        Assert.Equal(4, result.Profile!.Steps.Critic.MaxRounds);
        Assert.Equal(2, (int)result.Document!["version"]!);
    }

    [Fact]
    public void Newer_format_version_than_the_factory_knows_is_an_error()
    {
        var error = Single(Load("# from the future\nversion: 7\nsomething_new: true"));

        Assert.Equal(("version", ProfileErrorCodes.VersionUnsupported, 2), (error.Path, error.Code, error.Line));
        Assert.Equal((7L, ProfileFormat.LatestVersion), ((long)error.Params!["version"], (int)error.Params["max"]));
    }

    [Fact]
    public void Format_needs_a_migration_for_every_older_version()
    {
        Assert.Throws<ArgumentException>(() => new ProfileFormat(3, [new ProfileMigration(1, "x", _ => { })]));
    }
}
