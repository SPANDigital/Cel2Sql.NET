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

        // PostgreSQL rewrites a class escape only outside a bracket expression or an escape
        // (conformance SPEC.md, "Rewriting regular expressions"); \B is the zero-width \Y.
        yield return Case("pg_not_word_boundary", @"name.matches(""a\\B"")", TestDialects.PostgreSql, @"name ~ 'a\Y'");
        yield return Case("pg_bracket_close_first", @"name.matches(""[]\\d-]"")", TestDialects.PostgreSql, @"name ~ '[]\d-]'");
        yield return Case("pg_bracket_negated_close_first", @"name.matches(""[^]\\w]\\w"")", TestDialects.PostgreSql, @"name ~ '[^]\w][[:alnum:]_]'");
        yield return Case("pg_bracket_posix_class", @"name.matches(""[[:alpha:]\\d]\\s"")", TestDialects.PostgreSql, @"name ~ '[[:alpha:]\d][[:space:]]'");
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
    /// <c>[^</c> is a member, as is <c>[:alpha:]</c>) and an escape as one character: a
    /// <c>)</c>, <c>|</c> or quantifier inside one is not syntax. Each of these is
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
    /// three characters, not a lookahead. (A brace that opens no counted repetition is
    /// covered by <see cref="Guard_BraceThatOpensNoCount_ByDialect"/>.)
    /// </summary>
    [Theory]
    [InlineData("([+])+")]
    [InlineData(@"(\p{L})+")]
    [InlineData(@"\++")]
    [InlineData("[(?=]x")]
    [InlineData("[(?:]")]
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

    /// <summary>
    /// An inline flag group is allowed only at the start of the pattern: after an atom RE2
    /// attaches a following quantifier to the atom, so <c>(a+)(?i)+b</c> is <c>(a+)+b</c>.
    /// Extended mode <c>(?x)</c> is refused: Java and PostgreSQL ignore the space in
    /// <c>{1, }</c>, which RE2 reads as literal text. A count with a leading zero or a space is
    /// read differently by the engines. Each is refused on every dialect with regular
    /// expressions, by the dialect and by the converter, inline and parameterized.
    /// </summary>
    [Theory]
    [InlineData("abc(?i)")]
    [InlineData("(a+)(?i)+b")]
    [InlineData("(a|aa)(?i)+b")]
    [InlineData("a(?U)b")]
    [InlineData("a(?-i)b")]
    [InlineData("(?x)abc")]
    [InlineData("(?x)(a+){1, }b")]
    [InlineData("(?ix)abc")]
    [InlineData("(?x:a b)")]
    [InlineData("(a|b){01,2}")]
    [InlineData("a{01}")]
    [InlineData("a{00}")]
    [InlineData("a{1,02}")]
    [InlineData("a{1, }")]
    [InlineData("a{ 1}")]
    public void Guard_FlagGroupOrAmbiguousCount_Refused(string pattern)
    {
        foreach (var dialect in RegexDialects())
        {
            AssertRefused(dialect, pattern);
        }
    }

    /// <summary>
    /// A flag group with white space in it, <c>(?x )</c>, <c>(?x :...)</c>, <c>(? i)</c> or
    /// <c>(?i x)</c>, is refused on every dialect with regular expressions: Java skips the space
    /// once <c>x</c> is on, so <c>(?x )(a+) +b</c> is <c>(a+)+b</c> on Spark and OpenSearch.
    /// Quoted text, <c>\Q...\E</c>, empty or not, is refused too: read as one character, an
    /// empty quote hid the quantifier on the group before it, so <c>(a+)\Q\E+b</c>, which is
    /// <c>(a+)+b</c>, passed.
    /// </summary>
    [Theory]
    [InlineData("(?x )(a+) +b", "extended mode")]
    [InlineData("(?x :(a+) +b)", "extended mode")]
    [InlineData("(?ix)a", "extended mode")]
    [InlineData("(?i x)a", "extended mode")]
    [InlineData("(? i)a", "white space")]
    [InlineData("(?i :a)", "white space")]
    [InlineData("(?i\t)a", "white space")]
    [InlineData(@"(a+)\Q\E+b", "quoted text")]
    [InlineData(@"(a|aa)\Q\E+b", "quoted text")]
    [InlineData(@"a\Qb\Ec", "quoted text")]
    [InlineData(@"\Q[\E(a+)+]", "quoted text")]
    [InlineData(@"\Q\d[\E\d", "quoted text")]
    [InlineData(@"a\Q\d", "quoted text")]
    [InlineData(@"[\Q]\E]", "quoted text")]
    public void Guard_FlagGroupWithSpaceOrQuotedText_Refused(string pattern, string reason)
    {
        foreach (var dialect in RegexDialects())
        {
            AssertRefused(dialect, pattern);
        }
        // PostgreSQL does not compile the pattern first, so the guard gives its own reason there.
        var postgres = () => TestDialects.Get(TestDialects.PostgreSql).ConvertRegex(pattern);
        postgres.Should().Throw<Cel2Sql.Errors.ConversionException>()
            .Which.InternalDetails.Should().Contain(reason);
    }

    /// <summary>An escaped backslash before <c>Q</c> is no quoted text, and a space in a group is no flag.</summary>
    [Theory]
    [InlineData(@"\\Q")]
    [InlineData("(?:a b)")]
    public void Guard_EscapedBackslashOrSpaceInGroup_Accepted(string pattern)
    {
        foreach (var dialect in RegexDialects())
        {
            AssertAccepted(dialect, pattern);
        }
    }

    /// <summary>
    /// A flag group at the start, a non-capturing group and a well-formed count, <c>{n}</c>,
    /// <c>{n,}</c> or <c>{n,m}</c> with no leading zero (0 and 10 are counts), convert on every
    /// dialect with regular expressions.
    /// </summary>
    [Theory]
    [InlineData("(?i)abc")]
    [InlineData("(?:ab)+")]
    [InlineData("a{3}")]
    [InlineData("a{0}")]
    [InlineData("a{0,10}")]
    [InlineData("a{10,}")]
    [InlineData("(a|b){3}")]
    [InlineData(@"a\{01,2}")]
    [InlineData("a[{]01,2}")]
    public void Guard_LeadingFlagOrWellFormedCount_Accepted(string pattern)
    {
        foreach (var dialect in RegexDialects())
        {
            AssertAccepted(dialect, pattern);
        }
    }

    /// <summary>
    /// A brace that opens no counted repetition is literal text in RE2 (DuckDB, BigQuery) and,
    /// before a non-digit, in PostgreSQL's ARE, which rejects a malformed bound after a digit
    /// (<c>a{2,x}</c>: "invalid repetition count(s)"). Java (Spark, OpenSearch) and ICU (MySQL)
    /// reject every such brace ("Illegal repetition"), so conversion fails there rather than
    /// the query.
    /// </summary>
    [Theory]
    [InlineData("(a{x}b)+", true)]
    [InlineData("(a+){x}", true)]
    [InlineData("(a|b){red,blue}", true)]
    [InlineData("(a|b){,3}x", true)]
    [InlineData("(a|b){x}", true)]
    [InlineData("a{", true)]
    [InlineData("(a|b){2,x}", false)]
    [InlineData("a{2", false)]
    [InlineData("a{1,2,3}", false)]
    public void Guard_BraceThatOpensNoCount_ByDialect(string pattern, bool literalOnPostgres)
    {
        foreach (var name in new[] { TestDialects.DuckDb, TestDialects.BigQuery })
        {
            AssertAccepted(TestDialects.Get(name), pattern);
        }
        var postgres = TestDialects.Get(TestDialects.PostgreSql);
        if (literalOnPostgres)
        {
            AssertAccepted(postgres, pattern);
        }
        else
        {
            AssertRefused(postgres, pattern);
        }
        foreach (var dialect in new[] { TestDialects.Get(TestDialects.MySql), TestDialects.Get(TestDialects.Spark), new Cel2Sql.Dialects.OpenSearch.OpenSearchDialect() })
        {
            AssertRefused(dialect, pattern);
        }
    }

    /// <summary>
    /// Conversion fails with the regex error: <see cref="Cel2Sql.Errors.ErrorMessages.InvalidPattern"/>,
    /// or "Invalid regex pattern" on MySQL and BigQuery.
    /// </summary>
    private static void AssertRefused(Cel2Sql.Dialects.IDialect dialect, string pattern)
    {
        string name = dialect.Name + " " + pattern;
        var ast = CelTestEnv.Compile(Matches(pattern));
        var direct = () => dialect.ConvertRegex(pattern);
        direct.Should().Throw<Cel2Sql.Errors.ConversionException>(name)
            .Which.UserMessage.Should().BeOneOf(new[] { Cel2Sql.Errors.ErrorMessages.InvalidPattern, "Invalid regex pattern" }, name);
        var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect));
        convert.Should().Throw<Cel2Sql.Errors.ConversionException>(name)
            .Which.UserMessage.Should().BeOneOf(new[] { Cel2Sql.Errors.ErrorMessages.InvalidPattern, "Invalid regex pattern" }, name);
        var bound = () => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect));
        bound.Should().Throw<Cel2Sql.Errors.ConversionException>(name)
            .Which.UserMessage.Should().BeOneOf(new[] { Cel2Sql.Errors.ErrorMessages.InvalidPattern, "Invalid regex pattern" }, name);
    }

    private static void AssertAccepted(Cel2Sql.Dialects.IDialect dialect, string pattern)
    {
        string name = dialect.Name + " " + pattern;
        var ast = CelTestEnv.Compile(Matches(pattern));
        var direct = () => dialect.ConvertRegex(pattern);
        direct.Should().NotThrow(name);
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect)).Should().NotBeNullOrEmpty(name);
        Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect)).Sql.Should().NotBeNullOrEmpty(name);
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
