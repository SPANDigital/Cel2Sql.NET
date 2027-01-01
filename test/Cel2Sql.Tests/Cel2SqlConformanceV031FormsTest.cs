using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.31.0 rules that the suite's cases do not reach: a JSON key
/// gets no reserved-word check on the six SQL dialects, in every place a key is written
/// (SPEC.md, "Reserved words", "JSON keys"), and each dialect's column-name limit (SPEC.md,
/// "Limits", "Column names"), including OpenSearch's 50,000 characters, which no case pins.
/// </summary>
public class Cel2SqlConformanceV031FormsTest
{
    private static readonly SuiteEnvironment Default = ConformanceSuite.Instance.Environments["default"];
    private static readonly SuiteEnvironment Product = ConformanceSuite.Instance.Environments["product"];

    private static string Convert(string cel, string dialect)
    {
        SuiteEnvironment env = cel.Contains("product.") ? Product : Default;
        return Cel2SqlConverter.Convert(ConformanceEnvironments.Build(env, false).Compile(cel),
            ConformanceEnvironments.Options(env, TestDialects.Get(dialect)));
    }

    private static string ConvertOpenSearch(string cel) =>
        Cel2SqlConverter.Convert(ConformanceEnvironments.Build(Default, false).Compile(cel),
            ConformanceEnvironments.Options(Default, new OpenSearchDialect()));

    public static TheoryData<string, string> KeysOnEverySqlDialect()
    {
        var data = new TheoryData<string, string>();
        string[] forms =
        {
            "page[\"select\"] == \"yes\"",
            "page.select == \"yes\"",
            "has(page.select)",
            "product.metadata[\"select\"][\"user\"] == \"yes\"",
            "product.metadata.user[\"select\"] == \"yes\"",
            "has(product.metadata.select.user)",
            "product.items.exists(i, i[\"select\"] == \"yes\")",
            "product.items.exists(i, i.select == \"yes\")",
        };
        foreach (string d in TestDialects.Available)
        {
            foreach (string f in forms)
            {
                data.Add(d, f);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(KeysOnEverySqlDialect))]
    public void AReservedWordAsAJsonKeyConverts(string dialect, string cel)
    {
        Convert(cel, dialect).Should().Contain("select");
    }

    [Theory]
    [InlineData("page[\"select\"] == \"yes\"")]
    [InlineData("page.select == \"yes\"")]
    public void OpenSearchChecksAKeyAsAFieldName(string cel)
    {
        Action convert = () => ConvertOpenSearch(cel);
        convert.Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("reserved");
    }

    [Theory]
    [InlineData("page[\"not-a-name\"] == \"yes\"")]
    [InlineData("page[\"\"] == \"yes\"")]
    public void AKeyThatIsNotAPlainNameIsStillRefused(string cel)
    {
        // SPEC does not yet say what a port does with one; it stays refused as before.
        Action convert = () => Convert(cel, TestDialects.PostgreSql);
        convert.Should().Throw<ConversionException>();
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.BigQuery)]
    public void AJsonKeyMeetsNoColumnNameLimit(string dialect)
    {
        string key = "k" + new string('y', 399);
        Convert("page." + key + " == \"yes\"", dialect).Should().Contain(key);
        Convert("page[\"" + key + "\"] == \"yes\"", dialect).Should().Contain(key);
    }

    private static Action ConvertColumn(int length, Cel2Sql.Dialects.IDialect dialect)
    {
        string column = "c" + new string('z', length - 1);
        CelAst ast = CelEnvironment.NewBuilder().AddVariable(column, CelVarType.Int).Build().Compile(column + " == 2");
        return () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect).WithMaxOutputLength(200000));
    }

    [Theory]
    [InlineData(TestDialects.Spark, 5000)]
    [InlineData(TestDialects.Sqlite, 5000)]
    [InlineData(TestDialects.DuckDb, 5000)]
    [InlineData(TestDialects.PostgreSql, 63)]
    [InlineData(TestDialects.MySql, 64)]
    [InlineData(TestDialects.BigQuery, 300)]
    public void AColumnWithinTheLimitConverts(string dialect, int length)
    {
        ConvertColumn(length, TestDialects.Get(dialect)).Should().NotThrow();
    }

    [Fact]
    public void OpenSearchLimitsAColumnTo50000Characters()
    {
        ConvertColumn(50000, new OpenSearchDialect()).Should().NotThrow();
        ConvertColumn(50001, new OpenSearchDialect()).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("exceeds");
    }

    [Fact]
    public void AColumnAliasMeetsTheLimitAfterAliasing()
    {
        // The SQL name of the column is checked, not the CEL name.
        CelAst ast = CelEnvironment.NewBuilder().AddVariable("nick", CelVarType.Int).Build().Compile("nick == 2");
        string column = "c" + new string('z', 64);
        Action convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(TestDialects.MySql))
            .WithColumnAliases(new Dictionary<string, string> { ["nick"] = column }));
        convert.Should().Throw<ConversionException>().Which.InternalDetails.Should().Contain("exceeds");
    }
}
