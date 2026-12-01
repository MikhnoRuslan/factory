using System.Text;
using Factory.Verification.Gates;

namespace Factory.Verification.Tests.Gates;

public sealed class TestResultsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "factory-results-" + Guid.NewGuid().ToString("N")[..8]);

    public TestResultsTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Trx_gives_passed_and_failed_tests_and_leaves_out_skipped_ones()
    {
        var outcomes = Parse("""
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testName="Orders.Tests.Export.Writes_csv" outcome="Passed" />
                <UnitTestResult testName="Orders.Tests.Export.Rounds(value: 1.5)" outcome="Failed" />
                <UnitTestResult testName="Orders.Tests.Export.Later" outcome="NotExecuted" />
              </Results>
            </TestRun>
            """);

        Assert.Equal([new TestOutcome("Orders.Tests.Export.Writes_csv", true), new TestOutcome("Orders.Tests.Export.Rounds(value: 1.5)", false)], outcomes);
    }

    [Fact]
    public void Trx_names_a_test_by_its_method_not_its_display_name()
    {
        var outcomes = Parse("""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="a1" testName="exports CSV" outcome="Failed" />
                <UnitTestResult testId="b2" testName="Orders.Tests.Export.Rounds(value: 1.5)" outcome="Passed" />
              </Results>
              <TestDefinitions>
                <UnitTest id="a1" name="exports CSV"><TestMethod className="Orders.Tests.Export, Orders.Tests" name="Writes_csv" /></UnitTest>
                <UnitTest id="b2" name="Rounds"><TestMethod className="Orders.Tests.Export" name="Rounds" /></UnitTest>
              </TestDefinitions>
            </TestRun>
            """);

        Assert.Equal([new TestOutcome("Orders.Tests.Export.Writes_csv", false), new TestOutcome("Orders.Tests.Export.Rounds", true)], outcomes);
    }

    [Fact]
    public void Junit_gives_class_and_name_counts_failures_and_errors_and_leaves_out_skipped_tests()
    {
        var outcomes = Parse("""
            <testsuites>
              <testsuite name="export">
                <testcase classname="export" name="writes csv" />
                <testcase classname="export" name="rounds"><failure message="expected 2" /></testcase>
                <testcase classname="export" name="crashes"><error message="boom" /></testcase>
                <testcase classname="export" name="later"><skipped /></testcase>
              </testsuite>
            </testsuites>
            """);

        Assert.Equal(
            [new TestOutcome("export.writes csv", true), new TestOutcome("export.rounds", false), new TestOutcome("export.crashes", false)],
            outcomes);
    }

    [Fact]
    public void Other_xml_is_not_a_test_result()
    {
        Assert.Null(Parse("<coverage><packages /></coverage>"));
        Assert.Null(Parse("not xml at all"));
    }

    [Fact]
    public void Results_of_all_files_merge_and_a_test_failed_anywhere_counts_as_failed()
    {
        Write("a/run1.trx", """<TestRun><Results><UnitTestResult testName="T.A" outcome="Passed" /><UnitTestResult testName="T.B" outcome="Passed" /></Results></TestRun>""");
        Write("b/run2.xml", """<testsuite><testcase classname="T" name="A"><failure /></testcase></testsuite>""");
        Write("coverage.cobertura.xml", "<coverage />");

        var outcomes = TestResults.Read(_directory)!;

        Assert.Equal([new TestOutcome("T.A", false), new TestOutcome("T.B", true)], outcomes.OrderBy(o => o.Name));
        Assert.Null(TestResults.Read(Path.Combine(_directory, "missing")));
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(_directory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static IReadOnlyList<TestOutcome>? Parse(string xml) => TestResults.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
}
