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
/// <c>datetime()</c> dropped the fraction). The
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
    };

    /// <summary>
    /// <c>timestamp(s)</c> of a string with a fraction that is not a literal, in a comparison. Not
    /// run on MySQL, whose <c>CAST(s AS DATETIME)</c> of a non-literal drops the fraction (a
    /// known gap outside this check).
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

    protected void AssertSelects(string cel, long[] expected)
    {
        SuiteEnvironment spec = ConformanceSuite.Instance.Environments["default"];
        var ast = ConformanceEnvironments.Build(spec, false).Compile(cel);
        var options = ConformanceEnvironments.Options(spec, ConformanceRunner.Implemented[_engine.Name]);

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
    [MemberData(nameof(NonLiteralTimestampStringCases))]
    public void NonLiteralTimestampString(string cel, long[] expected) => AssertSelects(cel, expected);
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
}

public sealed class SqliteRegexAndTimestampLiteralIntegrationTest
    : RegexAndTimestampLiteralIntegrationTestBase, IClassFixture<ConformanceEngine<SqliteFixture>>
{
    public SqliteRegexAndTimestampLiteralIntegrationTest(ConformanceEngine<SqliteFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(TimestampCases))]
    public void TimestampLiteral(string cel, long[] expected) => AssertSelects(cel, expected);

    [Theory]
    [MemberData(nameof(NonLiteralTimestampStringCases))]
    public void NonLiteralTimestampString(string cel, long[] expected) => AssertSelects(cel, expected);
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
    [MemberData(nameof(NonLiteralTimestampStringCases))]
    public void NonLiteralTimestampString(string cel, long[] expected) => AssertSelects(cel, expected);
}
