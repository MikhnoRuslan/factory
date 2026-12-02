using System.Text;
using Factory.Verification.Gates;

namespace Factory.Verification.Tests.Gates;

/// <summary>New-line coverage and the mutation score on changed lines, as calibrated in PoC-4.</summary>
public sealed class DiffMeasuresTests
{
    private const string Diff = """
        diff --git a/src/App/Service.cs b/src/App/Service.cs
        index 1111111..2222222 100644
        --- a/src/App/Service.cs
        +++ b/src/App/Service.cs
        @@ -10,0 +11,4 @@ public class Service
        +    public int Add(int a, int b)
        +    {
        +        return a + b;
        +    }
        @@ -30 +34 @@ public class Service
        -        return 1;
        +        return 2;
        diff --git a/src/App/New.cs b/src/App/New.cs
        new file mode 100644
        --- /dev/null
        +++ b/src/App/New.cs
        @@ -0,0 +1,2 @@
        +public class New
        +{}
        diff --git a/src/App/Gone.cs b/src/App/Gone.cs
        deleted file mode 100644
        --- a/src/App/Gone.cs
        +++ /dev/null
        @@ -1,2 +0,0 @@
        -class Gone
        -{}
        """;

    private const string Cobertura = """
        <?xml version="1.0" encoding="utf-8"?>
        <coverage>
          <packages><package name="App"><classes>
            <class name="Service" filename="C:\repo\src\App\Service.cs">
              <methods>
                <method name="Add"><lines>
                  <line number="13" hits="3" />
                </lines></method>
                <method name="Other"><lines>
                  <line number="34" hits="0" />
                </lines></method>
              </methods>
              <lines>
                <line number="13" hits="0" />
                <line number="99" hits="1" />
              </lines>
            </class>
          </classes></package></packages>
        </coverage>
        """;

    // Trimmed shape of a Stryker.NET 5.1 mutation-report.json.
    private const string Report = """
        {
          "schemaVersion": "2",
          "files": {
            "C:\\repo\\src\\App\\Service.cs": {
              "mutants": [
                { "id": "1", "mutatorName": "Equality mutation", "replacement": "a != b", "status": "Killed",     "location": { "start": { "line": 12, "column": 1 } } },
                { "id": "2", "mutatorName": "String mutation",   "replacement": "\"\"",   "status": "Survived",   "location": { "start": { "line": 13, "column": 1 } } },
                { "id": "3", "mutatorName": "Linq method",       "replacement": "Skip",   "status": "NoCoverage", "location": { "start": { "line": 14, "column": 1 } } },
                { "id": "4", "mutatorName": "Block removal",     "replacement": "{}",     "status": "Timeout",    "location": { "start": { "line": 12, "column": 9 } } },
                { "id": "5", "mutatorName": "Legacy",            "replacement": "x",      "status": "Survived",   "location": { "start": { "line": 99, "column": 1 } } },
                { "id": "6", "mutatorName": "Broken",            "replacement": "y",      "status": "CompileError", "location": { "start": { "line": 12, "column": 1 } } }
              ]
            },
            "C:\\repo\\src\\App\\Untouched.cs": {
              "mutants": [
                { "id": "7", "mutatorName": "Any", "replacement": "z", "status": "Survived", "location": { "start": { "line": 1, "column": 1 } } }
              ]
            }
          }
        }
        """;

    [Fact]
    public void Diff_gives_added_and_modified_lines_and_ignores_deleted_files()
    {
        var changed = DiffCoverage.ParseUnifiedDiff(Diff);

        Assert.Equal([11, 12, 13, 14, 34], changed["src/App/Service.cs"]);
        Assert.Equal([1, 2], changed["src/App/New.cs"]);
        Assert.False(changed.ContainsKey("src/App/Gone.cs"));
    }

    [Fact]
    public void Paths_git_quotes_or_ends_with_a_tab_are_read_as_names()
    {
        const string diff = "+++ \"b/src/App/Caf\\303\\251.cs\"\n@@ -0,0 +1 @@\n+x\n+++ b/src/App/Order Rules.cs\t\n@@ -1 +1 @@\n+y\n";

        var changed = DiffCoverage.ParseUnifiedDiff(diff);

        Assert.Equal(["src/App/Café.cs", "src/App/Order Rules.cs"], changed.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Added_lines_that_look_like_headers_stay_lines_of_their_file()
    {
        // An added "++ x" is "+++ x" in the patch, a removed "-- y" is "--- y"; neither starts a new file.
        const string diff = "--- a/a.md\n+++ b/a.md\n@@ -1 +1,2 @@\n--- y\n+++ x\n+z\n@@ -9,0 +11 @@\n+w\n";

        var changed = DiffCoverage.ParseUnifiedDiff(diff);

        Assert.Equal(["a.md"], changed.Keys);
        Assert.Equal([1, 2, 11], changed["a.md"]);
    }

    [Fact]
    public void Relative_cobertura_name_goes_to_the_source_folder_that_has_the_file()
    {
        var repo = Path.Combine(Path.GetTempPath(), "factory-cov-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(repo, "src", "A"));
        Directory.CreateDirectory(Path.Combine(repo, "src", "B"));
        File.WriteAllText(Path.Combine(repo, "src", "B", "Service.cs"), "");
        try
        {
            var xml = $"""
                <coverage><sources><source>{Path.Combine(repo, "src", "A")}</source><source>{Path.Combine(repo, "src", "B")}</source></sources>
                  <packages><package><classes><class filename="Service.cs"><lines><line number="3" hits="2" /></lines></class></classes></package></packages>
                </coverage>
                """;

            Assert.Equal(["src/B/Service.cs"], Parse(xml, repo).Keys);
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    [Fact]
    public void Mutant_spanning_several_lines_counts_when_any_of_them_changed()
    {
        const string report = """
            { "files": { "C:\\repo\\src\\App\\Service.cs": { "mutants": [
              { "status": "Survived", "mutatorName": "Block removal", "replacement": "{}", "location": { "start": { "line": 10 }, "end": { "line": 16 } } },
              { "status": "Killed", "mutatorName": "Equality", "replacement": "!=", "location": { "start": { "line": 20 }, "end": { "line": 20 } } }
            ] } } }
            """;
        var changed = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase) { ["src/App/Service.cs"] = [14] };

        var result = DiffMutationScore.Compute(new MemoryStream(Encoding.UTF8.GetBytes(report)), @"C:\repo", changed);

        Assert.Equal((0, 1), (result.Killed, result.Survived));
        Assert.Equal(10, Assert.Single(result.Escaped).Line);
    }

    [Fact]
    public void Cobertura_paths_become_relative_to_the_repository_and_the_most_hits_win()
    {
        var coverage = Parse(Cobertura, @"C:\repo");

        Assert.Equal(3, coverage["src/App/Service.cs"][13]);
        Assert.Equal(0, coverage["src/App/Service.cs"][34]);
    }

    [Fact]
    public void Relative_cobertura_paths_are_resolved_against_its_sources()
    {
        const string xml = """
            <coverage><sources><source>C:\repo\src</source></sources>
              <packages><package><classes><class filename="App\Service.cs"><lines><line number="13" hits="1" /></lines></class></classes></package></packages>
            </coverage>
            """;

        Assert.Equal(1, Parse(xml, @"C:\repo")["src/App/Service.cs"][13]);
    }

    [Fact]
    public void Only_executable_changed_lines_count()
    {
        var result = DiffCoverage.Compute(DiffCoverage.ParseUnifiedDiff(Diff), Parse(Cobertura, @"C:\repo"), _ => true);

        var service = result.Files.Single(f => f.Path == "src/App/Service.cs");
        Assert.Equal((5, 2, 1), (service.ChangedLines, service.ExecutableChangedLines, service.CoveredChangedLines));
        Assert.Equal(50.0, result.Percent);
        Assert.Null(DiffCoverage.Compute(DiffCoverage.ParseUnifiedDiff(Diff), Parse(Cobertura, @"C:\repo"), p => !p.EndsWith("Service.cs", StringComparison.Ordinal)).Percent);
    }

    [Fact]
    public void Mutation_score_counts_only_mutants_on_changed_lines_and_lists_the_escaped_ones()
    {
        var changed = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase) { ["src/App/Service.cs"] = [12, 13, 14] };

        var result = DiffMutationScore.Compute(new MemoryStream(Encoding.UTF8.GetBytes(Report)), @"C:\repo", changed);

        Assert.Equal((1, 1, 1, 1), (result.Killed, result.Timeout, result.Survived, result.NoCoverage));
        Assert.Equal(50.0, result.Percent);
        Assert.Equal([13, 14], result.Escaped.Select(e => e.Line));
        Assert.All(result.Escaped, e => Assert.Equal("src/App/Service.cs", e.Path));
    }

    private static Dictionary<string, Dictionary<int, int>> Parse(string xml, string root) =>
        DiffCoverage.ParseCobertura(new MemoryStream(Encoding.UTF8.GetBytes(xml)), root);
}
