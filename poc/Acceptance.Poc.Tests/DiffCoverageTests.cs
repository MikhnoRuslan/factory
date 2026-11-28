using System.Text;
using Acceptance.Poc;

namespace Acceptance.Poc.Tests;

public class DiffCoverageTests
{
    private const string Diff =
        """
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

    private const string Cobertura =
        """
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

    [Fact]
    public void Parses_added_and_modified_lines_and_ignores_deleted_files()
    {
        var changed = DiffCoverage.ParseUnifiedDiff(Diff);

        Assert.Equal([11, 12, 13, 14, 34], changed["src/App/Service.cs"]);
        Assert.Equal([1, 2], changed["src/App/New.cs"]);
        Assert.False(changed.ContainsKey("src/App/Gone.cs"));
    }

    [Fact]
    public void Maps_absolute_cobertura_paths_to_repo_relative_and_keeps_max_hits()
    {
        var coverage = Parse(Cobertura, @"C:\repo");

        Assert.Equal(3, coverage["src/App/Service.cs"][13]);
        Assert.Equal(0, coverage["src/App/Service.cs"][34]);
    }

    [Fact]
    public void Counts_only_executable_changed_lines()
    {
        var result = DiffCoverage.Compute(DiffCoverage.ParseUnifiedDiff(Diff), Parse(Cobertura, @"C:\repo"), _ => true);

        var service = result.Files.Single(f => f.Path == "src/App/Service.cs");
        Assert.Equal(5, service.ChangedLines);
        Assert.Equal(2, service.ExecutableChangedLines);
        Assert.Equal(1, service.CoveredChangedLines);
        Assert.Equal(50.0, result.Percent);
    }

    [Fact]
    public void Excluded_files_are_not_counted()
    {
        var result = DiffCoverage.Compute(DiffCoverage.ParseUnifiedDiff(Diff), Parse(Cobertura, @"C:\repo"),
            path => !path.EndsWith("Service.cs"));

        Assert.Null(result.Percent);
    }

    private static Dictionary<string, Dictionary<int, int>> Parse(string xml, string root) =>
        DiffCoverage.ParseCobertura(new MemoryStream(Encoding.UTF8.GetBytes(xml)), root);
}
