using AwesomeAssertions;
using Cel2Sql.Dialects;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// The RE2 syntax check (<see cref="Re2Syntax"/>, conformance SPEC.md, "Regular expression
/// safety", rule 9), the backreference refusal (rule 6) and the bracket-expression rule for ICU
/// and Java (rule 8). The patterns are those the Python library checks its port against; each
/// was checked against Go's regexp/syntax (<c>syntax.Parse(p, syntax.Perl)</c>), which the
/// check ports.
/// </summary>
public class Cel2SqlRe2SyntaxTest
{
    private static IEnumerable<IDialect> RegexDialects() => new IDialect[]
    {
        TestDialects.Get(TestDialects.PostgreSql), TestDialects.Get(TestDialects.MySql), TestDialects.Get(TestDialects.DuckDb),
        TestDialects.Get(TestDialects.BigQuery), TestDialects.Get(TestDialects.Spark), new Cel2Sql.Dialects.OpenSearch.OpenSearchDialect(),
    };

    /// <summary>Patterns Go's regexp/syntax compiles.</summary>
    [Theory]
    [InlineData("abc")]
    [InlineData("(?i)abc")]
    [InlineData("(?:ab)+")]
    [InlineData("(?P<n>a)")]
    [InlineData("(?<n>a)")]
    [InlineData("(?)a")]
    [InlineData("(?i-s:a)")]
    [InlineData("a*?b+?c??")]
    [InlineData("a{2}b{2,}c{2,5}?")]
    [InlineData("a{,2}")] // not a count: a literal {
    [InlineData("a{1000}")]
    [InlineData(@"\d\D\s\S\w\W\b\B\A\z")]
    [InlineData(@"\pL\p{Greek}\p{greek}\p{Old_Italic}\p{^L}\PL\p{Letter}\p{Any}")]
    [InlineData("[a-z]")]
    [InlineData("[]a]")]
    [InlineData("[^]a]")]
    [InlineData("[a-]")]
    [InlineData("[-a]")]
    [InlineData("[[:alpha:][:^digit:]]")]
    [InlineData("[a[b]")] // a [ in a bracket expression is a member
    [InlineData(@"[\d\pL\x41-\x{5A}]")]
    [InlineData(@"\x41\x{1F600}\101\0\12")] // \12 is an octal escape in RE2
    [InlineData(@"\.\_\-\[\]\{\}")]
    [InlineData(@"\a\f\n\r\t\v")]
    [InlineData(@"\Q(+\E")]
    [InlineData("^*")]
    [InlineData("()*")]
    [InlineData("a|")]
    [InlineData("|a")]
    [InlineData("[\U0001F600-\U0001F603]")] // a range of code points outside the BMP
    [InlineData("\U0001F600+")]
    public void Re2_Compiles(string pattern) =>
        Re2Syntax.Error(pattern).Should().BeNull(pattern);

    /// <summary>Patterns it does not, with the reason.</summary>
    [Theory]
    [InlineData(@"(a)\1", "invalid escape")] // a backreference
    [InlineData(@"\8", "invalid escape")]
    [InlineData(@"\k<n>", "invalid escape")]
    [InlineData(@"\Z", "invalid escape")]
    [InlineData(@"\G", "invalid escape")]
    [InlineData(@"\C", "invalid escape")]
    [InlineData(@"\e", "invalid escape")]
    [InlineData(@"\é", "invalid escape")]
    [InlineData(@"\x4", "invalid escape")]
    [InlineData(@"\x{}", "invalid escape")]
    [InlineData(@"\x{110000}", "invalid escape")]
    [InlineData(@"a\", "trailing backslash")]
    [InlineData("(?=a)", "Perl syntax")]
    [InlineData("(?!a)", "Perl syntax")]
    [InlineData("(?<=a)b", "named capture")]
    [InlineData("(?<!a)b", "named capture")]
    [InlineData("(?>a)", "Perl syntax")]
    [InlineData("(?(1)a|b)", "Perl syntax")]
    [InlineData("(?#c)", "Perl syntax")]
    [InlineData("(?x)a", "Perl syntax")]
    [InlineData("(?i-)a", "Perl syntax")]
    [InlineData("(?P<>a)", "named capture")]
    [InlineData("(?P<n-1>a)", "named capture")]
    [InlineData("(?P=n)", "Perl syntax")]
    [InlineData("a++", "nested repetition")]
    [InlineData("a*+", "nested repetition")]
    [InlineData("a**", "nested repetition")]
    [InlineData("a{2}{3}", "nested repetition")]
    [InlineData("*a", "missing argument")]
    [InlineData("(*a)", "missing argument")]
    [InlineData("a|*", "missing argument")]
    [InlineData("(?i)*", "missing argument")]
    [InlineData("a{1001}", "invalid repeat count")]
    [InlineData("a{3,2}", "invalid repeat count")]
    [InlineData("(a{30}){40}", "invalid repeat count")]
    [InlineData("([a[b]c)]+)+b", "unexpected )")]
    [InlineData("a)", "unexpected )")]
    [InlineData("(a", "missing closing )")]
    [InlineData("[a", "missing closing ]")]
    [InlineData("[]", "missing closing ]")]
    [InlineData("[z-a]", "character class range")]
    [InlineData(@"[a-\d]", "invalid escape")]
    [InlineData("[[:foo:]]", "character class range")]
    [InlineData("[[:a]b:]", "character class range")]
    [InlineData(@"\p{Foo}", "character class range")]
    [InlineData(@"\p{Greek", "character class range")]
    [InlineData(@"\p", "character class range")]
    [InlineData("[\U0001F603-\U0001F600]", "character class range")]
    public void Re2_DoesNotCompile(string pattern, string reason) =>
        Re2Syntax.Error(pattern).Should().NotBeNull(pattern).And.Contain(reason);

    /// <summary>Not RE2, or a backreference: refused on every dialect with regular expressions, inline and bound.</summary>
    [Theory]
    [InlineData(@"(a)\1")]
    [InlineData(@"\12")] // octal in RE2, a backreference in PostgreSQL, ICU and Java
    [InlineData(@"[\1]")]
    [InlineData("([a[b]c)]+)+b")]
    [InlineData("(a")]
    [InlineData("a++")]
    [InlineData("(?>a)")]
    [InlineData("a{1001}")]
    [InlineData(@"\p{Foo}")]
    [InlineData("[z-a]")]
    public void RefusedOnEveryDialect(string pattern)
    {
        var ast = CelTestEnv.Compile(Matches(pattern));
        foreach (IDialect dialect in RegexDialects())
        {
            string name = dialect.Name.ToString();
            var direct = () => dialect.ConvertRegex(pattern);
            direct.Should().Throw<ConversionException>(name);
            var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect));
            convert.Should().Throw<ConversionException>(name);
            var bound = () => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect));
            bound.Should().Throw<ConversionException>(name);
        }
    }

    [Theory]
    [InlineData(@"\\1")]
    [InlineData(@"[\\1]")]
    [InlineData("a{2}b")]
    [InlineData(@"^[\[(]")]
    [InlineData("a&&b")]
    public void AcceptedOnEveryDialect(string pattern)
    {
        foreach (IDialect dialect in RegexDialects())
        {
            var direct = () => dialect.ConvertRegex(pattern);
            direct.Should().NotThrow(dialect.Name.ToString());
        }
    }

    /// <summary>
    /// Rule 8: on MySQL, Spark and OpenSearch a <c>[</c> inside a bracket expression (a POSIX
    /// class included) and <c>&amp;&amp;</c> are refused; RE2 and PostgreSQL's ARE read them as
    /// members, and those dialects accept them.
    /// </summary>
    [Theory]
    [InlineData("^[[(]")]
    [InlineData("[[:alpha:]]")]
    [InlineData("[a&&b]")]
    [InlineData("[^a[]")]
    [InlineData("[]a[]")]
    [InlineData(@"[a\]&&b]")]
    [InlineData("[a[")]
    public void BracketSet_RefusedWhereTheEngineNestsSets(string pattern)
    {
        var check = () => RegexGuard.CheckBracketSets(pattern, "Invalid regex pattern");
        check.Should().Throw<ConversionException>();
        foreach (IDialect dialect in new IDialect[]
        {
            TestDialects.Get(TestDialects.MySql), TestDialects.Get(TestDialects.Spark), new Cel2Sql.Dialects.OpenSearch.OpenSearchDialect(),
        })
        {
            var convert = () => dialect.ConvertRegex(pattern);
            convert.Should().Throw<ConversionException>(dialect.Name.ToString());
        }
    }

    [Theory]
    [InlineData(@"^[\[(]")]
    [InlineData(@"[\[\]]")]
    [InlineData("[a&b]")]
    [InlineData("[&]&")]
    [InlineData("[]a]")]
    [InlineData("a&&b")]
    [InlineData(@"\[[a]")]
    [InlineData(@"[a\&&b]")]
    public void BracketSet_Accepted(string pattern)
    {
        var check = () => RegexGuard.CheckBracketSets(pattern, "Invalid regex pattern");
        check.Should().NotThrow();
    }

    [Theory]
    [InlineData("^[[(]")]
    [InlineData("[[:alpha:]]")]
    [InlineData("[a&&b]")]
    public void BracketSet_AcceptedWhereTheEngineReadsASet(string pattern)
    {
        foreach (string d in new[] { TestDialects.PostgreSql, TestDialects.DuckDb, TestDialects.BigQuery })
        {
            var convert = () => TestDialects.Get(d).ConvertRegex(pattern);
            convert.Should().NotThrow(d);
        }
    }

    /// <summary><c>name.matches("&lt;pattern&gt;")</c>, the pattern written as a CEL string literal.</summary>
    private static string Matches(string pattern) => "name.matches(\"" + pattern.Replace(@"\", @"\\", StringComparison.Ordinal) + "\")";
}
