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
        // simple_match, word_boundary (\b) and digit_class (\d) on PostgreSQL, MySQL, DuckDB and
        // BigQuery are asserted by the conformance suite (conformance/cases/regex.yaml).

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

        // The function form matches(s, re), which every CelEnvironment declares, is the member
        // form (regex/function_style in the suite has a literal pattern).
        yield return Case("function_form", "matches(name, \"(?i)^ali\")", TestDialects.PostgreSql, "name ~* '^ali'");
        yield return Case("function_form", "matches(name, email)", TestDialects.MySql, "name REGEXP email");
        yield return Case("function_form", "!matches(name, \"a+\")", TestDialects.DuckDb, "NOT regexp_matches(name, 'a+')");
        yield return Case("function_form", "matches(name + \"x\", email)", TestDialects.PostgreSql, "name || 'x' ~ email");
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

    /// <summary>The function form is declared once, also where the caller declared it too.</summary>
    [Fact]
    public void FunctionForm_CompilesWhenTheCallerDeclaresItToo()
    {
        var env = Cel2Sql.Cel.CelEnvironment.NewBuilder()
            .AddVariable("name", Cel2Sql.Cel.CelVarType.String)
            .AddFunction("matches", "my_matches", Cel2Sql.Cel.CelVarType.Bool, Cel2Sql.Cel.CelVarType.String, Cel2Sql.Cel.CelVarType.String)
            .Build();
        Cel2SqlConverter.Convert(env.Compile("matches(name, \"a+\")")).Should().Be("name ~ 'a+'");
        var illTyped = () => env.Compile("matches(name, 1)");
        illTyped.Should().Throw<Cel2Sql.Errors.ConversionException>();
    }

    /// <summary>On OpenSearch the negation of the function form is pushed down as the member form's is.</summary>
    [Fact]
    public void FunctionForm_NegatedOnOpenSearch()
    {
        var ast = CelTestEnv.Compile("!matches(name, \"a+\")");
        var member = CelTestEnv.Compile("!name.matches(\"a+\")");
        var os = new Cel2Sql.Dialects.OpenSearch.OpenSearchDialect();
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(os))
            .Should().Be(Cel2SqlConverter.Convert(member, o => o.WithDialect(os)));
    }
}
