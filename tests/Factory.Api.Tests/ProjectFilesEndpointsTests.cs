using System.Text.Json.Nodes;
using Factory.Api.Api;
using Factory.Domain.Profiles;

namespace Factory.Api.Tests;

/// <summary>Binding a stored skill to steps writes the profile's <c>skills[]</c> (T-036).</summary>
public sealed class ProjectFilesEndpointsTests
{
    [Fact]
    public void Binding_replaces_the_skills_entry_and_no_steps_removes_it()
    {
        var document = ProfileLoader.Defaults().Document!;
        document["skills"] = new JsonArray(
            new JsonObject { ["path"] = "skills/review/", ["steps"] = new JsonArray("critic") },
            new JsonObject { ["path"] = "skills/notes.md", ["steps"] = new JsonArray("release_notes") });

        var bound = ProjectFilesEndpoints.BindSkill((JsonObject)document.DeepClone(), "skills/review", ["critic", "judge", "critic"]);

        var result = ProfileLoader.FromJson(bound.ToJsonString());
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Equal(
            [("skills/notes.md", "release_notes"), ("skills/review", "critic,judge")],
            result.Profile!.Skills.Select(s => (s.Path, string.Join(',', s.Steps))));

        var unbound = ProjectFilesEndpoints.BindSkill(bound, "skills/review", []);
        Assert.Equal(["skills/notes.md"], ProfileLoader.FromJson(unbound.ToJsonString()).Profile!.Skills.Select(s => s.Path));
    }

    [Fact]
    public void Binding_to_an_unknown_step_is_a_profile_error()
    {
        var bound = ProjectFilesEndpoints.BindSkill(ProfileLoader.Defaults().Document!, "skills/review", ["no_such_step"]);

        Assert.False(ProfileLoader.FromJson(bound.ToJsonString()).IsValid);
    }
}
