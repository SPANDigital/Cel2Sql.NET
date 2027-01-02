using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.27.0 rules that the suite's cases do not reach: column
/// names from <c>WithColumnAliases</c> compared with an iteration variable and the limits of
/// generated names (SPEC.md, "JSON lists"), Spark's strict <c>filter()</c> and the
/// <c>exists_one()</c> guard ("Comprehensions on Spark", A predicate that can be NULL where CEL
/// fails) and null-safe <c>==</c> of two columns at the top ("NULL columns").
/// </summary>
public class Cel2SqlConformanceV027FormsTest
{
    private static CelAst Compile(string env, string cel) =>
        ConformanceEnvironments.Build(ConformanceSuite.Instance.Environments[env], false).Compile(cel);

    private static Action<ConvertOptions> Options(string env, string dialect) =>
        ConformanceEnvironments.Options(ConformanceSuite.Instance.Environments[env], TestDialects.Get(dialect));

    private static string Convert(string env, string cel, string dialect) =>
        Cel2SqlConverter.Convert(Compile(env, cel), Options(env, dialect));

    private static string ConvertAliased(string cel, string dialect, Dictionary<string, string> aliases) =>
        Cel2SqlConverter.Convert(Compile("default", cel),
            o => o.WithDialect(TestDialects.Get(dialect)).WithJsonVariables("labels").WithColumnAliases(aliases));

    // --- Column names ---------------------------------------------------------------------------

    [Fact]
    public void AnIterationVariableEqualToAColumnNameExactlyIsRenamed()
    {
        // CEL sees two names, but name is written usr_name: one name in SQL (SPEC.md, "JSON
        // lists", Column names).
        ConvertAliased("labels.exists(usr_name, usr_name == name)", TestDialects.PostgreSql,
                new Dictionary<string, string> { ["name"] = "usr_name" })
            .Should().Be("EXISTS (SELECT 1 FROM jsonb_array_elements_text(labels) AS usr_name_1(usr_name_1) WHERE usr_name_1 IS NOT DISTINCT FROM usr_name)");
    }

    [Fact]
    public void AnIterationVariableEqualToAColumnNameIgnoringCaseIsRenamed()
    {
        ConvertAliased("labels.exists(USR_NAME, USR_NAME == name)", TestDialects.DuckDb,
                new Dictionary<string, string> { ["name"] = "usr_name" })
            .Should().Contain("AS _t(USR_NAME_1) WHERE USR_NAME_1 IS NOT DISTINCT FROM usr_name");
    }

    [Fact]
    public void AColumnNameThatIsNotReadRenamesNothing()
    {
        // Nothing is renamed, but the range names its column (suite v0.28.0,
        // json/loop_variable_shadows_column_alias): with AS usr_name alone, usr_name would be
        // the row's column.
        ConvertAliased("labels.exists(usr_name, usr_name == \"x\")", TestDialects.PostgreSql,
                new Dictionary<string, string> { ["name"] = "usr_name" })
            .Should().Be("EXISTS (SELECT 1 FROM jsonb_array_elements_text(labels) AS usr_name(usr_name) WHERE usr_name = 'x')");
    }

    [Fact]
    public void AnAliasEqualToItsOwnNameChangesNothing()
    {
        ConvertAliased("labels.exists(x, x == name)", TestDialects.PostgreSql,
                new Dictionary<string, string> { ["name"] = "name" })
            .Should().Be("EXISTS (SELECT 1 FROM jsonb_array_elements_text(labels) AS x(x) WHERE x IS NOT DISTINCT FROM name)");
    }

    // --- Limits of generated names ------------------------------------------------------------

    private static string LongNested(string inner, string outer) =>
        "[\"x\"].exists(" + outer + ", doc.labels.exists(" + inner + ", " + inner + " == " + outer + "))";

    [Fact]
    public void APostgresNameIsCutToSixtyThreeBytes()
    {
        string inner = new string('a', 62);
        string sql = Convert("default", LongNested(inner, inner.ToUpperInvariant()), TestDialects.PostgreSql);
        sql.Should().Contain("AS " + new string('a', 61) + "_1(" + new string('a', 61) + "_1) WHERE");
    }

    [Fact]
    public void ACutNameThatIsTakenTriesTheNextSuffixOnTheBaseCutForIt()
    {
        // aaa..._1 (63 characters) is an iteration variable of the expression, so it is taken.
        string inner = new string('a', 62);
        string taken = new string('a', 61) + "_1";
        string cel = "[\"q\"].exists(" + taken + ", " + taken + " == \"q\") || " + LongNested(inner, inner.ToUpperInvariant());
        string sql = Convert("default", cel, TestDialects.PostgreSql);
        sql.Should().Contain("AS " + new string('a', 61) + "_2(" + new string('a', 61) + "_2) WHERE");
    }

    [Fact]
    public void TheTenthSuffixCutsOneMoreCharacter()
    {
        // Ten sibling renames of a 62-character name: _10 leaves room for 60 characters.
        string inner = new string('b', 62);
        var parts = Enumerable.Repeat(LongNested(inner, inner.ToUpperInvariant()), 10);
        string sql = Convert("default", string.Join(" || ", parts), TestDialects.PostgreSql);
        sql.Should().Contain("AS " + new string('b', 61) + "_9(" + new string('b', 61) + "_9) WHERE");
        sql.Should().Contain("AS " + new string('b', 60) + "_10(" + new string('b', 60) + "_10) WHERE");
    }

    [Fact]
    public void OtherDialectsKeepTheWholeName()
    {
        string inner = new string('a', 62);
        foreach (string dialect in new[] { TestDialects.DuckDb, TestDialects.Sqlite, TestDialects.MySql, TestDialects.BigQuery })
        {
            Convert("default", LongNested(inner, inner.ToUpperInvariant()), dialect).Should().Contain(inner + "_1");
        }
    }

    [Fact]
    public void TheDialectLimits()
    {
        TestDialects.Get(TestDialects.PostgreSql).MaxGeneratedNameLength.Should().Be(63);
        TestDialects.Get(TestDialects.MySql).MaxGeneratedNameLength.Should().Be(256);
        TestDialects.Get(TestDialects.BigQuery).MaxGeneratedNameLength.Should().Be(300);
        foreach (string dialect in new[] { TestDialects.Sqlite, TestDialects.DuckDb, TestDialects.Spark })
        {
            TestDialects.Get(dialect).MaxGeneratedNameLength.Should().Be(0);
        }
    }

    // --- Spark filter() and exists_one() ------------------------------------------------------

    [Theory]
    [InlineData("string_list.filter(x, x == \"a\")")]
    [InlineData("string_list.filter(x, x != name)")]
    [InlineData("string_list.filter(x, !(x == \"a\") && (x == name || mark == x))")]
    [InlineData("string_list.filter(x, true)")]
    public void SparkFilterStaysPlainWhereThePredicateCannotBeNull(string cel)
    {
        Convert("default", "size(" + cel + ") == 0", TestDialects.Spark).Should().StartWith("array_size(filter(");
    }

    [Theory]
    [InlineData("string_list.filter(x, adult)")]
    [InlineData("string_list.filter(x, x > \"a\")")]
    [InlineData("string_list.filter(x, x == \"a\" && adult)")]
    [InlineData("string_list.filter(x, x.startsWith(\"a\"))")]
    [InlineData("string_list.filter(x, page.title == x)")]
    public void SparkFilterTakesTheAggregateWhereThePredicateCanBeNull(string cel)
    {
        Convert("default", "size(" + cel + ") == 0", TestDialects.Spark).Should().StartWith("array_size(aggregate(");
    }

    [Fact]
    public void SparkExistsOneFollowsTheSameRule()
    {
        Convert("default", "string_list.exists_one(x, x == name)", TestDialects.Spark)
            .Should().Be("array_size(filter(string_list, x -> x <=> name)) = 1");
        Convert("default", "string_list.exists_one(x, x > name)", TestDialects.Spark)
            .Should().StartWith("CASE WHEN forall(string_list, x -> (x > name) IS NOT NULL) THEN ");
        // As the operand of an operator other than AND, OR and NOT, the guarded form needs no
        // parentheses; the bare count does.
        Convert("default", "active == string_list.exists_one(x, x > name)", TestDialects.Spark)
            .Should().StartWith("active = CASE WHEN forall(");
    }

    [Fact]
    public void ALongChainOfAndsIsReadOnce()
    {
        string pred = string.Join(" && ", Enumerable.Range(0, 300).Select(i => "x != \"v" + i + "\""));
        string sql = Cel2SqlConverter.Convert(Compile("default", "size(string_list.filter(x, " + pred + ")) == 0"),
            o => o.WithDialect(TestDialects.Get(TestDialects.Spark)).WithMaxDepth(1000).WithMaxOutputLength(1_000_000));
        sql.Should().StartWith("array_size(filter(");
    }

    [Fact]
    public void ADeepFilterPredicateStaysWithinTheDepthLimit()
    {
        // The parser balances the chain, about nine levels for 300 terms.
        string pred = string.Join(" && ", Enumerable.Range(0, 300).Select(i => "x != \"v" + i + "\""));
        Action deep = () => Cel2SqlConverter.Convert(Compile("default", "size(string_list.filter(x, " + pred + ")) == 0"),
            o => o.WithDialect(TestDialects.Get(TestDialects.Spark)).WithMaxDepth(6));
        deep.Should().Throw<ConversionException>();
    }

    // --- == of two columns at the top ---------------------------------------------------------

    [Fact]
    public void TwoColumnsAtTheTopAreNullSafeOnEveryDialectButOpenSearch()
    {
        Convert("default", "name == mark", TestDialects.DuckDb).Should().Be("name IS NOT DISTINCT FROM mark");
        Convert("default", "name == mark", TestDialects.BigQuery).Should().Be("name IS NOT DISTINCT FROM mark");
        Convert("default", "name == mark", TestDialects.Spark).Should().Be("name <=> mark");
        Action os = () => Cel2SqlConverter.Convert(Compile("default", "name == mark"),
            o => o.WithDialect(new Dialects.OpenSearch.OpenSearchDialect()));
        os.Should().Throw<ConversionException>();
    }

    [Fact]
    public void AColumnAgainstAParameterKeepsPlainEqualsAtTheTop()
    {
        ConvertResult r = Cel2SqlConverter.ConvertParameterized(Compile("default", "name == \"a\""),
            Options("default", TestDialects.PostgreSql));
        r.Sql.Should().Be("name = $1");
    }
}
