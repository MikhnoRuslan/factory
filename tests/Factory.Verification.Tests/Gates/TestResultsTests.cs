using System.Text;
using Factory.Verification.Gates;

namespace Factory.Verification.Tests.Gates;

public sealed class TestResultsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "factory-results-" + Guid.NewGuid().ToString("N")[..8]);

    public TestResultsTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Trx_gives_passed_failed_and_skipped_tests()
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

        Assert.Equal(
            [
                new TestOutcome("Orders.Tests.Export.Writes_csv", true),
                new TestOutcome("Orders.Tests.Export.Rounds(value: 1.5)", false),
                new TestOutcome("Orders.Tests.Export.Later", false, Skipped: true),
            ],
            outcomes);
        Assert.Equal([false, true, false], outcomes!.Select(o => o.Failed));
    }

    /// <summary>A TRX file as <c>dotnet test --logger trx</c> writes it for xUnit: a test with <c>Skip</c> is NotExecuted.</summary>
    [Fact]
    public void Trx_of_xunit_lists_a_skipped_fact_under_its_method()
    {
        var outcomes = Parse("""
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun id="5f0c" name="dev@HOST 2026-12-04 10:12:01" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult executionId="e1" testId="9a1" testName="Orders.Tests.TotalsTests.Rounds_half_up" computerName="HOST" duration="00:00:00.0030000" outcome="Passed" testType="13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b" />
                <UnitTestResult executionId="e2" testId="9a2" testName="Orders.Tests.TotalsTests.Applies_discount" computerName="HOST" duration="00:00:00" outcome="NotExecuted" testType="13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b">
                  <Output><StdOut>Flaky on CI</StdOut></Output>
                </UnitTestResult>
              </Results>
              <TestDefinitions>
                <UnitTest name="Orders.Tests.TotalsTests.Rounds_half_up" id="9a1"><TestMethod codeBase="Orders.Tests.dll" className="Orders.Tests.TotalsTests" name="Rounds_half_up" /></UnitTest>
                <UnitTest name="Orders.Tests.TotalsTests.Applies_discount" id="9a2"><TestMethod codeBase="Orders.Tests.dll" className="Orders.Tests.TotalsTests" name="Applies_discount" /></UnitTest>
              </TestDefinitions>
              <ResultSummary outcome="Completed"><Counters total="2" executed="1" passed="1" failed="0" notExecuted="1" /></ResultSummary>
            </TestRun>
            """);

        Assert.Equal(
            [new TestOutcome("Orders.Tests.TotalsTests.Rounds_half_up", true), new TestOutcome("Orders.Tests.TotalsTests.Applies_discount", false, Skipped: true)],
            outcomes);
    }

    /// <summary>JUnit XML as Vitest's junit reporter and pytest's --junitxml write it: a skipped test has a skipped child.</summary>
    [Fact]
    public void Junit_of_vitest_and_pytest_lists_skipped_tests()
    {
        var vitest = Parse("""
            <?xml version="1.0" encoding="UTF-8" ?>
            <testsuites name="vitest tests" tests="2" failures="0" errors="0" time="0.41">
                <testsuite name="src/totals.test.ts" timestamp="2026-12-04T10:12:01.000Z" hostname="host" tests="2" failures="0" errors="0" skipped="1" time="0.01">
                    <testcase classname="src/totals.test.ts" name="totals &gt; rounds half up" time="0.002">
                    </testcase>
                    <testcase classname="src/totals.test.ts" name="totals &gt; applies a discount" time="0">
                        <skipped/>
                    </testcase>
                </testsuite>
            </testsuites>
            """);
        var pytest = Parse("""
            <?xml version="1.0" encoding="utf-8"?><testsuites><testsuite name="pytest" errors="0" failures="0" skipped="1" tests="2" time="0.05"><testcase classname="tests.test_totals" name="test_rounds_half_up" time="0.001" /><testcase classname="tests.test_totals" name="test_discount" time="0.000"><skipped type="pytest.skip" message="flaky">tests/test_totals.py:12: flaky</skipped></testcase></testsuite></testsuites>
            """);

        Assert.Equal(
            [new TestOutcome("src/totals.test.ts.totals > rounds half up", true), new TestOutcome("src/totals.test.ts.totals > applies a discount", false, Skipped: true)],
            vitest);
        Assert.Equal(
            [new TestOutcome("tests.test_totals.test_rounds_half_up", true), new TestOutcome("tests.test_totals.test_discount", false, Skipped: true)],
            pytest);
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
    public void Junit_gives_class_and_name_counts_failures_and_errors_and_skipped_tests()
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
            [new TestOutcome("export.writes csv", true), new TestOutcome("export.rounds", false), new TestOutcome("export.crashes", false), new TestOutcome("export.later", false, Skipped: true)],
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

    [Fact]
    public void A_test_skipped_in_one_file_and_run_in_another_counts_as_run()
    {
        Write("a/run1.trx", """<TestRun><Results><UnitTestResult testName="T.A" outcome="NotExecuted" /><UnitTestResult testName="T.B" outcome="NotExecuted" /></Results></TestRun>""");
        Write("b/run2.xml", """<testsuite><testcase classname="T" name="A" /></testsuite>""");

        var outcomes = TestResults.Read(_directory)!;

        Assert.Equal([new TestOutcome("T.A", true), new TestOutcome("T.B", false, Skipped: true)], outcomes.OrderBy(o => o.Name));
    }


    private void Write(string path, string content)
    {
        var full = Path.Combine(_directory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static IReadOnlyList<TestOutcome>? Parse(string xml) => TestResults.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
}
