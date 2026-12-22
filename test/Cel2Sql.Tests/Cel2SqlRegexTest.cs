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

        // PostgreSQL rewrites a class escape only outside a bracket expression, an escape and
        // \Q...\E (conformance SPEC.md, "Rewriting regular expressions"); \B is the zero-width \Y.
        yield return Case("pg_not_word_boundary", @"name.matches(""a\\B"")", TestDialects.PostgreSql, @"name ~ 'a\Y'");
        yield return Case("pg_bracket_close_first", @"name.matches(""[]\\d-]"")", TestDialects.PostgreSql, @"name ~ '[]\d-]'");
        yield return Case("pg_bracket_negated_close_first", @"name.matches(""[^]\\w]\\w"")", TestDialects.PostgreSql, @"name ~ '[^]\w][[:alnum:]_]'");
        yield return Case("pg_bracket_posix_class", @"name.matches(""[[:alpha:]\\d]\\s"")", TestDialects.PostgreSql, @"name ~ '[[:alpha:]\d][[:space:]]'");
        yield return Case("pg_quoted_text", @"name.matches(""\\Q\\d[\\E\\d"")", TestDialects.PostgreSql, @"name ~ '\Q\d[\E[[:digit:]]'");
        yield return Case("pg_quoted_text_to_end", @"name.matches(""a\\Q\\d"")", TestDialects.PostgreSql, @"name ~ 'a\Q\d'");
        yield return Case("pg_escaped_backslash", @"name.matches(""\\\\d"")", TestDialects.PostgreSql, @"name ~ '\\d'");
        yield return Case("pg_non_capturing_group_kept", @"name.matches(""(?i)(?:\\d)+"")", TestDialects.PostgreSql, @"name ~* '(?:[[:digit:]])+'");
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

    /// <summary>
    /// A quantified group that holds a quantifier is refused on every dialect with regular
    /// expressions, whether it captures or not; the <c>?</c> of <c>(?:</c> is no quantifier, and an
    /// escaped backslash before a group does not hide the group.
    /// </summary>
    [Theory]
    [InlineData(@"name.matches(""(?:a+)+"")")]
    [InlineData(@"name.matches(""(a+)+"")")]
    [InlineData(@"name.matches(""\\\\(a+)+"")")]
    public void NestedQuantifier_IsRefused(string celExpr)
    {
        var ast = CelTestEnv.Compile(celExpr);
        foreach (string dialect in new[] { TestDialects.PostgreSql, TestDialects.MySql, TestDialects.DuckDb, TestDialects.BigQuery, TestDialects.Spark })
        {
            var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialect)));
            convert.Should().Throw<Cel2Sql.Errors.ConversionException>(dialect);
        }
    }

    /// <summary>The six dialects with regular expressions.</summary>
    private static IEnumerable<Cel2Sql.Dialects.IDialect> RegexDialects() => new Cel2Sql.Dialects.IDialect[]
    {
        TestDialects.Get(TestDialects.PostgreSql), TestDialects.Get(TestDialects.MySql), TestDialects.Get(TestDialects.DuckDb),
        TestDialects.Get(TestDialects.BigQuery), TestDialects.Get(TestDialects.Spark), new Cel2Sql.Dialects.OpenSearch.OpenSearchDialect(),
    };

    /// <summary>
    /// The ReDoS guard reads a bracket expression (a <c>]</c> first in the set or after
    /// <c>[^</c> is a member, as is <c>[:alpha:]</c>), an escape and <c>\Q...\E</c> as one
    /// character: a <c>)</c>, <c>|</c> or quantifier inside one is not syntax. Each of these is
    /// <c>([...]+)+b</c>, or <c>(a|[...])*b</c>, and is refused on every dialect with regular
    /// expressions; <c>(a+a)+b</c>, whose inner quantifier is not right before the <c>)</c>, too.
    /// </summary>
    [Theory]
    [InlineData("([)*a]+)+b", "nested quantifiers")]
    [InlineData("(?:[)*a]+)+b", "nested quantifiers")]
    [InlineData("([^)]+)+b", "nested quantifiers")]
    [InlineData("([]a)]+)+b", "nested quantifiers")]
    [InlineData("([^])a]+)+b", "nested quantifiers")]
    [InlineData("([[:alpha:])]+)+b", "nested quantifiers")]
    [InlineData(@"([\])a]+)+b", "nested quantifiers")]
    [InlineData(@"\Q[\E(a+)+]", "nested quantifiers")]
    [InlineData("(a+a)+b", "nested quantifiers")]
    [InlineData("(a|[)a])*b", "quantified alternation")]
    public void Guard_BracketExpressionIsOneCharacter_Refused(string pattern, string reason)
    {
        foreach (var dialect in RegexDialects())
        {
            var convert = () => dialect.ConvertRegex(pattern);
            var e = convert.Should().Throw<Cel2Sql.Errors.ConversionException>(dialect.Name.ToString()).Which;
            e.InternalDetails.Should().ContainAny(new[] { reason, "does not compile" }, dialect.Name.ToString());
        }
    }

    /// <summary>The same patterns are refused through the converter, inline and parameterized.</summary>
    [Theory]
    [InlineData(@"name.matches(""([)*a]+)+b"")")]
    [InlineData(@"name.matches(""(?:[)*a]+)+b"")")]
    [InlineData(@"name.matches(""(a|[)a])*b"")")]
    public void Guard_BracketExpressionIsOneCharacter_RefusedByTheConverter(string celExpr)
    {
        var ast = CelTestEnv.Compile(celExpr);
        foreach (var dialect in RegexDialects())
        {
            var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect));
            convert.Should().Throw<Cel2Sql.Errors.ConversionException>(dialect.Name.ToString());
            var bound = () => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect));
            bound.Should().Throw<Cel2Sql.Errors.ConversionException>(dialect.Name.ToString());
        }
    }

    /// <summary>
    /// A <c>+</c>, <c>(</c> or <c>{</c> that is not syntax no longer gets a pattern refused: a
    /// <c>+</c> in a bracket expression is a member, the braces of <c>\p{L}</c> are no
    /// quantifier, <c>\++</c> is one or more literal <c>+</c>, and <c>[(?=]x</c> is a set of
    /// three characters, not a lookahead. A brace that opens no counted repetition
    /// (<c>{n}</c>, <c>{n,}</c>, <c>{n,m}</c>) is literal text in RE2, not a quantifier.
    /// </summary>
    [Theory]
    [InlineData("([+])+")]
    [InlineData(@"(\p{L})+")]
    [InlineData(@"\++")]
    [InlineData("[(?=]x")]
    [InlineData("[(?:]")]
    [InlineData("(a{x}b)+")]
    [InlineData("(a+){x}")]
    public void Guard_LiteralSyntaxCharacter_Accepted(string pattern)
    {
        foreach (var dialect in RegexDialects())
        {
            var convert = () => dialect.ConvertRegex(pattern);
            convert.Should().NotThrow(dialect.Name.ToString());
        }
    }

    /// <summary><c>name.matches("&lt;pattern&gt;")</c>, the pattern written as a CEL string literal.</summary>
    private static string Matches(string pattern) => "name.matches(\"" + pattern.Replace(@"\", @"\\", StringComparison.Ordinal) + "\")";

    /// <summary>
    /// A group holding an alternation, at its own level or in a nested group, followed by
    /// <c>*</c>, <c>+</c>, <c>{n,}</c> or <c>{n,m}</c> is refused on every dialect with regular
    /// expressions, by the dialect and by the converter, inline and parameterized: each tries
    /// every way of splitting a run of <c>a</c> among the alternatives.
    /// </summary>
    [Theory]
    [InlineData("(a|a)*b")]
    [InlineData("(a|(aa))+b")]
    [InlineData("((aa)|a)+b")]
    [InlineData("(x(a|aa))+b")]
    [InlineData("(a|(?:aa))+b")]
    [InlineData("(?:a|(?:aa))*b")]
    [InlineData("(?:(?:aa)|a)+b")]
    [InlineData("(a|(?:aa)){1,}b")]
    [InlineData("(a|(aa)){1,}b")]
    [InlineData("(a|aa){2,}b")]
    [InlineData("(a|aa){2,5}b")]
    public void Guard_QuantifiedAlternation_Refused(string pattern)
    {
        var ast = CelTestEnv.Compile(Matches(pattern));
        foreach (var dialect in RegexDialects())
        {
            string name = dialect.Name.ToString();
            var direct = () => dialect.ConvertRegex(pattern);
            direct.Should().Throw<Cel2Sql.Errors.ConversionException>(name)
                .Which.InternalDetails.Should().Contain("quantified alternation", name);
            var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect));
            convert.Should().Throw<Cel2Sql.Errors.ConversionException>(name)
                .Which.InternalDetails.Should().Contain("quantified alternation", name);
            var bound = () => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect));
            bound.Should().Throw<Cel2Sql.Errors.ConversionException>(name)
                .Which.InternalDetails.Should().Contain("quantified alternation", name);
        }
    }

    /// <summary>
    /// A repeated group without an alternation, an alternation that is bounded (<c>{n}</c>,
    /// <c>?</c>) or not repeated, a <c>|</c> outside every group, in a bracket expression or after
    /// a backslash: none is a quantified alternation, and each converts on every dialect with
    /// regular expressions.
    /// </summary>
    [Theory]
    [InlineData("(?:ab)+")]
    [InlineData("(abc)+")]
    [InlineData("a+b+c+")]
    [InlineData("(a|b){3}")]
    [InlineData("(a|b)?")]
    [InlineData("(?:a|b)c+")]
    [InlineData("a|b+")]
    [InlineData("((a)(b))+")]
    [InlineData("([|]a)+")]
    [InlineData(@"(\|a)+")]
    [InlineData("(a|b){red,blue}")] // a brace that opens no counted repetition is literal text
    [InlineData("(a|b){,3}x")]
    [InlineData("(a|b){x}")]
    [InlineData("(a|b){2,x}")]
    public void Guard_BoundedOrUnrepeatedAlternation_Accepted(string pattern)
    {
        var ast = CelTestEnv.Compile(Matches(pattern));
        foreach (var dialect in RegexDialects())
        {
            string name = dialect.Name.ToString();
            var direct = () => dialect.ConvertRegex(pattern);
            direct.Should().NotThrow(name);
            Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect)).Should().NotBeNullOrEmpty(name);
            Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect)).Sql.Should().NotBeNullOrEmpty(name);
        }
    }

    /// <summary>A quantified group with no quantifier inside it converts, the group kept as written.</summary>
    [Theory]
    [InlineData(TestDialects.MySql, "name REGEXP '(?:a|b)c(?:ab)*'")]
    [InlineData(TestDialects.DuckDb, "regexp_matches(name, '(?:a|b)c(?:ab)*')")]
    [InlineData(TestDialects.BigQuery, "REGEXP_CONTAINS(name, '(?:a|b)c(?:ab)*')")]
    [InlineData(TestDialects.Spark, "name RLIKE '(?:a|b)c(?:ab)*'")]
    public void NonCapturingGroup_IsKept(string dialect, string expectedSql)
    {
        var ast = CelTestEnv.Compile(@"name.matches(""(?:a|b)c(?:ab)*"")");
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialect))).Should().Be(expectedSql);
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
