using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Dialects.DuckDb;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;

namespace Cel2Sql.IntegrationTests.Conformance;

/// <summary>
/// The OpenSearch forms that the conformance suite's cases do not reach (negations pushed down
/// to other leaves, unary minus inside arithmetic, cast <c>SUBSTRING</c> bounds,
/// <c>exists()</c> with the element on the right, constant conditions other than the suite's),
/// run on the suite's <c>people</c> index on
/// OpenSearch and compared with the rows the same CEL selects on DuckDB, loaded from the suite's
/// fixtures. Each expression must run on the SQL plugin's current engine. Rows 28 and 29 hold
/// NULL columns, which the null-safe forms compare as CEL does on both (conformance SPEC.md,
/// "NULL columns"): <c>NOT x = v</c> on OpenSearch, and in a conditional's condition
/// <c>x IS NOT NULL AND x = v</c>.
///
/// Opt-in, as <see cref="OpenSearchConformanceRowsTest"/> is: <c>CEL2SQL_NET_OPENSEARCH_URL</c>
/// or <c>CEL2SQL_NET_TEST_OPENSEARCH=1</c>.
/// </summary>
[Collection(OpenSearchCollection.Name)]
public sealed class OpenSearchFormsIntegrationTest : IClassFixture<ConformanceEngine<DuckDbFixture>>
{
    private readonly OpenSearchConformanceEngine _openSearch;
    private readonly ConformanceEngine<DuckDbFixture> _duckDb;

    public OpenSearchFormsIntegrationTest(OpenSearchConformanceEngine openSearch, ConformanceEngine<DuckDbFixture> duckDb)
    {
        _openSearch = openSearch;
        _duckDb = duckDb;
    }

    [SkippableTheory]
    [InlineData("!(age in [30, 25])")]
    [InlineData("!name.contains(\"li\")")]
    [InlineData("!name.startsWith(\"A\")")]
    [InlineData("!name.endsWith(\"e\")")]
    [InlineData("!name.matches(\"^A\")")]
    [InlineData("!(age > 30 && name.startsWith(\"A\"))")]
    [InlineData("age > 10 && !(age < 20 || age > 40)")]
    [InlineData("!!(age < 20 || age > 40) && age > 10")]
    [InlineData("!(age >= 30)")]
    [InlineData("-age < -30")]
    [InlineData("10 - -age > 40")]
    [InlineData("(-age) * 2 < -60")]
    [InlineData("scores.exists(s, 86 < s)")]
    [InlineData("!(name != \"Alice\") || age != 30")]
    [InlineData("([17, 45].exists(a, a == age) ? 1 : 0) == 1")]
    [InlineData("(name == \"Alice\" ? 1 : 0) == 0")]
    [InlineData("(name == \"Alice\" ? 100 : age) > 40")]
    [InlineData("[\"Al\", \"Bo\"].exists(p, name.startsWith(p)) || [17, 45].exists(a, age == a)")]
    [InlineData("age >= 30 && name.charAt(age - 30) == \"e\"")]
    [InlineData("age >= 30 && name.substring(age - 30, age - 29) == \"e\"")]
    [InlineData("age >= 30 && name.indexOf(\"e\", age - 30) > 2")]
    [InlineData("true")]
    [InlineData("!false")]
    [InlineData("age > 40 || false")]
    [InlineData("!(age > 40 && true)")]
    [InlineData("[].all(x, x == name) && age > 40")]
    [InlineData("[].exists_one(x, x == name) || age > 40")]
    [InlineData("!(name in []) && age > 40")]
    public void SelectsTheRowsDuckDbSelects(string cel)
    {
        Skip.If(_openSearch.Unavailable != null, _openSearch.Unavailable);
        SuiteEnvironment spec = ConformanceSuite.Instance.Environments["default"];
        CelAst ast = ConformanceEnvironments.Build(spec, stringsExtension: true).Compile(cel);

        string want = Cel2SqlConverter.Convert(ast, ConformanceEnvironments.Options(spec, new DuckDbDialect()));
        long[] wantIds = Ids(_duckDb.QueryIds("SELECT id FROM people WHERE " + want, null));

        string got = Cel2SqlConverter.Convert(ast, ConformanceEnvironments.Options(spec, new OpenSearchDialect()));
        long[] gotIds = Ids(_openSearch.QueryIds("SELECT id FROM people AS people WHERE " + got, null));
        Assert.True(wantIds.SequenceEqual(gotIds),
            $"{cel}\n  opensearch: {got} -> [{string.Join(", ", gotIds)}]\n  duckdb: {want} -> [{string.Join(", ", wantIds)}]");

        ConvertResult bound = Cel2SqlConverter.ConvertParameterized(
            ast, ConformanceEnvironments.Options(spec, new OpenSearchDialect()));
        long[] boundIds = Ids(_openSearch.QueryIds("SELECT id FROM people AS people WHERE " + bound.Sql, bound.Parameters));
        Assert.True(wantIds.SequenceEqual(boundIds),
            $"{cel} (parameterized)\n  opensearch: {bound.Sql} -> [{string.Join(", ", boundIds)}]");
    }

    private static long[] Ids(IEnumerable<long> ids) => ids.Distinct().OrderBy(i => i).ToArray();
}
