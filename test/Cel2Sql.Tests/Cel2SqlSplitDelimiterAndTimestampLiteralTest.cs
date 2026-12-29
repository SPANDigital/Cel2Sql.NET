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
    [InlineData(@"name.split(""\\"").size()", @"array_size(split(name, '\\\\'))")]
    [InlineData(@"name.split(""[x]{2}"")[0]", @"get(split(name, '\\[x\\]\\{2\\}'), 0)")]
    [InlineData(@"name.split(""--"")[0]", @"get(split(name, '--'), 0)")]
    public void Spark_LiteralDelimiterIsQuoted(string cel, string expectedSql) =>
        Convert(cel, TestDialects.Spark).Should().Be(expectedSql);

    [Fact]
    public void Spark_LiteralDelimiterIsQuotedWhenBound()
    {
        var result = Cel2SqlConverter.ConvertParameterized(Env.Compile(@"name.split(""a.b"", 3)[0] == ""x"""),
            o => o.WithDialect(TestDialects.Get(TestDialects.Spark)));
        result.Sql.Should().Be("get(split(name, ?, 3), 0) = ?");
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
            .Should().Be("array_size(CASE WHEN name IS NOT NULL THEN array(name) END) = 1");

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
    [InlineData(TestDialects.PostgreSql, "2024-01-01T10:00:00.123456Z", "CAST('2024-01-01T10:00:00.123456Z' AS TIMESTAMP WITH TIME ZONE)")]
    public void TimestampLiteral_FormFollowsTheFraction(string dialect, string literal, string expectedSql) =>
        Convert($"created_at == timestamp(\"{literal}\")", dialect).Should().Be("created_at = " + expectedSql);

    /// <summary>
    /// On SQLite the form of a literal outside a comparison follows its fraction (conformance
    /// SPEC.md, "Timestamp literals"): <c>datetime(s)</c> for none, <c>strftime(...)</c> for up
    /// to three digits, trailing zeros not counted.
    /// </summary>
    [Theory]
    [InlineData("2024-01-01T10:00:00Z", "datetime('2024-01-01T10:00:00Z')")]
    [InlineData("2024-01-01T10:00:00.000Z", "datetime('2024-01-01T10:00:00.000Z')")]
    [InlineData("2024-01-01T10:00:00.1200Z", "strftime('%Y-%m-%d %H:%M:%f', '2024-01-01T10:00:00.1200Z')")]
    public void Sqlite_TimestampLiteralOutsideAComparison_FormFollowsTheFraction(string literal, string expectedSql) =>
        Convert($"timestamp(\"{literal}\").getHours() == 10", TestDialects.Sqlite)
            .Should().Be($"CAST(strftime('%H', {expectedSql}) AS INTEGER) = 10");

    [Theory]
    [InlineData(@"created_at == timestamp(""2024-01-01T10:00:00.0001Z"")")]
    [InlineData(@"timestamp(""2024-01-01T10:00:00.0001Z"").getHours() == 10")]
    public void Sqlite_TimestampLiteralFinerThanAMillisecond_IsUnsupported(string cel)
    {
        var convert = () => Convert(cel, TestDialects.Sqlite);
        convert.Should().Throw<ConversionException>().Which.Message.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    /// <summary>
    /// A string that is not a literal keeps the cast that holds any fraction: its fraction is
    /// known only when the query runs, so MySQL writes <c>DATETIME(6)</c>, which <c>DATETIME</c>
    /// would round (conformance SPEC.md, "Timestamp literals"). In a comparison on SQLite
    /// <c>julianday()</c> reads the string itself, as <c>datetime()</c> would drop its fraction;
    /// outside one it keeps <c>datetime()</c>.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.MySql, "created_at == timestamp(name)", "created_at = CAST(name AS DATETIME(6))")]
    [InlineData(TestDialects.Sqlite, "created_at == timestamp(name)", "julianday(created_at) = julianday(name)")]
    [InlineData(TestDialects.Sqlite, "timestamp(name).getHours() == 8", "CAST(strftime('%H', datetime(name)) AS INTEGER) = 8")]
    public void TimestampOfANonLiteral_KeepsThePlainCast(string dialect, string cel, string expectedSql) =>
        Convert(cel, dialect).Should().Be(expectedSql);

    /// <summary>
    /// On SQLite a comparison of two timestamps compares the <c>julianday()</c> of each side,
    /// whatever the sides are: a literal as it is written, and a timestamp moved by durations as
    /// <c>julianday(x, m1, m2, ...)</c>, a duration under a second in seconds with its fraction
    /// (conformance SPEC.md, "Timestamp comparisons on SQLite", "Durations").
    /// </summary>
    [Theory]
    [InlineData(@"timestamp(""2024-03-08T15:25:07.500Z"") + duration(""1s"") == timestamp(""2024-03-08T15:25:08.500Z"")",
        "julianday('2024-03-08T15:25:07.500Z', '+1 seconds') = julianday('2024-03-08T15:25:08.500Z')")]
    [InlineData(@"created_at < timestamp(""2024-01-01T00:19:59.600Z"") - duration(""1h"") - duration(""-1h"")",
        "julianday(created_at) < julianday('2024-01-01T00:19:59.600Z', '-1 hours', '+1 hours')")]
    [InlineData(@"duration(""1s"") + timestamp(""2024-03-08T15:25:07.5Z"") > created_at",
        "julianday('2024-03-08T15:25:07.5Z', '+1 seconds') > julianday(created_at)")]
    [InlineData(@"created_at + duration(""250ms"") <= timestamp(""2024-01-01T00:20:00.600Z"")",
        "julianday(created_at, '+0.25 seconds') <= julianday('2024-01-01T00:20:00.600Z')")]
    [InlineData(@"created_at - duration(""1500ms"") >= created_at",
        "julianday(created_at, '-1.5 seconds') >= julianday(created_at)")]
    [InlineData(@"timestamp(name) + duration(""1s"") > created_at",
        "julianday(name, '+1 seconds') > julianday(created_at)")]
    [InlineData(@"timestamp(name) == timestamp(""2024-05-01T08:00:07.100Z"")",
        "julianday(name) = julianday('2024-05-01T08:00:07.100Z')")]
    [InlineData(@"timestamp(name + ""Z"") - duration(""50ms"") != updated_at",
        "julianday(name || 'Z', '-0.05 seconds') != julianday(updated_at)")]
    [InlineData(@"created_at != timestamp(""2024-01-01T00:20:00Z"")",
        "julianday(created_at) != julianday('2024-01-01T00:20:00Z')")]
    [InlineData(@"created_at != created_at",
        "julianday(created_at) IS NOT julianday(created_at)")]
    public void Sqlite_TimestampComparison_ComparesJulianDays(string cel, string expectedSql) =>
        Convert(cel, TestDialects.Sqlite).Should().Be(expectedSql);

    /// <summary>A literal bound as a parameter is <c>julianday(?)</c> by the same rule.</summary>
    [Fact]
    public void Sqlite_TimestampComparison_ComparesJulianDaysWhenBound()
    {
        var result = Cel2SqlConverter.ConvertParameterized(
            Env.Compile(@"timestamp(""2024-03-08T15:25:07.500Z"") + duration(""1s"") == timestamp(""2024-03-08T15:25:08.500Z"")"),
            o => o.WithDialect(TestDialects.Get(TestDialects.Sqlite)));
        result.Sql.Should().Be("julianday(?, '+1 seconds') = julianday(?)");
        result.Parameters.Should().Equal("2024-03-08T15:25:07.500Z", "2024-03-08T15:25:08.500Z");
    }

    /// <summary>
    /// On SQLite, outside a comparison, arithmetic on a timestamp is always
    /// <c>strftime('%Y-%m-%d %H:%M:%f', x, m)</c>, one call per move, whatever <c>x</c> is: a literal
    /// with a fraction keeps it, where <c>datetime()</c> would drop it (conformance SPEC.md,
    /// "Durations", "Outside a comparison on SQLite").
    /// </summary>
    [Theory]
    [InlineData(@"(timestamp(""2024-03-08T15:25:07.500Z"") + duration(""1s"")).getHours() == 15",
        "CAST(strftime('%H', strftime('%Y-%m-%d %H:%M:%f', strftime('%Y-%m-%d %H:%M:%f', '2024-03-08T15:25:07.500Z'), '+1 seconds')) AS INTEGER) = 15")]
    [InlineData(@"(timestamp(""2024-01-01T00:19:59.600Z"") - duration(""1h"") - duration(""-1h"")).getHours() == 0",
        "CAST(strftime('%H', strftime('%Y-%m-%d %H:%M:%f', strftime('%Y-%m-%d %H:%M:%f',"
        + " strftime('%Y-%m-%d %H:%M:%f', '2024-01-01T00:19:59.600Z'), '-1 hours'), '+1 hours')) AS INTEGER) = 0")]
    [InlineData(@"(timestamp(""2024-01-01T00:20:00Z"") + duration(""1s"")).getHours() == 0",
        "CAST(strftime('%H', strftime('%Y-%m-%d %H:%M:%f', datetime('2024-01-01T00:20:00Z'), '+1 seconds')) AS INTEGER) = 0")]
    [InlineData(@"(timestamp(name) + duration(""1s"")).getHours() == 0",
        "CAST(strftime('%H', strftime('%Y-%m-%d %H:%M:%f', datetime(name), '+1 seconds')) AS INTEGER) = 0")]
    public void Sqlite_ArithmeticOnAFractionalLiteral_KeepsTheFraction(string cel, string expectedSql) =>
        Convert(cel, TestDialects.Sqlite).Should().Be(expectedSql);

    /// <summary>
    /// On SQLite, outside a comparison, arithmetic by a duration with a fraction of a second keeps
    /// the fraction: <c>strftime('%Y-%m-%d %H:%M:%f', x, m)</c>, where <c>datetime()</c> would add
    /// it and drop it (conformance SPEC.md, "Durations"). A whole duration takes the same form,
    /// as <c>datetime()</c> would drop the column's own fraction (SPEC.md, "Outside a comparison
    /// on SQLite").
    /// </summary>
    [Theory]
    [InlineData(@"(timestamp(""2024-03-08T15:25:07Z"") + duration(""100ms"")).getMilliseconds() == 100",
        "CAST(substr(strftime('%f', strftime('%Y-%m-%d %H:%M:%f', datetime('2024-03-08T15:25:07Z'), '+0.1 seconds')), 4) AS INTEGER) = 100")]
    [InlineData(@"(updated_at + duration(""100ms"")).getMilliseconds() == 200",
        "CAST(substr(strftime('%f', strftime('%Y-%m-%d %H:%M:%f', updated_at, '+0.1 seconds')), 4) AS INTEGER) = 200")]
    [InlineData(@"(created_at - duration(""1500ms"")).getMilliseconds() == 500",
        "CAST(substr(strftime('%f', strftime('%Y-%m-%d %H:%M:%f', created_at, '-1.5 seconds')), 4) AS INTEGER) = 500")]
    [InlineData(@"(created_at - duration(""-250ms"") + duration(""1h"")).getHours() == 1",
        "CAST(strftime('%H', strftime('%Y-%m-%d %H:%M:%f', strftime('%Y-%m-%d %H:%M:%f', created_at, '+0.25 seconds'), '+1 hours')) AS INTEGER) = 1")]
    [InlineData(@"(created_at + duration(""1h"")).getMilliseconds() == 0",
        "CAST(substr(strftime('%f', strftime('%Y-%m-%d %H:%M:%f', created_at, '+1 hours')), 4) AS INTEGER) = 0")]
    [InlineData(@"(created_at + duration(""2s"")).getSeconds() == 2",
        "CAST(strftime('%S', strftime('%Y-%m-%d %H:%M:%f', created_at, '+2 seconds')) AS INTEGER) = 2")]
    [InlineData(@"(created_at - duration(""1h"") + duration(""30m"")).getHours() == 1",
        "CAST(strftime('%H', strftime('%Y-%m-%d %H:%M:%f', strftime('%Y-%m-%d %H:%M:%f', created_at, '-1 hours'), '+30 minutes')) AS INTEGER) = 1")]
    public void Sqlite_ArithmeticByASubSecondDuration_KeepsTheFraction(string cel, string expectedSql) =>
        Convert(cel, TestDialects.Sqlite).Should().Be(expectedSql);

    [Fact]
    public void Sqlite_ArithmeticByASubSecondDuration_KeepsTheFractionWhenBound()
    {
        var result = Cel2SqlConverter.ConvertParameterized(
            Env.Compile(@"(timestamp(""2024-03-08T15:25:07Z"") + duration(""100ms"")).getMilliseconds() == 100"),
            o => o.WithDialect(TestDialects.Get(TestDialects.Sqlite)));
        result.Sql.Should().Be("CAST(substr(strftime('%f', strftime('%Y-%m-%d %H:%M:%f', datetime(?), '+0.1 seconds')), 4) AS INTEGER) = ?");
        result.Parameters.Should().Equal("2024-03-08T15:25:07Z", 100L);
    }

    /// <summary>An environment with a JSON map of dyn values and an int, for <c>timestamp()</c> of them.</summary>
    private static readonly CelEnvironment DynEnv = CelEnvironment.NewBuilder()
        .AddVariable("page", CelVarType.Map(CelVarType.String, CelVarType.Dyn))
        .AddVariable("created_at", CelVarType.Timestamp)
        .AddVariable("age", CelVarType.Int)
        .Build();

    /// <summary>
    /// In a comparison on SQLite <c>timestamp(x)</c> of a dyn value, such as a field of a JSON
    /// map, is <c>julianday(x)</c> like that of a string, as <c>datetime(x)</c> would drop its
    /// fraction; outside a comparison it keeps <c>datetime(x)</c>. <c>timestamp(n)</c> of an int is
    /// <c>julianday(n, 'unixepoch')</c> (conformance SPEC.md, "Timestamps from numbers").
    /// </summary>
    [Theory]
    [InlineData(@"timestamp(page.when) == created_at",
        "julianday(json_extract(page, '$.when')) = julianday(created_at)")]
    [InlineData(@"timestamp(page.when) - duration(""100ms"") < timestamp(""2024-05-01T08:00:07.100Z"")",
        "julianday(json_extract(page, '$.when'), '-0.1 seconds') < julianday('2024-05-01T08:00:07.100Z')")]
    [InlineData(@"timestamp(page.when).getHours() == 8",
        "CAST(strftime('%H', datetime(json_extract(page, '$.when'))) AS INTEGER) = 8")]
    [InlineData(@"timestamp(age) == created_at",
        "julianday(age, 'unixepoch') = julianday(created_at)")]
    public void Sqlite_TimestampOfADynValue_ComparesItsText(string cel, string expectedSql) =>
        Cel2SqlConverter.Convert(DynEnv.Compile(cel),
                o => o.WithDialect(TestDialects.Get(TestDialects.Sqlite)).WithJsonVariables("page"))
            .Should().Be(expectedSql);
}
