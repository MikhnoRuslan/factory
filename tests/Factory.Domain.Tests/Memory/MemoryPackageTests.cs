using Factory.Domain.Memory;
using Factory.Domain.Pipeline;

namespace Factory.Domain.Tests.Memory;

/// <summary>What a step gets from project memory (ADR-0018, T-032): globs, relevance, the critic's share and the budget.</summary>
public sealed class MemoryPackageTests
{
    [Theory]
    [InlineData("src/Api/**", "src/Api/Orders/List.cs", true)]
    [InlineData("src/Api/**", "src/Apis/List.cs", false)]
    [InlineData("**/*.cs", "List.cs", true)]
    [InlineData("**/*.cs", "src/a/List.cs", true)]
    [InlineData("src/*.cs", "src/a/List.cs", false)]
    [InlineData("src/Api", "src/Api/List.cs", true)]
    [InlineData("./src/Api/", "src/Api/List.cs", true)]
    [InlineData("src/Api", "src/ApiTests/List.cs", false)]
    [InlineData("docs/?.md", "docs/a.md", true)]
    [InlineData("src/a+b.cs", "src/a+b.cs", true)]
    public void Scope_globs_match_paths(string glob, string path, bool matches) =>
        Assert.Equal(matches, ScopeGlob.Matches(glob, path));

    [Fact]
    public void Facts_about_the_tasks_files_are_relevant_the_rest_is_in_the_index_and_its_files()
    {
        var api = Fact(1, FactType.Convention, "Api", "List endpoints return an empty array.", ["src/Api/**"]);
        var web = Fact(2, FactType.Convention, "Web", "Pages paginate by 20.", ["src/Web/**"]);
        var build = Fact(3, FactType.Command, "Build", "Build with `dotnet build`.", []);
        var stale = Fact(4, FactType.Pitfall, "Api", "Old.", []) with { Status = FactStatus.Stale };

        var package = MemoryPackages.Build([api, web, build, stale], StepKind.Implement, ["src/Api/Orders.cs"], 3000);

        Assert.Equal(["index.md", "relevant.md", "facts/M-2.md"], package.Files.Select(f => f.Name));
        var relevant = package.Files[1].Content;
        Assert.Contains("## M-1 · convention · Api", relevant, StringComparison.Ordinal);
        Assert.Contains("## M-3 · command · Build", relevant, StringComparison.Ordinal);
        Assert.DoesNotContain("M-2", relevant, StringComparison.Ordinal);
        Assert.Contains("- M-2 (convention) Pages paginate by 20.", package.Files[0].Content, StringComparison.Ordinal);
        Assert.DoesNotContain("M-4", package.Files[0].Content, StringComparison.Ordinal);
        Assert.Equal([1L, 3L, 2L], package.Given.Select(f => f.Id));
    }

    [Theory]
    [InlineData(StepKind.Critic)]
    [InlineData(StepKind.Judge)]
    public void The_critic_and_the_judge_get_only_conventions_and_pitfalls(StepKind step)
    {
        var facts = new[]
        {
            Fact(1, FactType.Convention, "Api", "c", []), Fact(2, FactType.Decision, "Api", "d", []),
            Fact(3, FactType.Pitfall, "Api", "p", []), Fact(4, FactType.Command, "Api", "m", []),
        };

        var package = MemoryPackages.Build(facts, step, [], 3000);

        Assert.Equal([1L, 3L], package.Given.Select(f => f.Id).Order());
    }

    [Fact]
    public void Over_the_budget_the_index_keeps_the_areas_of_the_relevant_facts_then_the_most_cited()
    {
        var relevant = Fact(1, FactType.Convention, "Api", "List endpoints return an empty array.", ["src/Api/**"]);
        var sameArea = Fact(2, FactType.Convention, "Api", "Ids are strings.", ["src/Api/Ids/**"]);
        var others = Enumerable.Range(10, 60).Select(i => Fact(i, FactType.Convention, "Web", new string('w', 150), ["src/Web/**"])).ToList();

        var package = MemoryPackages.Build([relevant, sameArea, .. others], StepKind.Implement, ["src/Api/Orders.cs"], 500);

        Assert.Equal([1L, 2L], package.Given.Select(f => f.Id));
        Assert.True(package.Files.Where(f => f.Name is "index.md" or "relevant.md").Sum(f => f.Content.Length)
            <= 500 * MemoryPackages.CharsPerToken + 200);

        var cited = others.Select((f, i) => i == 5 ? f with { Given = 3, Cited = 3 } : f).ToList();
        var top = MemoryPackages.Build(cited, StepKind.Implement, [], 500);
        Assert.Equal(15L, top.Given[0].Id);
        Assert.True(top.Given.Count < cited.Count);
    }

    [Fact]
    public void No_active_fact_gives_nothing() =>
        Assert.Same(MemoryPackage.Empty, MemoryPackages.Build([], StepKind.Implement, [], 3000));

    internal static MemoryFact Fact(long id, FactType type, string area, string text, IReadOnlyList<string> scope) => new()
    {
        Id = id,
        ProjectId = 1,
        Type = type,
        Area = area,
        Text = text,
        Scope = scope,
        Evidence = [new Evidence(EvidenceKind.Doc, "README.md", "x")],
        Source = new FactSource(FactSourceKind.Manual),
        Status = FactStatus.Active,
        Version = 1,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
    };
}
