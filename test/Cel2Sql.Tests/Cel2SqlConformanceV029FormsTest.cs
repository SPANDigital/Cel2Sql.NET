using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.29.0 rule that the suite's cases do not reach: a loop
/// variable is checked where its comprehension binds it, whether or not the body reads it and
/// whether or not the dialect's SQL writes it (SPEC.md, "Limits", Identifier length). On
/// OpenSearch, which writes <c>exists()</c> as a field predicate, and on MySQL, which writes a
/// comprehension over <c>map()</c>/<c>filter()</c> as a derived table.
/// </summary>
public class Cel2SqlConformanceV029FormsTest
{
    private static CelAst Compile(string cel) =>
        ConformanceEnvironments.Build(ConformanceSuite.Instance.Environments["default"], false).Compile(cel);

    private const string OpenSearch = "OpenSearch";

    private static string Convert(string cel, string dialect) =>
        Cel2SqlConverter.Convert(Compile(cel),
            ConformanceEnvironments.Options(ConformanceSuite.Instance.Environments["default"],
                dialect == OpenSearch ? new Dialects.OpenSearch.OpenSearchDialect() : TestDialects.Get(dialect)));

    private static Action Converting(string cel, string dialect) => () => Convert(cel, dialect);

    private static string Name(int length) => "x" + new string('a', length - 1);

    // --- OpenSearch -----------------------------------------------------------------------------

    [Theory]
    [InlineData("[1, 2].exists(score, true)")]
    [InlineData("[1, 2].exists(score, score == 1)")]
    [InlineData("string_list.exists(score, true)")]
    [InlineData("string_list.exists(score, score == \"b\")")]
    [InlineData("!string_list.exists(score, score == \"b\")")]
    public void OpenSearchRefusesAReservedLoopVariableWhereverItsSqlHoldsNoName(string cel)
    {
        Converting(cel, OpenSearch).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("reserved");
    }

    [Fact]
    public void OpenSearchChecksTheNameBeforeRefusingTheComprehension()
    {
        // all() has no form on OpenSearch, but the name is checked first, where it is bound.
        Converting("string_list.all(score, true)", OpenSearch).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("reserved");
    }

    [Fact]
    public void OpenSearchStillExpandsALiteralListWithAPlainName()
    {
        Convert("[1, 2].exists(x, true)", OpenSearch).Should().Be("(1 = 1 OR 1 = 1)");
        Convert("[1, 2].exists(user, true)", OpenSearch).Should().Be("(1 = 1 OR 1 = 1)");
    }

    // --- MySQL: the derived table of a comprehension over map() or filter() --------------------

    [Theory]
    [InlineData("[1, 2].map({0}, 1).exists(y, y == 1)")]
    [InlineData("string_list.filter({0}, true).exists(y, y == \"b\")")]
    public void MySqlChecksTheInnerLoopVariableOfADerivedTable(string template)
    {
        Converting(string.Format(template, Name(257)), TestDialects.MySql).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("exceeds");
        Converting(string.Format(template, "select"), TestDialects.MySql).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("reserved");
        Convert(string.Format(template, Name(256)), TestDialects.MySql).Should().Contain(" AS y");
    }

    // --- A reserved word the body reads ---------------------------------------------------------

    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.Spark)]
    public void AReservedLoopVariableTheBodyReadsIsRefused(string dialect)
    {
        Converting("string_list.exists(user, user == \"b\")", dialect).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("reserved");
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.Sqlite)]
    [InlineData(TestDialects.DuckDb)]
    [InlineData(TestDialects.BigQuery)]
    [InlineData(TestDialects.Spark)]
    [InlineData(OpenSearch)]
    public void SelectAsALoopVariableIsRefusedEverywhere(string dialect)
    {
        // Never AS select.
        Converting("string_list.exists(select, select == \"b\")", dialect).Should().Throw<ConversionException>();
        Converting("[1, 2].exists(select, true)", dialect).Should().Throw<ConversionException>();
    }
}
