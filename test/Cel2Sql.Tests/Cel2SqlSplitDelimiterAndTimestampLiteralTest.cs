using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Errors;
using Cel2Sql.Tests.Conformance;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// The delimiter of a split on Spark (conformance SPEC.md, "Splitting a string", "The delimiter
/// on Spark") and the forms of a timestamp literal on MySQL and SQLite ("Timestamp literals"),
/// in positions and with values the suite's cases do not reach.
/// </summary>
public class Cel2SqlSplitDelimiterAndTimestampLiteralTest
{
    /// <summary>The suite's <c>default</c> environment with the strings extension, which declares <c>split</c>.</summary>
    private static readonly CelEnvironment Env =
        ConformanceEnvironments.Build(ConformanceSuite.Instance.Environments["default"], true);

    private static string Convert(string cel, string dialect) =>
        Cel2SqlConverter.Convert(Env.Compile(cel), o => o.WithDialect(TestDialects.Get(dialect)));

    [Theory]
    // Each of \^$.|?*+()[]{} gets a backslash; Spark's string literal then doubles each backslash.
    [InlineData(@"name.split(""a|b"", 2)", @"split(name, 'a\\|b', 2)")]
    [InlineData(@"name.split(""\\"").size()", @"size(split(name, '\\\\'))")]
    [InlineData(@"name.split(""[x]{2}"")[0]", @"split(name, '\\[x\\]\\{2\\}')[0]")]
    [InlineData(@"name.split(""--"")[0]", @"split(name, '--')[0]")]
    public void Spark_LiteralDelimiterIsQuoted(string cel, string expectedSql) =>
        Convert(cel, TestDialects.Spark).Should().Be(expectedSql);

    [Fact]
    public void Spark_LiteralDelimiterIsQuotedWhenBound()
    {
        var result = Cel2SqlConverter.ConvertParameterized(Env.Compile(@"name.split(""a.b"", 3)[0] == ""x"""),
            o => o.WithDialect(TestDialects.Get(TestDialects.Spark)));
        result.Sql.Should().Be("split(name, ?, 3)[0] = ?");
        result.Parameters.Should().Equal(@"a\.b", "x");
    }

    [Fact]
    public void Spark_DelimiterThatIsNotALiteral_IsUnsupported()
    {
        var convert = () => Convert("name.split(pattern, 2).size() == 2", TestDialects.Spark);
        convert.Should().Throw<ConversionException>().Which.Message.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    /// <summary>A limit of 0 or 1 does not write the delimiter, so any delimiter will do.</summary>
    [Fact]
    public void Spark_LimitOfZeroOrOne_TakesAnyDelimiter() =>
        Convert("name.split(pattern, 1).size() == 1", TestDialects.Spark)
            .Should().Be("size(CASE WHEN name IS NOT NULL THEN array(name) END) = 1");

    /// <summary>The other dialects take the delimiter as text.</summary>
    [Fact]
    public void DuckDb_DelimiterIsNotQuoted() =>
        Convert(@"name.split(""."").size() == 2", TestDialects.DuckDb)
            .Should().Be("array_length(STRING_SPLIT(name, '.')) = 2");

    [Theory]
    [InlineData(TestDialects.MySql, "2024-01-01T10:00:00Z", "CAST('2024-01-01T10:00:00Z' AS DATETIME)")]
    [InlineData(TestDialects.MySql, "2024-01-01T10:00:00.000Z", "CAST('2024-01-01T10:00:00.000Z' AS DATETIME)")]
    [InlineData(TestDialects.MySql, "2024-01-01T10:00:00.5+02:00", "CAST('2024-01-01T10:00:00.5+02:00' AS DATETIME(6))")]
    [InlineData(TestDialects.MySql, "2024-01-01T10:00:00.000001Z", "CAST('2024-01-01T10:00:00.000001Z' AS DATETIME(6))")]
    [InlineData(TestDialects.Sqlite, "2024-01-01T10:00:00Z", "datetime('2024-01-01T10:00:00Z')")]
    [InlineData(TestDialects.Sqlite, "2024-01-01T10:00:00.000Z", "datetime('2024-01-01T10:00:00.000Z')")]
    [InlineData(TestDialects.Sqlite, "2024-01-01T10:00:00.1200Z", "strftime('%Y-%m-%d %H:%M:%f', '2024-01-01T10:00:00.1200Z')")]
    [InlineData(TestDialects.PostgreSql, "2024-01-01T10:00:00.123456Z", "CAST('2024-01-01T10:00:00.123456Z' AS TIMESTAMP WITH TIME ZONE)")]
    public void TimestampLiteral_FormFollowsTheFraction(string dialect, string literal, string expectedSql) =>
        Convert($"created_at == timestamp(\"{literal}\")", dialect).Should().Be("created_at = " + expectedSql);

    [Fact]
    public void Sqlite_TimestampLiteralFinerThanAMillisecond_IsUnsupported()
    {
        var convert = () => Convert(@"created_at == timestamp(""2024-01-01T10:00:00.0001Z"")", TestDialects.Sqlite);
        convert.Should().Throw<ConversionException>().Which.Message.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    /// <summary>A string that is not a literal keeps the plain cast: its fraction is known only when the query runs.</summary>
    [Theory]
    [InlineData(TestDialects.MySql, "created_at = CAST(name AS DATETIME)")]
    [InlineData(TestDialects.Sqlite, "created_at = datetime(name)")]
    public void TimestampOfANonLiteral_KeepsThePlainCast(string dialect, string expectedSql) =>
        Convert("created_at == timestamp(name)", dialect).Should().Be(expectedSql);
}
