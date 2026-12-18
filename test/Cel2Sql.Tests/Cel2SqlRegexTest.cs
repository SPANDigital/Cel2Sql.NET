using AwesomeAssertions;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Regex matching tests covering simple patterns, word boundary conversion,
/// and character class conversion across PostgreSQL, MySQL, DuckDB, and BigQuery.
/// SQLite is skipped as it does not support regex.
/// Mirrors Cel2SqlRegexTest.java.
/// </summary>
public class Cel2SqlRegexTest
{
    public static IEnumerable<object[]> RegexCases()
    {
        // simple_match: regex operator syntax differs per dialect. DuckDB uses regexp_matches,
        // which searches the string on every version; its ~ matches the whole string before 2.0.
        yield return Case("simple_match", "name.matches(\"a+\")", TestDialects.PostgreSql, "name ~ 'a+'");
        yield return Case("simple_match", "name.matches(\"a+\")", TestDialects.MySql, "name REGEXP 'a+'");
        yield return Case("simple_match", "name.matches(\"a+\")", TestDialects.DuckDb, "regexp_matches(name, 'a+')");
        yield return Case("simple_match", "name.matches(\"a+\")", TestDialects.BigQuery, "REGEXP_CONTAINS(name, 'a+')");

        // case_insensitive: (?i) becomes ~* on PostgreSQL and the 'i' option of regexp_matches on
        // DuckDB, which has no ~* before 2.0.
        yield return Case("case_insensitive", "name.matches(\"(?i)^ali\")", TestDialects.PostgreSql, "name ~* '^ali'");
        yield return Case("case_insensitive", "name.matches(\"(?i)^ali\")", TestDialects.DuckDb, "regexp_matches(name, '^ali', 'i')");
        // MySQL's REGEXP follows the column's collation, so the flag becomes REGEXP_LIKE's 'i'
        // match type. BigQuery's RE2 and Spark's Java regex read (?i) themselves, so it stays in
        // the pattern. The flag is never dropped.
        yield return Case("case_insensitive", "name.matches(\"(?i)^ali\")", TestDialects.MySql, "REGEXP_LIKE(name, '^ali', 'i')");
        yield return Case("case_insensitive", "name.matches(\"(?i)^ali\")", TestDialects.BigQuery, "REGEXP_CONTAINS(name, '(?i)^ali')");
        yield return Case("case_insensitive", "name.matches(\"(?i)^ali\")", TestDialects.Spark, "name RLIKE '(?i)^ali'");
        yield return Case("case_insensitive_and", "age > 1 && name.matches(\"(?i)^ali\")", TestDialects.MySql,
            "age > 1 AND REGEXP_LIKE(name, '^ali', 'i')");

        // pattern_from_column: a pattern that is not a literal goes to the engine unchanged, with
        // the operator or function the dialect uses for a literal pattern.
        yield return Case("pattern_from_column", "name.matches(email)", TestDialects.PostgreSql, "name ~ email");
        yield return Case("pattern_from_column", "name.matches(email)", TestDialects.MySql, "name REGEXP email");
        yield return Case("pattern_from_column", "name.matches(email)", TestDialects.DuckDb, "regexp_matches(name, email)");
        yield return Case("pattern_from_column", "name.matches(email)", TestDialects.BigQuery, "REGEXP_CONTAINS(name, email)");
        yield return Case("pattern_from_column", "name.matches(email)", TestDialects.Spark, "name RLIKE email");

        // word_boundary: PG converts \b to \y, others keep \b. MySQL and BigQuery treat a backslash
        // inside a string literal as an escape character, so it is doubled in the SQL text.
        yield return Case("word_boundary", "name.matches(\"\\\\btest\\\\b\")", TestDialects.PostgreSql, "name ~ '\\ytest\\y'");
        yield return Case("word_boundary", "name.matches(\"\\\\btest\\\\b\")", TestDialects.MySql, "name REGEXP '\\\\btest\\\\b'");
        yield return Case("word_boundary", "name.matches(\"\\\\btest\\\\b\")", TestDialects.DuckDb, "regexp_matches(name, '\\btest\\b')");
        yield return Case("word_boundary", "name.matches(\"\\\\btest\\\\b\")", TestDialects.BigQuery, "REGEXP_CONTAINS(name, '\\\\btest\\\\b')");

        // digit_class: PG converts \d to [[:digit:]], others keep \d
        yield return Case("digit_class", "name.matches(\"\\\\d{3}-\\\\d{4}\")", TestDialects.PostgreSql, "name ~ '[[:digit:]]{3}-[[:digit:]]{4}'");
        yield return Case("digit_class", "name.matches(\"\\\\d{3}-\\\\d{4}\")", TestDialects.MySql, "name REGEXP '\\\\d{3}-\\\\d{4}'");
        yield return Case("digit_class", "name.matches(\"\\\\d{3}-\\\\d{4}\")", TestDialects.DuckDb, "regexp_matches(name, '\\d{3}-\\d{4}')");
        yield return Case("digit_class", "name.matches(\"\\\\d{3}-\\\\d{4}\")", TestDialects.BigQuery, "REGEXP_CONTAINS(name, '\\\\d{3}-\\\\d{4}')");
    }

    private static object[] Case(string name, string cel, string dialectName, string sql) =>
        new object[] { name, cel, dialectName, sql };

    [Theory]
    [MemberData(nameof(RegexCases))]
    public void Regex(string name, string celExpr, string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName)));
        sql.Should().Be(expectedSql, "{0}: CEL '{1}' [{2}]", name, celExpr, dialectName);
    }

    [Theory]
    [InlineData("name.matches(\"a+\")")]
    [InlineData("name.matches(email)")]
    public void Sqlite_RegexIsUnsupported(string celExpr)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(TestDialects.Sqlite)));
        convert.Should().Throw<Cel2Sql.Errors.ConversionException>();
    }
}
