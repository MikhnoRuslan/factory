using System.Xml;

namespace Factory.Verification.Gates;

/// <summary>A test and whether it passed; a skipped test (T-043) neither passed nor failed.</summary>
public sealed record TestOutcome(string Name, bool Passed, bool Skipped = false)
{
    public bool Failed => !Passed && !Skipped;
}

/// <summary>
/// Test results a gate command leaves in its results folder: TRX (<c>dotnet test --logger trx</c>) and JUnit XML
/// (Jest, Vitest, pytest, most runners). A test run several times (a theory's rows, a retry inside the runner) counts
/// as failed if any run failed. Skipped tests are listed as skipped: <c>NotExecuted</c> (xUnit's <c>Skip</c>, MSTest's
/// and NUnit's <c>[Ignore]</c>), <c>Inconclusive</c> and <c>Pending</c> in TRX, a <c>skipped</c> child in JUnit XML
/// (<c>.skip</c>, <c>xit</c>, <c>pytest.mark.skip</c>, <c>xfail</c>). A test skipped in one file and run in another
/// counts as run.
/// </summary>
public static class TestResults
{
    /// <summary>The outcomes of every result file under <paramref name="directory"/>; null when there is none.</summary>
    public static IReadOnlyList<TestOutcome>? Read(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        var files = Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".trx", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var outcomes = new Dictionary<string, TestOutcome>(StringComparer.Ordinal);
        var found = false;
        foreach (var file in files)
        {
            using var stream = File.OpenRead(file);
            var parsed = Parse(stream);
            if (parsed is null)
            {
                continue;
            }

            found = true;
            foreach (var outcome in parsed)
            {
                outcomes[outcome.Name] = outcomes.TryGetValue(outcome.Name, out var earlier) ? Merge(earlier, outcome) : outcome;
            }
        }

        return found ? [.. outcomes.Values] : null;
    }

    private static TestOutcome Merge(TestOutcome earlier, TestOutcome later) =>
        earlier.Skipped ? later
        : later.Skipped ? earlier
        : earlier with { Passed = earlier.Passed && later.Passed };

    /// <summary>The outcomes in one file, or null when it is neither TRX nor JUnit XML (a cobertura report, say).</summary>
    public static IReadOnlyList<TestOutcome>? Parse(Stream xml)
    {
        var outcomes = new List<TestOutcome>();
        var trxResults = new List<(string? Id, string Name, bool Passed, bool Skipped)>();
        var methods = new Dictionary<string, string>(StringComparer.Ordinal);
        string? definition = null;
        string? format = null;
        try
        {
            using var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreWhitespace = true });
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                format ??= reader.LocalName switch
                {
                    "TestRun" => "trx",
                    "testsuites" or "testsuite" => "junit",
                    _ => "other",
                };
                if (format == "other")
                {
                    return null;
                }

                if (format == "trx" && reader.LocalName == "UnitTestResult")
                {
                    var outcome = reader.GetAttribute("outcome");
                    if (reader.GetAttribute("testName") is { } name)
                    {
                        trxResults.Add((reader.GetAttribute("testId"), name, outcome == "Passed", outcome is "NotExecuted" or "Inconclusive" or "Pending"));
                    }
                }
                else if (format == "trx" && reader.LocalName == "UnitTest")
                {
                    definition = reader.GetAttribute("id");
                }
                else if (format == "trx" && reader.LocalName == "TestMethod" && definition is not null
                         && reader.GetAttribute("className") is { } className && reader.GetAttribute("name") is { } method)
                {
                    // The class may carry its assembly after a comma.
                    methods[definition] = $"{className.Split(',')[0].Trim()}.{method}";
                }
                else if (format == "junit" && reader.LocalName == "testcase")
                {
                    outcomes.Add(ReadTestCase(reader));
                }
            }
        }
        catch (XmlException)
        {
            return null;
        }

        // A TRX test is named by its method (namespace.class.method), which a filter can select; testName is the
        // display name, which can be anything (xunit's DisplayName, a theory's arguments).
        outcomes.AddRange(trxResults.Select(r => new TestOutcome(r.Id is not null && methods.TryGetValue(r.Id, out var method) ? method : r.Name, r.Passed, r.Skipped)));
        return format is null ? null : outcomes.Where(o => o.Name.Length > 0).ToList();
    }

    /// <summary><c>classname.name</c>; failed when it has a failure or error child, skipped when it has only a skipped one.</summary>
    private static TestOutcome ReadTestCase(XmlReader reader)
    {
        var className = reader.GetAttribute("classname");
        var name = reader.GetAttribute("name") ?? "";
        var fullName = string.IsNullOrEmpty(className) ? name : $"{className}.{name}";
        if (reader.IsEmptyElement)
        {
            return new TestOutcome(fullName, true);
        }

        var depth = reader.Depth;
        var failed = false;
        var skipped = false;
        while (reader.Read() && reader.Depth > depth)
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                failed |= reader.LocalName is "failure" or "error";
                skipped |= reader.LocalName == "skipped";
            }
        }

        return new TestOutcome(fullName, !failed && !skipped, skipped && !failed);
    }
}
