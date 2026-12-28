using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Errors;
using Cel2Sql.Tests.Conformance;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// <c>timestamp(ts)</c> of a timestamp, the depth a comparison of two timestamps counts, and
/// durations finer than a dialect keeps (conformance SPEC.md, "Timestamp literals", "Timestamp
/// comparisons on SQLite", "Durations finer than a dialect keeps"), in positions the suite's
/// cases do not reach. Mirrors the v0.19.0 tests of Cel2SqlDialectSemanticsTest.java, which
/// port the review fixes of cel2sql (Go) #268.
/// </summary>
public class Cel2SqlTimestampNormalizationTest
{
    /// <summary>The suite's <c>default</c> environment: <c>created_at</c> and <c>updated_at</c> are timestamps.</summary>
    private static readonly CelEnvironment Env =
        ConformanceEnvironments.Build(ConformanceSuite.Instance.Environments["default"], false);

    private static string Convert(string cel, string dialect, int? maxDepth = null)
    {
        CelAst ast = Env.Compile(cel);
        Action<ConvertOptions> options = o =>
        {
            o.WithDialect(TestDialects.Get(dialect));
            if (maxDepth is int depth)
            {
                o.WithMaxDepth(depth);
            }
        };
        string sql = Cel2SqlConverter.Convert(ast, options);
        Cel2SqlConverter.ConvertParameterized(ast, options);
        return sql;
    }

    /// <summary>
    /// <c>timestamp(ts)</c> of a timestamp is <c>ts</c> alone on every dialect: MySQL's
    /// <c>CAST(x AS DATETIME)</c> rounded the fraction and SQLite's <c>datetime(x)</c> dropped it.
    /// On SQLite, in a comparison, an identity cast around or between moves is stepped through
    /// while the moves are collected: it was <c>julianday(datetime(created_at, '+1 seconds'))</c>.
    /// </summary>
    [Theory]
    [InlineData("timestamp(created_at) == created_at", TestDialects.PostgreSql, "created_at = created_at")]
    [InlineData("timestamp(created_at) == created_at", TestDialects.MySql, "created_at = created_at")]
    [InlineData("timestamp(created_at) == created_at", TestDialects.Sqlite, "julianday(created_at) = julianday(created_at)")]
    [InlineData("timestamp(created_at) == created_at", TestDialects.DuckDb, "created_at = created_at")]
    [InlineData("timestamp(created_at) == created_at", TestDialects.BigQuery, "created_at = created_at")]
    [InlineData("timestamp(created_at) == created_at", TestDialects.Spark, "created_at = created_at")]
    [InlineData("timestamp(created_at).getHours() == 1", TestDialects.MySql, "EXTRACT(HOUR FROM created_at) = 1")]
    [InlineData(@"timestamp(created_at + duration(""1h"")).getHours() == 1", TestDialects.PostgreSql,
        "EXTRACT(HOUR FROM (created_at + INTERVAL '1 HOUR')) = 1")]
    // The call grouped an operator argument, and the parentheses keep that grouping: without them
    // the right-hand subtraction was created_at - updated_at + INTERVAL '1 HOUR'.
    [InlineData(@"created_at - timestamp(updated_at + duration(""1h"")) > duration(""0s"")", TestDialects.PostgreSql,
        "created_at - (updated_at + INTERVAL '1 HOUR') > INTERVAL '0 HOUR'")]
    [InlineData(@"created_at - timestamp(updated_at + duration(""1h"")) > duration(""0s"")", TestDialects.DuckDb,
        "created_at - (updated_at + INTERVAL 1 HOUR) > INTERVAL 0 HOUR")]
    [InlineData(@"timestamp(age > 1 ? created_at : updated_at) == created_at", TestDialects.PostgreSql,
        "(CASE age > 1 WHEN TRUE THEN created_at WHEN FALSE THEN updated_at END) = created_at")]
    [InlineData(@"timestamp(created_at + duration(""1s"")) == timestamp(""2024-01-01T00:20:01.100Z"")", TestDialects.Sqlite,
        "julianday(created_at, '+1 seconds') = julianday('2024-01-01T00:20:01.100Z')")]
    [InlineData(@"timestamp(timestamp(created_at - duration(""1h"")) + duration(""2h"")) - duration(""1s"") > created_at",
        TestDialects.Sqlite, "julianday(created_at, '-1 hours', '+2 hours', '-1 seconds') > julianday(created_at)")]
    [InlineData(@"timestamp(timestamp(""2024-01-01T00:20:00.1Z"")) < created_at", TestDialects.Sqlite,
        "julianday('2024-01-01T00:20:00.1Z') < julianday(created_at)")]
    [InlineData(@"timestamp(created_at + duration(""1s"")).getMilliseconds() == 100", TestDialects.Sqlite,
        "CAST(substr(strftime('%f', (strftime('%Y-%m-%d %H:%M:%f', created_at, '+1 seconds'))), 4) AS INTEGER) = 100")]
    public void TimestampOfATimestamp_IsItsArgument(string cel, string dialect, string expectedSql) =>
        Convert(cel, dialect).Should().Be(expectedSql);

    /// <summary>
    /// The comparison writer counts each node toward the depth limit once, as on PostgreSQL: a
    /// comparison of two columns is depth 2 (it counted the operands twice on SQLite, failing at
    /// 2), and each identity cast or move it steps through is one level more, as visiting it
    /// would be (20 nested casts or moves passed max depth 10 on SQLite).
    /// </summary>
    [Theory]
    [InlineData(TestDialects.Sqlite)]
    [InlineData(TestDialects.PostgreSql)]
    public void TimestampComparison_CountsEachNodeOnce(string dialect)
    {
        string nested = "created_at";
        for (int i = 0; i < 20; i++)
        {
            nested = "timestamp(" + nested + ")";
        }
        string deepCasts = nested + " == updated_at";
        string deepMoves = "created_at" + string.Concat(Enumerable.Repeat(@" + duration(""1s"")", 20)) + " == updated_at";

        Convert("created_at == updated_at", dialect, 2).Should().NotBeEmpty();
        AssertDepthExceeded("created_at == updated_at", dialect, 1);
        Convert(@"created_at + duration(""1s"") == updated_at", dialect, 3).Should().NotBeEmpty();
        AssertDepthExceeded(@"created_at + duration(""1s"") == updated_at", dialect, 2);
        AssertDepthExceeded(deepCasts, dialect, 10);
        Convert(deepCasts, dialect, 22).Should().NotBeEmpty();
        AssertDepthExceeded(deepMoves, dialect, 10);
        Convert(deepMoves, dialect, 22).Should().NotBeEmpty();
    }

    private static void AssertDepthExceeded(string cel, string dialect, int maxDepth)
    {
        var e = Assert.Throws<ConversionException>(() => Convert(cel, dialect, maxDepth));
        e.InternalDetails.Should().Contain("maximum recursion depth", "'{0}' on {1} with max depth {2}", cel, dialect, maxDepth);
    }

    /// <summary>
    /// A duration that is not a whole number of microseconds fails on every dialect, and on
    /// SQLite also one that is not a whole number of milliseconds, in a comparison or outside one:
    /// <c>INTERVAL 0 MICROSECOND</c> added nothing, and SQLite adds <c>'+0.0015 seconds'</c> as 2
    /// milliseconds.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.Sqlite)]
    [InlineData(TestDialects.DuckDb)]
    [InlineData(TestDialects.BigQuery)]
    [InlineData(TestDialects.Spark)]
    public void DurationFinerThanAMicrosecond_IsUnsupported(string dialect)
    {
        foreach (string cel in new[]
        {
            @"created_at + duration(""1ns"") > created_at",
            @"created_at - duration(""1500ns"") > created_at",
            @"(created_at + duration(""1us1ns"")).getHours() == 1",
        })
        {
            AssertUnsupported(cel, dialect);
        }
    }

    [Theory]
    [InlineData(@"created_at + duration(""1500us"") > created_at")]
    [InlineData(@"created_at - duration(""2us"") < timestamp(""2024-01-01T00:20:00Z"")")]
    [InlineData(@"(created_at + duration(""1500us"")).getMilliseconds() == 101")]
    public void Sqlite_DurationFinerThanAMillisecond_IsUnsupported(string cel) =>
        AssertUnsupported(cel, TestDialects.Sqlite);

    [Fact]
    public void DurationTheDialectKeeps_Converts()
    {
        Convert(@"created_at + duration(""1500us"") > created_at", TestDialects.PostgreSql)
            .Should().Be("created_at + INTERVAL '1500 MICROSECOND' > created_at");
        Convert(@"created_at + duration(""1500ms"") > created_at", TestDialects.Sqlite)
            .Should().Be("julianday(created_at, '+1.5 seconds') > julianday(created_at)");
    }

    private static void AssertUnsupported(string cel, string dialect)
    {
        var e = Assert.Throws<ConversionException>(() => Convert(cel, dialect));
        e.Message.Should().Be(ErrorMessages.UnsupportedDialectFeature, "'{0}' on {1}", cel, dialect);
    }
}
