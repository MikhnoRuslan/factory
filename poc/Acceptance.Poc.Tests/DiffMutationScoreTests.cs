using System.Text;
using Acceptance.Poc;

namespace Acceptance.Poc.Tests;

public class DiffMutationScoreTests
{
    // Trimmed shape of a Stryker.NET 5.1 mutation-report.json.
    private const string Report =
        """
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

    private static readonly Dictionary<string, SortedSet<int>> Changed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["src/App/Service.cs"] = [12, 13, 14],
    };

    [Fact]
    public void Counts_only_mutants_on_changed_lines_of_changed_files()
    {
        var result = Compute();

        Assert.Equal(1, result.Killed);
        Assert.Equal(1, result.Timeout);
        Assert.Equal(1, result.Survived);
        Assert.Equal(1, result.NoCoverage);
        Assert.Equal(50.0, result.Percent);
    }

    [Fact]
    public void Escaped_mutants_are_listed_for_the_fix_loop()
    {
        var escaped = Compute().Escaped;

        Assert.Equal([13, 14], escaped.Select(e => e.Line));
        Assert.All(escaped, e => Assert.Equal("src/App/Service.cs", e.Path));
    }

    private static DiffMutationResult Compute() =>
        DiffMutationScore.Compute(new MemoryStream(Encoding.UTF8.GetBytes(Report)), @"C:\repo", Changed);
}
