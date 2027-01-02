using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.28.0 rules that the suite's cases do not reach: the
/// alias limit a loop variable meets (SPEC.md, "Limits", Identifier length) at its edges and
/// beside the column-name limit a field keeps, and PostgreSQL's column alias for an iterator
/// that hides an aliased column (SPEC.md, "Environments", Column aliases).
/// </summary>
public class Cel2SqlConformanceV028FormsTest
{
    private static CelAst Compile(string cel) =>
        ConformanceEnvironments.Build(ConformanceSuite.Instance.Environments["default"], false).Compile(cel);

    private static string Convert(string cel, string dialect) =>
        Cel2SqlConverter.Convert(Compile(cel),
            ConformanceEnvironments.Options(ConformanceSuite.Instance.Environments["default"], TestDialects.Get(dialect)));

    private static string ConvertAliased(string cel, string dialect, Dictionary<string, string> aliases) =>
        Cel2SqlConverter.Convert(Compile(cel),
            o => o.WithDialect(TestDialects.Get(dialect)).WithJsonVariables("labels").WithColumnAliases(aliases));

    private static string Exists(string x) => "string_list.exists(" + x + ", " + x + " == \"b\")";

    private static string Name(char c, int length) => "x" + new string(c, length - 1);

    // --- Loop variables meet the alias limit ----------------------------------------------------

    [Theory]
    [InlineData(TestDialects.MySql, 256)]
    [InlineData(TestDialects.BigQuery, 300)]
    [InlineData(TestDialects.PostgreSql, 63)]
    public void ALoopVariableAtTheAliasLimitConverts(string dialect, int limit)
    {
        string x = Name('a', limit);
        Convert(Exists(x), dialect).Should().Contain("AS " + x + " WHERE");
    }

    [Theory]
    [InlineData(TestDialects.MySql, 257)]
    [InlineData(TestDialects.BigQuery, 301)]
    [InlineData(TestDialects.PostgreSql, 64)]
    public void ALoopVariablePastTheAliasLimitIsRefused(string dialect, int length)
    {
        Action convert = () => Convert(Exists(Name('a', length)), dialect);
        convert.Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("exceeds");
    }

    [Theory]
    [InlineData(TestDialects.Spark)]
    [InlineData(TestDialects.DuckDb)]
    [InlineData(TestDialects.Sqlite)]
    public void ALoopVariableHasNoLimitWhereTheDialectSetsNone(string dialect)
    {
        string x = Name('a', 1000);
        Convert(Exists(x), dialect).Should().Contain(x);
    }

    [Fact]
    public void ALoopVariableTheBodyDoesNotReadIsCheckedToo()
    {
        // The element is written as an alias whether it is read or not; PostgreSQL would
        // truncate a 64-byte one.
        Action convert = () => Convert("string_list.exists(" + Name('a', 64) + ", true)", TestDialects.PostgreSql);
        convert.Should().Throw<ConversionException>();
    }

    [Fact]
    public void ALoopVariableKeepsTheOtherFieldNameRules()
    {
        Action mysql = () => Convert("string_list.exists(select, select == \"b\")", TestDialects.MySql);
        mysql.Should().Throw<Exception>();
    }

    [Theory]
    [InlineData(TestDialects.MySql, 65)]
    [InlineData(TestDialects.BigQuery, 301)]
    public void AFieldKeepsTheColumnNameLimit(string dialect, int length)
    {
        // A column is a table column, so its name keeps the column-name limit.
        string column = Name('f', length);
        CelAst ast = CelEnvironment.NewBuilder().AddVariable(column, CelVarType.String).Build()
            .Compile(column + " == \"x\"");
        Action convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialect)));
        convert.Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("exceeds");
    }

    // --- PostgreSQL: an iterator that hides an aliased column -----------------------------------

    [Fact]
    public void AnIteratorThatHidesAnAliasedColumnIgnoringCaseNamesItsColumn()
    {
        ConvertAliased("labels.exists(USR_NAME, USR_NAME == \"x\")", TestDialects.PostgreSql,
                new Dictionary<string, string> { ["name"] = "usr_name" })
            .Should().Be("EXISTS (SELECT 1 FROM jsonb_array_elements_text(labels) AS USR_NAME(USR_NAME) WHERE USR_NAME = 'x')");
    }

    [Fact]
    public void AnIteratorWithAnotherNameIsWrittenAsBefore()
    {
        ConvertAliased("labels.exists(x, x == \"x\")", TestDialects.PostgreSql,
                new Dictionary<string, string> { ["name"] = "usr_name" })
            .Should().Be("EXISTS (SELECT 1 FROM jsonb_array_elements_text(labels) AS x(x) WHERE x = 'x')");
    }
}
