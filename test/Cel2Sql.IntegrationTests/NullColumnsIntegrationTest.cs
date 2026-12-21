using AwesomeAssertions;
using Cel2Sql.Conformance;
using Cel2Sql.IntegrationTests.Conformance;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;

namespace Cel2Sql.IntegrationTests;

/// <summary>
/// Runs, on a real engine, the forms of conformance SPEC.md, "NULL columns", "NULL list
/// columns" and "Missing keys and JSON null" (suite v0.16.0) in positions the suite's cases do
/// not reach: a column in a list literal and membership in a list column as the condition of a
/// conditional, an element of a JSON list holding a null in a list literal under all(), and
/// exists_one() over a list of objects read from a JSON key under NOT. The data are the suite's
/// fixtures: <c>people</c> row 28 has NULL lists and row 29 a NULL name and age; <c>product</c>
/// row 7 has the labels <c>[null, "new"]</c>, rows 3, 6 and 7 no variants. The expected ids are
/// CEL's, a row on which CEL fails being left out. Each check runs with inline SQL and with
/// bound parameters.
/// </summary>
public abstract class NullColumnsIntegrationTestBase
{
    private readonly IConformanceRowsEngine _engine;

    protected NullColumnsIntegrationTestBase(IConformanceRowsEngine engine) => _engine = engine;

    private static long[] AllPeopleBut(params long[] ids) =>
        Enumerable.Range(1, 29).Select(i => (long)i).Except(ids).ToArray();

    public static IEnumerable<object[]> Cases() => new[]
    {
        // Row 29's NULL name is in no list: the condition is false there, not NULL.
        new object[] { "default", "people", "(name in [\"Alice\", \"Bob\"] ? 1 : 0) == 0", AllPeopleBut(1, 2) },
        // Row 28's NULL string_list: CEL fails on the membership, which must be NULL there.
        new object[] { "default", "people", "(\"a\" in string_list ? 1 : 0) == 0", AllPeopleBut(1, 28) },
        // Row 7's null label is in no list, so all() is false there; rows 3 and 6 have no labels.
        new object[] { "product", "product", "product.metadata.labels.all(l, l in [\"new\", \"old\"])", new long[] { 2, 5 } },
        // Row 1 has one red variant; rows 3, 6 and 7 have no variants, where CEL fails.
        new object[] { "product", "product", "!product.metadata.variants.exists_one(v, v.color == \"red\")", new long[] { 2, 4, 5 } },
    };

    protected void AssertSelects(string env, string table, string cel, long[] expected)
    {
        SuiteEnvironment spec = ConformanceSuite.Instance.Environments[env];
        var ast = ConformanceEnvironments.Build(spec, false).Compile(cel);
        var options = ConformanceEnvironments.Options(spec, ConformanceRunner.Implemented[_engine.Name]);

        string sql = Cel2SqlConverter.Convert(ast, options);
        _engine.QueryIds("SELECT id FROM " + table + " WHERE " + sql, null).Order()
            .Should().Equal(expected, "inline SQL: " + sql);

        ConvertResult result = Cel2SqlConverter.ConvertParameterized(ast, options);
        _engine.QueryIds("SELECT id FROM " + table + " WHERE " + result.Sql, result.Parameters).Order()
            .Should().Equal(expected, "parameterized SQL: " + result.Sql);
    }
}

public sealed class PostgresNullColumnsIntegrationTest
    : NullColumnsIntegrationTestBase, IClassFixture<ConformanceEngine<PostgresFixture>>
{
    public PostgresNullColumnsIntegrationTest(ConformanceEngine<PostgresFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Selects(string env, string table, string cel, long[] expected) => AssertSelects(env, table, cel, expected);
}

public sealed class MySqlNullColumnsIntegrationTest
    : NullColumnsIntegrationTestBase, IClassFixture<ConformanceEngine<MySqlFixture>>
{
    public MySqlNullColumnsIntegrationTest(ConformanceEngine<MySqlFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Selects(string env, string table, string cel, long[] expected) => AssertSelects(env, table, cel, expected);
}

public sealed class SqliteNullColumnsIntegrationTest
    : NullColumnsIntegrationTestBase, IClassFixture<ConformanceEngine<SqliteFixture>>
{
    public SqliteNullColumnsIntegrationTest(ConformanceEngine<SqliteFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Selects(string env, string table, string cel, long[] expected) => AssertSelects(env, table, cel, expected);
}

public sealed class DuckDbNullColumnsIntegrationTest
    : NullColumnsIntegrationTestBase, IClassFixture<ConformanceEngine<DuckDbFixture>>
{
    public DuckDbNullColumnsIntegrationTest(ConformanceEngine<DuckDbFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Selects(string env, string table, string cel, long[] expected) => AssertSelects(env, table, cel, expected);
}
