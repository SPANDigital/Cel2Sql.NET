using AwesomeAssertions;
using Cel2Sql.Conformance;
using Cel2Sql.IntegrationTests.Conformance;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;

namespace Cel2Sql.IntegrationTests;

/// <summary>
/// Runs, on a real engine, the rules of conformance SPEC.md, "Rewriting regular expressions" and
/// "Timestamp literals" (suite v0.17.0) on patterns and literals the suite's cases do not reach:
/// <c>\B</c>, which PostgreSQL writes <c>\Y</c> (zero-width; a bracket expression would consume a
/// character), a <c>]</c> first in a bracket expression that holds a class escape, a quantified
/// non-capturing group, timestamp literals with a fraction of zeros and of one digit, and
/// arithmetic on a timestamp literal with a fraction or by a duration under a second (SQLite's
/// <c>datetime()</c> dropped the fraction), and <c>timestamp(ts)</c> of a timestamp (suite
/// v0.19.0). The
/// data are the suite's fixtures (dataset <c>people</c>), loaded by
/// <see cref="ConformanceEngine{TFixture}"/>; the expected ids are CEL's. Each check runs with
/// inline SQL and with bound parameters.
/// </summary>
public abstract class RegexAndTimestampLiteralIntegrationTestBase
{
    private readonly IConformanceRowsEngine _engine;

    protected RegexAndTimestampLiteralIntegrationTestBase(IConformanceRowsEngine engine) => _engine = engine;

    /// <summary>Patterns; SQLite has no regular expressions.</summary>
    public static IEnumerable<object[]> RegexCases() => new[]
    {
        // "es" inside a word: "run test now" and "testing". [^[:alnum:]_]es, the old PostgreSQL
        // form of \Bes, selected neither.
        new object[] { "name.matches(\"\\\\Bes\")", new long[] { 17, 18 } },
        new object[] { "name.matches(\"\\\\btest\\\\b\")", new long[] { 17 } },
        // ] first in a bracket expression is a member, and \d inside one is left to the engine.
        new object[] { "name.matches(\"^[]\\\\d-]+$\")", new long[] { 5, 19 } },
        new object[] { "name.matches(\"(?:es)+t\")", new long[] { 17, 18 } },
    };

    /// <summary>
    /// Timestamp literals: a fraction of zeros only, a fraction of one digit, arithmetic on a
    /// literal with a fraction, and arithmetic by a duration under a second.
    /// </summary>
    public static IEnumerable<object[]> TimestampCases() => new[]
    {
        new object[] { "created_at == timestamp(\"2024-01-01T10:00:00.000Z\")", new long[] { 1 } },
        // Row 23 is 15:25:07.123. CAST(s AS DATETIME) rounded both bounds to 07 on MySQL.
        new object[]
        {
            "created_at >= timestamp(\"2024-03-08T15:25:07.1Z\") && created_at < timestamp(\"2024-03-08T15:25:07.2Z\")",
            new long[] { 23 },
        },
        new object[]
        {
            "created_at > timestamp(\"2024-03-08T15:25:07.2Z\") && created_at < timestamp(\"2024-03-09T00:00:00Z\")",
            Array.Empty<long>(),
        },
        // SQLite: arithmetic on a literal with a fraction was datetime(), which dropped it:
        // 15:25:06.123 plus a second was 15:25:07, and row 23 was not selected; and the sum of
        // two literals equalled no literal.
        new object[] { "created_at == timestamp(\"2024-03-08T15:25:06.123Z\") + duration(\"1s\")", new long[] { 23 } },
        new object[]
        {
            "created_at == timestamp(\"2024-03-08T16:25:08.123Z\") - duration(\"1h\") - duration(\"1s\")",
            new long[] { 23 },
        },
        new object[]
        {
            "created_at == timestamp(\"2024-03-08T15:25:07.123Z\")"
                + " && timestamp(\"2024-03-08T15:25:07.500Z\") + duration(\"1s\") == timestamp(\"2024-03-08T15:25:08.500Z\")",
            new long[] { 23 },
        },
        // SQLite: arithmetic by a duration under a second, outside a comparison, was
        // datetime(x, '+0.1 seconds'), which added the fraction and dropped it, so the
        // milliseconds were 0 on every row. updated_at of row 1 is 08:00:07.1, of rows 2, 3 and 4
        // 07.12, 07 and 07.123; the others are null.
        new object[] { "(updated_at + duration(\"100ms\")).getMilliseconds() == 200", new long[] { 1 } },
        new object[]
        {
            "(timestamp(\"2024-03-08T15:25:07Z\") + duration(\"100ms\")).getMilliseconds() == 100",
            Enumerable.Range(1, 29).Select(i => (long)i).ToArray(),
        },
        // SQLite: a whole-unit move keeps the column's fraction too: datetime(updated_at,
        // '+1 hours') dropped it (SPEC.md, "Durations", "Outside a comparison on SQLite").
        new object[] { "(updated_at - duration(\"30m\")).getMilliseconds() == 123", new long[] { 4 } },
        new object[] { "(updated_at + duration(\"1h\") - duration(\"1m\")).getMilliseconds() == 120", new long[] { 2 } },
    };

    /// <summary>
    /// <c>timestamp(ts)</c> of a timestamp is <c>ts</c> alone (conformance SPEC.md, "Timestamp
    /// literals"): MySQL's <c>CAST(x AS DATETIME)</c> rounded the fraction, and on SQLite, in a
    /// comparison, an identity cast around or between moves was
    /// <c>julianday(datetime(x, m))</c>, which dropped it; the moves are now collected through
    /// it, <c>julianday(x, m1, m2)</c>.
    /// </summary>
    public static IEnumerable<object[]> IdentityTimestampCastCases() => new[]
    {
        new object[] { "timestamp(updated_at) == updated_at", new long[] { 1, 2, 3, 4 } },
        new object[] { "timestamp(updated_at + duration(\"1s\")) == timestamp(\"2024-05-01T08:00:08.100Z\")", new long[] { 1 } },
        new object[] { "timestamp(updated_at + duration(\"1s\")) - duration(\"1s\") == updated_at", new long[] { 1, 2, 3, 4 } },
        new object[]
        {
            "timestamp(timestamp(updated_at - duration(\"1h\")) + duration(\"2h\")) > timestamp(\"2024-05-01T09:00:07.110Z\")",
            new long[] { 2, 4 },
        },
        new object[] { "(timestamp(updated_at) + duration(\"1h\")).getMilliseconds() == 120", new long[] { 2 } },
    };

    /// <summary>
    /// <c>timestamp(s)</c> of a string with a fraction that is not a literal, in a comparison. On
    /// MySQL <c>CAST(s AS DATETIME)</c> of such a string rounded the fraction; it is
    /// <c>CAST(s AS DATETIME(6))</c> (conformance SPEC.md, "Timestamp literals").
    /// </summary>
    public static IEnumerable<object[]> NonLiteralTimestampStringCases() => new[]
    {
        // SQLite: in a comparison, timestamp(s) of a string that is not a literal was
        // julianday(datetime(s)), and datetime() dropped the fraction of s: 07.100 became 07, so
        // row 1 (updated_at 08:00:07.1) was not selected.
        new object[]
        {
            "timestamp(name == \"Alice\" ? \"2024-05-01T08:00:07.100Z\" : \"2000-01-01T00:00:00Z\") == updated_at",
            new long[] { 1 },
        },
        new object[]
        {
            "timestamp(name == \"Alice\" ? \"2024-05-01T08:00:07.100Z\" : \"2000-01-01T00:00:00Z\")"
                + " == timestamp(\"2024-05-01T08:00:07.100Z\")",
            new long[] { 1 },
        },
        new object[]
        {
            "timestamp(name == \"Alice\" ? \"2024-05-01T08:00:07.050Z\" : \"2000-01-01T00:00:00Z\")"
                + " + duration(\"50ms\") == updated_at",
            new long[] { 1 },
        },
    };

    /// <summary>
    /// A right-hand subtraction of <c>timestamp(x + d)</c>: the identity cast is written as its
    /// argument alone, and keeps the grouping the call gave it, <c>created_at - (updated_at -
    /// INTERVAL '2400 HOUR')</c>; without the parentheses it was <c>created_at - updated_at -
    /// INTERVAL ...</c>, which selected row 4 too. created_at is 2024-01-01 10:00, 2024-01-01
    /// 00:30, 2023-12-31 23:30 and 2024-06-01 12:00 on rows 1 to 4, updated_at 2024-05-01 08:00:07
    /// on each.
    /// </summary>
    public static IEnumerable<object[]> GroupedIdentityCastCases() => new[]
    {
        new object[]
        {
            "created_at - timestamp(updated_at - duration(\"2400h\")) < duration(\"0s\")",
            new long[] { 1, 2, 3 },
        },
    };

    /// <summary>The <c>default</c> columns with the SQL date types, for <c>interval()</c> on a timestamp column.</summary>
    private static readonly Cel2Sql.Cel.CelEnvironment IntervalEnv = Cel2Sql.Cel.CelEnvironment.NewBuilder()
        .AddSqlDateTypes()
        .AddVariable("updated_at", Cel2Sql.Cel.CelVarType.Timestamp)
        .AddVariable("created_at", Cel2Sql.Cel.CelVarType.Timestamp)
        .Build();

    /// <summary>
    /// An interval on a timestamp column, outside a comparison, keeps the column's fraction: on
    /// SQLite <c>datetime(updated_at, '+'||1||' hours')</c> dropped it, so the milliseconds were 0
    /// (conformance SPEC.md, "Intervals", "Outside a comparison on SQLite"). updated_at is
    /// 08:00:07.1, .12, 07 and .123 on rows 1 to 4 and NULL elsewhere.
    /// </summary>
    public static IEnumerable<object[]> TimestampIntervalCases() => new[]
    {
        new object[] { "(updated_at + interval(1, HOUR)).getMilliseconds() == 123", new long[] { 4 } },
        new object[] { "(updated_at - interval(30, MINUTE) + interval(1, DAY)).getMilliseconds() == 120", new long[] { 2 } },
    };

    protected void AssertSelectsWithIntervals(string cel, long[] expected) =>
        AssertSelects(cel, expected, IntervalEnv.Compile(cel), o => o.WithDialect(ConformanceRunner.Implemented[_engine.Name]));

    protected void AssertSelects(string cel, long[] expected)
    {
        SuiteEnvironment spec = ConformanceSuite.Instance.Environments["default"];
        AssertSelects(cel, expected, ConformanceEnvironments.Build(spec, false).Compile(cel),
            ConformanceEnvironments.Options(spec, ConformanceRunner.Implemented[_engine.Name]));
    }

    private void AssertSelects(string cel, long[] expected, Cel2Sql.Cel.CelAst ast, Action<ConvertOptions> options)
    {

        string sql = Cel2SqlConverter.Convert(ast, options);
        _engine.QueryIds("SELECT id FROM people WHERE " + sql, null).Order()
            .Should().Equal(expected, "inline SQL: " + sql);

        ConvertResult result = Cel2SqlConverter.ConvertParameterized(ast, options);
        _engine.QueryIds("SELECT id FROM people WHERE " + result.Sql, result.Parameters).Order()
            .Should().Equal(expected, "parameterized SQL: " + result.Sql);
    }
}

public sealed class PostgresRegexAndTimestampLiteralIntegrationTest
    : RegexAndTimestampLiteralIntegrationTestBase, IClassFixture<ConformanceEngine<PostgresFixture>>
{
    public PostgresRegexAndTimestampLiteralIntegrationTest(ConformanceEngine<PostgresFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(RegexCases))]
    public void Regex(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(TimestampCases))]
    public void TimestampLiteral(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(IdentityTimestampCastCases))]
    public void IdentityTimestampCast(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(NonLiteralTimestampStringCases))]
    public void NonLiteralTimestampString(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(TimestampIntervalCases))]
    public void TimestampInterval(string cel, long[] expected) => AssertSelectsWithIntervals(cel, expected);

    [Theory]
    [MemberData(nameof(GroupedIdentityCastCases))]
    public void GroupedIdentityCast(string cel, long[] expected) => AssertSelects(cel, expected);
}

public sealed class MySqlRegexAndTimestampLiteralIntegrationTest
    : RegexAndTimestampLiteralIntegrationTestBase, IClassFixture<ConformanceEngine<MySqlFixture>>
{
    public MySqlRegexAndTimestampLiteralIntegrationTest(ConformanceEngine<MySqlFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(RegexCases))]
    public void Regex(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(TimestampCases))]
    public void TimestampLiteral(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(IdentityTimestampCastCases))]
    public void IdentityTimestampCast(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(NonLiteralTimestampStringCases))]
    public void NonLiteralTimestampString(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(TimestampIntervalCases))]
    public void TimestampInterval(string cel, long[] expected) => AssertSelectsWithIntervals(cel, expected);
}

public sealed class SqliteRegexAndTimestampLiteralIntegrationTest
    : RegexAndTimestampLiteralIntegrationTestBase, IClassFixture<ConformanceEngine<SqliteFixture>>
{
    public SqliteRegexAndTimestampLiteralIntegrationTest(ConformanceEngine<SqliteFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(TimestampCases))]
    public void TimestampLiteral(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(IdentityTimestampCastCases))]
    public void IdentityTimestampCast(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(NonLiteralTimestampStringCases))]
    public void NonLiteralTimestampString(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(TimestampIntervalCases))]
    public void TimestampInterval(string cel, long[] expected) => AssertSelectsWithIntervals(cel, expected);
}

public sealed class DuckDbRegexAndTimestampLiteralIntegrationTest
    : RegexAndTimestampLiteralIntegrationTestBase, IClassFixture<ConformanceEngine<DuckDbFixture>>
{
    public DuckDbRegexAndTimestampLiteralIntegrationTest(ConformanceEngine<DuckDbFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(RegexCases))]
    public void Regex(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(TimestampCases))]
    public void TimestampLiteral(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(IdentityTimestampCastCases))]
    public void IdentityTimestampCast(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(NonLiteralTimestampStringCases))]
    public void NonLiteralTimestampString(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(TimestampIntervalCases))]
    public void TimestampInterval(string cel, long[] expected) => AssertSelectsWithIntervals(cel, expected);

    [Theory]
    [MemberData(nameof(GroupedIdentityCastCases))]
    public void GroupedIdentityCast(string cel, long[] expected) => AssertSelects(cel, expected);
}
