using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Dialects.Postgres;
using Cel2Sql.Dialects.Sqlite;
using System.Text;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// String-literal escaping and duration arithmetic per dialect. Every value the converter
/// inlines (literals, LIKE patterns, regex patterns, format strings) must stay a single
/// string literal on the target database, including on the dialects where a backslash
/// inside a quoted string is an escape character (MySQL, BigQuery, Spark).
/// Mirrors literal_escaping_test.go in the Go upstream.
/// </summary>
public class Cel2SqlLiteralEscapingTest
{
    // A value ending in a backslash followed by a quote. Where backslash is an escape
    // character, doubling the quote alone lets the backslash consume it and the rest of
    // the value run on as SQL.
    private const string PayloadLiteral = @"""x\\' OR 1=1 -- """;

    /// <summary>Whether a backslash is an escape character inside a quoted literal by default.</summary>
    private static bool BackslashEscapes(string dialectName) =>
        dialectName is TestDialects.MySql or TestDialects.BigQuery or TestDialects.Spark;

    private static CelEnvironment FormatEnv() =>
        CelEnvironment.NewBuilder()
            .AddVariable("name", CelVarType.String)
            .AddMemberFunction("format", "string_format_list", CelVarType.String,
                CelVarType.String, CelVarType.List(CelVarType.Dyn))
            .Build();

    /// <summary>
    /// Reports whether <paramref name="sql"/>, read by a database with the given backslash
    /// rule, is exactly one string literal after <paramref name="prefix"/> and before
    /// <paramref name="suffix"/>. A small model of how each database scans a quoted string.
    /// </summary>
    private static bool IsSingleLiteral(string sql, string prefix, string suffix, bool backslashEscapes)
    {
        if (!sql.StartsWith(prefix, StringComparison.Ordinal) || !sql.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }
        string rest = sql.Substring(prefix.Length, sql.Length - prefix.Length - suffix.Length);
        if (rest.Length < 2 || rest[0] != '\'')
        {
            return false;
        }
        int i = 1;
        while (i < rest.Length)
        {
            if (backslashEscapes && rest[i] == '\\')
            {
                i += 2;
            }
            else if (rest[i] == '\'' && i + 1 < rest.Length && rest[i + 1] == '\'')
            {
                i += 2;
            }
            else if (rest[i] == '\'')
            {
                return i == rest.Length - 1;
            }
            else
            {
                i++;
            }
        }
        return false; // never closed
    }

    private static string Convert(string celExpr, string dialectName) =>
        Cel2SqlConverter.Convert(CelTestEnv.Compile(celExpr), o => o.WithDialect(TestDialects.Get(dialectName)));

    // ------------------------------------------------------------------
    // String literals
    // ------------------------------------------------------------------

    public static IEnumerable<object[]> PayloadLiteralCases()
    {
        yield return new object[] { TestDialects.PostgreSql, @"name = 'x\'' OR 1=1 -- '" };
        yield return new object[] { TestDialects.Sqlite, @"name = 'x\'' OR 1=1 -- '" };
        yield return new object[] { TestDialects.DuckDb, @"name = 'x\'' OR 1=1 -- '" };
        yield return new object[] { TestDialects.MySql, @"name = 'x\\'' OR 1=1 -- '" };
        yield return new object[] { TestDialects.BigQuery, @"name = 'x\\\' OR 1=1 -- '" };
        yield return new object[] { TestDialects.Spark, @"name = 'x\\\' OR 1=1 -- '" };
    }

    [Theory]
    [MemberData(nameof(PayloadLiteralCases))]
    public void StringLiteral_BackslashCannotCloseLiteral(string dialectName, string expectedSql)
    {
        var sql = Convert("name == " + PayloadLiteral, dialectName);
        sql.Should().Be(expectedSql, "[{0}]", dialectName);
        IsSingleLiteral(sql, "name = ", "", BackslashEscapes(dialectName))
            .Should().BeTrue("the literal must not close early in {0} [{1}]", sql, dialectName);
    }

    public static IEnumerable<object[]> QuoteCases()
    {
        yield return new object[] { TestDialects.PostgreSql, "name = 'it''s'" };
        yield return new object[] { TestDialects.Sqlite, "name = 'it''s'" };
        yield return new object[] { TestDialects.DuckDb, "name = 'it''s'" };
        yield return new object[] { TestDialects.MySql, "name = 'it''s'" };
        // Neither accepts a doubled quote on every version, so both use a backslash.
        yield return new object[] { TestDialects.BigQuery, @"name = 'it\'s'" };
        yield return new object[] { TestDialects.Spark, @"name = 'it\'s'" };
    }

    [Theory]
    [MemberData(nameof(QuoteCases))]
    public void StringLiteral_QuoteEscapingPerDialect(string dialectName, string expectedSql)
    {
        Convert("name == \"it's\"", dialectName).Should().Be(expectedSql, "[{0}]", dialectName);
    }

    [Fact]
    public void StringLiteral_BigQueryEscapesNewlines()
    {
        // BigQuery rejects a quoted string that contains a raw newline.
        Convert(@"name == ""a\nb\rc""", TestDialects.BigQuery).Should().Be(@"name = 'a\nb\rc'");
    }

    [Fact]
    public void StringLiteral_InListUsesDialectEscaping()
    {
        Convert("name in [" + PayloadLiteral + ", \"b\"]", TestDialects.MySql)
            .Should().Be(@"JSON_OVERLAPS(JSON_ARRAY(name), JSON_ARRAY('x\\'' OR 1=1 -- ', 'b'))");
    }

    // ------------------------------------------------------------------
    // LIKE patterns: the pattern's own escaping, then the literal's
    // ------------------------------------------------------------------

    public static IEnumerable<object[]> PayloadStartsWithCases()
    {
        yield return new object[] { TestDialects.PostgreSql, @"name LIKE 'x\\'' OR 1=1 -- %' ESCAPE E'\\'", @" ESCAPE E'\\'" };
        yield return new object[] { TestDialects.Sqlite, @"name LIKE 'x\\'' OR 1=1 -- %' ESCAPE '\'", @" ESCAPE '\'" };
        yield return new object[] { TestDialects.DuckDb, @"name LIKE 'x\\'' OR 1=1 -- %' ESCAPE '\'", @" ESCAPE '\'" };
        yield return new object[] { TestDialects.MySql, @"name LIKE 'x\\\\'' OR 1=1 -- %' ESCAPE '\\'", @" ESCAPE '\\'" };
        yield return new object[] { TestDialects.BigQuery, @"name LIKE 'x\\\\\' OR 1=1 -- %'", "" };
        yield return new object[] { TestDialects.Spark, @"name LIKE 'x\\\\\' OR 1=1 -- %' ESCAPE '\\'", @" ESCAPE '\\'" };
    }

    [Theory]
    [MemberData(nameof(PayloadStartsWithCases))]
    public void StartsWith_BackslashCannotCloseLiteral(string dialectName, string expectedSql, string escapeClause)
    {
        var sql = Convert("name.startsWith(" + PayloadLiteral + ")", dialectName);
        sql.Should().Be(expectedSql, "[{0}]", dialectName);
        IsSingleLiteral(sql, "name LIKE ", escapeClause, BackslashEscapes(dialectName))
            .Should().BeTrue("the pattern must not close early in {0} [{1}]", sql, dialectName);
    }

    public static IEnumerable<object[]> WildcardEndsWithCases()
    {
        yield return new object[] { TestDialects.PostgreSql, @"name LIKE '%50\%\_' ESCAPE E'\\'" };
        yield return new object[] { TestDialects.Sqlite, @"name LIKE '%50\%\_' ESCAPE '\'" };
        yield return new object[] { TestDialects.DuckDb, @"name LIKE '%50\%\_' ESCAPE '\'" };
        yield return new object[] { TestDialects.MySql, @"name LIKE '%50\\%\\_' ESCAPE '\\'" };
        yield return new object[] { TestDialects.BigQuery, @"name LIKE '%50\\%\\_'" };
        yield return new object[] { TestDialects.Spark, @"name LIKE '%50\\%\\_' ESCAPE '\\'" };
    }

    [Theory]
    [MemberData(nameof(WildcardEndsWithCases))]
    public void EndsWith_WildcardEscapingPerDialect(string dialectName, string expectedSql)
    {
        Convert("name.endsWith(\"50%_\")", dialectName).Should().Be(expectedSql, "[{0}]", dialectName);
    }

    [Fact]
    public void StartsWith_PatternStaysInlineAndEscapedWhenParameterized()
    {
        var ast = CelTestEnv.Compile("name.startsWith(" + PayloadLiteral + ")");
        var res = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(TestDialects.Get(TestDialects.MySql)));
        res.Sql.Should().Be(@"name LIKE 'x\\\\'' OR 1=1 -- %' ESCAPE '\\'");
        res.Parameters.Should().BeEmpty();
    }

    // ------------------------------------------------------------------
    // Regex patterns: always inlined, in Convert and ConvertParameterized
    // ------------------------------------------------------------------

    public static IEnumerable<object[]> RegexDigitCases()
    {
        // PostgreSQL rewrites \d to a POSIX class; SQLite has no regex support.
        yield return new object[] { TestDialects.PostgreSql, "name ~ '[[:digit:]]{3}'" };
        yield return new object[] { TestDialects.DuckDb, @"regexp_matches(name, '\d{3}')" };
        // Written with one backslash, MySQL reads '\d{3}' as the pattern d{3}.
        yield return new object[] { TestDialects.MySql, @"name REGEXP '\\d{3}'" };
        yield return new object[] { TestDialects.BigQuery, @"REGEXP_CONTAINS(name, '\\d{3}')" };
        yield return new object[] { TestDialects.Spark, @"name RLIKE '\\d{3}'" };
    }

    [Theory]
    [MemberData(nameof(RegexDigitCases))]
    public void Regex_BackslashClassSurvivesTheLiteral(string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile(@"name.matches(""\\d{3}"")");
        var dialect = TestDialects.Get(dialectName);
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect))
            .Should().Be(expectedSql, "Convert [{0}]", dialectName);

        var res = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect));
        res.Sql.Should().Be(expectedSql, "ConvertParameterized [{0}]", dialectName);
        res.Parameters.Should().BeEmpty("regex patterns are inlined [{0}]", dialectName);
    }

    public static IEnumerable<object[]> RegexPayloadCases()
    {
        yield return new object[] { TestDialects.PostgreSql, @"name ~ 'x\'' OR 1=1 -- '", "name ~ ", "" };
        yield return new object[] { TestDialects.DuckDb, @"regexp_matches(name, 'x\'' OR 1=1 -- ')", "regexp_matches(name, ", ")" };
        yield return new object[] { TestDialects.MySql, @"name REGEXP 'x\\'' OR 1=1 -- '", "name REGEXP ", "" };
        yield return new object[] { TestDialects.BigQuery, @"REGEXP_CONTAINS(name, 'x\\\' OR 1=1 -- ')", "REGEXP_CONTAINS(name, ", ")" };
        yield return new object[] { TestDialects.Spark, @"name RLIKE 'x\\\' OR 1=1 -- '", "name RLIKE ", "" };
    }

    [Theory]
    [MemberData(nameof(RegexPayloadCases))]
    public void Regex_BackslashCannotCloseLiteral(string dialectName, string expectedSql, string prefix, string suffix)
    {
        var ast = CelTestEnv.Compile("name.matches(" + PayloadLiteral + ")");
        var dialect = TestDialects.Get(dialectName);

        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect));
        sql.Should().Be(expectedSql, "Convert [{0}]", dialectName);
        IsSingleLiteral(sql, prefix, suffix, BackslashEscapes(dialectName))
            .Should().BeTrue("the pattern must not close early in {0} [{1}]", sql, dialectName);

        // The parameterized API inlines the pattern too, so it needs the same escaping.
        var res = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect));
        res.Sql.Should().Be(expectedSql, "ConvertParameterized [{0}]", dialectName);
        res.Parameters.Should().BeEmpty("regex patterns are inlined [{0}]", dialectName);
    }

    // ------------------------------------------------------------------
    // format(): the format string is always inlined
    // ------------------------------------------------------------------

    public static IEnumerable<object[]> FormatPayloadCases()
    {
        yield return new object[] { TestDialects.PostgreSql, @"FORMAT('x\'' OR 1=1 -- %s', name)", "FORMAT(" };
        yield return new object[] { TestDialects.Sqlite, @"printf('x\'' OR 1=1 -- %s', name)", "printf(" };
        yield return new object[] { TestDialects.DuckDb, @"printf('x\'' OR 1=1 -- %s', name)", "printf(" };
        yield return new object[] { TestDialects.BigQuery, @"FORMAT('x\\\' OR 1=1 -- %s', name)", "FORMAT(" };
        yield return new object[] { TestDialects.Spark, @"format_string('x\\\' OR 1=1 -- %s', name)", "format_string(" };
    }

    [Theory]
    [MemberData(nameof(FormatPayloadCases))]
    public void Format_BackslashCannotCloseLiteral(string dialectName, string expectedSql, string prefix)
    {
        var ast = CelTestEnv.Compile(FormatEnv(), @"""x\\' OR 1=1 -- %s"".format([name])");
        var dialect = TestDialects.Get(dialectName);

        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect));
        sql.Should().Be(expectedSql, "Convert [{0}]", dialectName);
        IsSingleLiteral(sql, prefix, ", name)", BackslashEscapes(dialectName))
            .Should().BeTrue("the format string must not close early in {0} [{1}]", sql, dialectName);

        var res = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect));
        res.Sql.Should().Be(expectedSql, "ConvertParameterized [{0}]", dialectName);
        res.Parameters.Should().BeEmpty("format strings are inlined [{0}]", dialectName);
    }

    // ------------------------------------------------------------------
    // Duration arithmetic
    // ------------------------------------------------------------------

    public static IEnumerable<object[]> DurationArithmeticCases()
    {
        // PostgreSQL needs the quantity and unit quoted; SQLite needs one signed modifier,
        // because '-+1 hours' makes datetime() return NULL.
        const string minusHour = "created_at - duration(\"60m\") < timestamp(\"2021-09-01T18:00:00Z\")";
        yield return new object[] { minusHour, TestDialects.PostgreSql, "created_at - INTERVAL '1 HOUR' < CAST('2021-09-01T18:00:00Z' AS TIMESTAMP WITH TIME ZONE)" };
        yield return new object[] { minusHour, TestDialects.Sqlite, "datetime(created_at, '-1 hours') < datetime('2021-09-01T18:00:00Z')" };
        yield return new object[] { minusHour, TestDialects.MySql, "created_at - INTERVAL 1 HOUR < CAST('2021-09-01T18:00:00Z' AS DATETIME)" };

        const string plusSeconds = "created_at + duration(\"90s\") < timestamp(\"2021-09-01T18:00:00Z\")";
        yield return new object[] { plusSeconds, TestDialects.PostgreSql, "created_at + INTERVAL '90 SECOND' < CAST('2021-09-01T18:00:00Z' AS TIMESTAMP WITH TIME ZONE)" };
        yield return new object[] { plusSeconds, TestDialects.Sqlite, "datetime(created_at, '+90 seconds') < datetime('2021-09-01T18:00:00Z')" };
        yield return new object[] { plusSeconds, TestDialects.MySql, "created_at + INTERVAL 90 SECOND < CAST('2021-09-01T18:00:00Z' AS DATETIME)" };

        // Subtracting a negative duration adds it.
        const string minusNegative = "created_at - duration(\"-30m\") < timestamp(\"2021-09-01T18:00:00Z\")";
        yield return new object[] { minusNegative, TestDialects.PostgreSql, "created_at - INTERVAL '-30 MINUTE' < CAST('2021-09-01T18:00:00Z' AS TIMESTAMP WITH TIME ZONE)" };
        yield return new object[] { minusNegative, TestDialects.Sqlite, "datetime(created_at, '+30 minutes') < datetime('2021-09-01T18:00:00Z')" };
    }

    [Theory]
    [MemberData(nameof(DurationArithmeticCases))]
    public void DurationArithmeticPerDialect(string celExpr, string dialectName, string expectedSql)
    {
        Convert(celExpr, dialectName).Should().Be(expectedSql, "CEL '{0}' [{1}]", celExpr, dialectName);
    }

    [Fact]
    public void PostgresWriteInterval_QuotesIntegerQuantity()
    {
        var sb = new StringBuilder("x + ");
        new PostgresDialect().WriteInterval(sb, () => sb.Append("-5"), "DAY");
        sb.ToString().Should().Be("x + INTERVAL '-5 DAY'");
    }

    [Fact]
    public void PostgresWriteInterval_MultipliesNonLiteralQuantity()
    {
        var sb = new StringBuilder("x + ");
        new PostgresDialect().WriteInterval(sb, () => sb.Append("n + 1"), "DAY");
        sb.ToString().Should().Be("x + (n + 1) * INTERVAL '1 DAY'");
    }

    [Fact]
    public void SqliteSubtractingInterval_FlipsTheModifierSign()
    {
        var dialect = new SqliteDialect();
        var sb = new StringBuilder();
        dialect.WriteTimestampArithmetic(sb, "-",
            () => sb.Append("ts"),
            () => dialect.WriteInterval(sb, () => sb.Append('n'), "DAY"));
        sb.ToString().Should().Be("datetime(ts, '-'||n||' days')");
    }
}
