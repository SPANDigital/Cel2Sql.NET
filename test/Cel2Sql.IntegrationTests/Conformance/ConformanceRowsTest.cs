using Cel2Sql.Conformance;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;
using Xunit.Abstractions;

namespace Cel2Sql.IntegrationTests.Conformance;

/// <summary>
/// The rows checks of the shared conformance suite: for each case with <c>rows</c>, run
/// <c>SELECT id FROM &lt;dataset&gt; WHERE &lt;generated SQL&gt;</c> on a real engine, and again with
/// the parameterized SQL and its bound values when the case has <c>params</c>.
///
/// A test is one case on one engine, and is the same unit that Cel2Sql.Tests checks without a
/// database: the text and parameter checks run again here and count together with the rows
/// check, because gaps.yaml lists a case on a dialect as a whole. Outcomes are reported as in
/// <c>Cel2Sql.Tests.Conformance.ConformanceTest</c>: an expected failure and a unit that is
/// not asserted are skipped tests with the reason, never passes.
/// </summary>
public abstract class ConformanceRowsTestBase
{
    private static readonly ConformanceRunner Runner = new(ConformanceSuite.Instance);

    private readonly IConformanceRowsEngine _engine;
    private readonly ITestOutputHelper _output;

    protected ConformanceRowsTestBase(IConformanceRowsEngine engine, ITestOutputHelper output)
    {
        _engine = engine;
        _output = output;
    }

    /// <summary>The ids of the cases that name a rows check. Each engine class runs them all.</summary>
    public static IEnumerable<object[]> RowsCases() =>
        ConformanceSuite.Instance.Cases.Where(c => c.Rows != null).Select(c => new object[] { c.Id });

    protected void RunUnit(string caseId)
    {
        Skip.If(_engine.Unavailable != null, _engine.Unavailable);
        SuiteCase c = Runner.Suite.CasesById[caseId];
        UnitResult result = Runner.Evaluate(c, _engine.Name, _engine.QueryIds);
        Verdict verdict = Runner.Judge(result, rowsExecuted: true);

        _output.WriteLine("cel: " + c.Cel);
        foreach (string line in result.Produced)
        {
            _output.WriteLine(line);
        }
        _output.WriteLine(verdict.Outcome + ": " + verdict.Message);

        if (verdict.Outcome == UnitOutcome.Failed)
        {
            Assert.Fail(verdict.Message);
        }
        if (verdict.Outcome == UnitOutcome.Passed && !result.RowsApply)
        {
            // The text matched, but the suite asserts no rows on this engine for this case.
            Skip.If(true, "the suite asserts no rows check for this case on " + _engine.Name);
        }
        Skip.If(verdict.Outcome != UnitOutcome.Passed, verdict.Message);
    }

    /// <summary>Writes the counts for this engine. Runs the units again; see ConformanceTest.Summary.</summary>
    protected void WriteSummary()
    {
        Skip.If(_engine.Unavailable != null, _engine.Unavailable);
        var tally = new ConformanceTally();
        int withRows = 0;
        foreach (SuiteCase c in Runner.Suite.Cases.Where(c => c.Rows != null))
        {
            UnitResult result = Runner.Evaluate(c, _engine.Name, _engine.QueryIds);
            Verdict verdict = Runner.Judge(result, rowsExecuted: true);
            if (verdict.Outcome == UnitOutcome.Passed && !result.RowsApply)
            {
                verdict = new Verdict(UnitOutcome.Skipped, "no rows check on this engine", "no rows check on this engine");
            }
            if (result.RowsApply)
            {
                withRows++;
            }
            if (verdict.Outcome == UnitOutcome.Failed)
            {
                _output.WriteLine(verdict.Message);
            }
            tally.Add(result, verdict);
        }
        string summary = tally.Render(
            Runner.Suite, "cases with a rows check, on " + _engine.Name, new[] { _engine.Name }, rowsExecuted: true);
        _output.WriteLine(summary);
        ConformanceTally.PublishToJobSummary("Conformance suite: rows on " + _engine.Name, summary);

        // The checks ran: a suite without rows cases must not look like a clean run.
        Assert.True(withRows > 0, "no case asserts rows on " + _engine.Name);
    }
}

public sealed class PostgresConformanceRowsTest
    : ConformanceRowsTestBase, IClassFixture<ConformanceEngine<PostgresFixture>>
{
    public PostgresConformanceRowsTest(ConformanceEngine<PostgresFixture> engine, ITestOutputHelper output)
        : base(engine, output) { }

    [SkippableTheory]
    [MemberData(nameof(RowsCases))]
    public void Rows(string caseId) => RunUnit(caseId);

    [SkippableFact]
    public void Summary() => WriteSummary();
}

public sealed class MySqlConformanceRowsTest
    : ConformanceRowsTestBase, IClassFixture<ConformanceEngine<MySqlFixture>>
{
    public MySqlConformanceRowsTest(ConformanceEngine<MySqlFixture> engine, ITestOutputHelper output)
        : base(engine, output) { }

    [SkippableTheory]
    [MemberData(nameof(RowsCases))]
    public void Rows(string caseId) => RunUnit(caseId);

    [SkippableFact]
    public void Summary() => WriteSummary();
}

public sealed class SqliteConformanceRowsTest
    : ConformanceRowsTestBase, IClassFixture<ConformanceEngine<SqliteFixture>>
{
    public SqliteConformanceRowsTest(ConformanceEngine<SqliteFixture> engine, ITestOutputHelper output)
        : base(engine, output) { }

    [SkippableTheory]
    [MemberData(nameof(RowsCases))]
    public void Rows(string caseId) => RunUnit(caseId);

    [SkippableFact]
    public void Summary() => WriteSummary();
}

public sealed class DuckDbConformanceRowsTest
    : ConformanceRowsTestBase, IClassFixture<ConformanceEngine<DuckDbFixture>>
{
    public DuckDbConformanceRowsTest(ConformanceEngine<DuckDbFixture> engine, ITestOutputHelper output)
        : base(engine, output) { }

    [SkippableTheory]
    [MemberData(nameof(RowsCases))]
    public void Rows(string caseId) => RunUnit(caseId);

    [SkippableFact]
    public void Summary() => WriteSummary();
}

/// <summary>
/// The test classes that use the one OpenSearch node: they share the engine, which loads the
/// suite's indices once, and do not run in parallel with each other.
/// </summary>
[CollectionDefinition(Name)]
public sealed class OpenSearchCollection : ICollectionFixture<OpenSearchConformanceEngine>
{
    public const string Name = "OpenSearch";
}

/// <summary>
/// OpenSearch is opt-in, as its node is large and slow to start: see
/// <see cref="OpenSearchConformanceEngine"/>. Without a node every test here is skipped.
/// </summary>
[Collection(OpenSearchCollection.Name)]
public sealed class OpenSearchConformanceRowsTest : ConformanceRowsTestBase
{
    public OpenSearchConformanceRowsTest(OpenSearchConformanceEngine engine, ITestOutputHelper output)
        : base(engine, output) { }

    [SkippableTheory]
    [MemberData(nameof(RowsCases))]
    public void Rows(string caseId) => RunUnit(caseId);

    [SkippableFact]
    public void Summary() => WriteSummary();
}
