using System.Data.Common;
using AwesomeAssertions;
using Cel2Sql.Conformance;
using Cel2Sql.IntegrationTests.Conformance;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;

namespace Cel2Sql.IntegrationTests;

/// <summary>
/// Runs, on a real engine, the forms of conformance SPEC.md, "Missing keys and JSON null" (suite
/// v0.13.0) in positions the suite's cases do not reach: an any-of or a JSON null test under
/// NOT but not directly, as the condition of a conditional, at the top beside AND; a guarded
/// all() under NOT; a dyn JSON number in a list of numbers; map() and filter() of [] chained.
/// MySQL 8.0 and 8.4 make a semijoin of <c>NOT (FALSE NOT IN (SELECT ... FROM JSON_TABLE(...)))</c>
/// and of <c>TRUE IN</c> in these positions, which selects nothing, so there the form is
/// compared with TRUE. The data are the suite's fixtures (dataset <c>product</c>), loaded by
/// <see cref="ConformanceEngine{TFixture}"/>; the expected ids are CEL's, a row on which CEL
/// fails being left out. Each check runs with inline SQL and with bound parameters.
/// </summary>
public abstract class MissingKeysIntegrationTestBase
{
    private readonly IConformanceRowsEngine _engine;

    protected MissingKeysIntegrationTestBase(IConformanceRowsEngine engine) => _engine = engine;

    public static IEnumerable<object[]> Cases() => new[]
    {
        // Row 4's only item has no qty: all() fails there, and its negation too. Row 6 has an
        // item with qty 7 and one without: all() fails there, exists(qty > 5) is true. Row 7 has
        // no items: all() is true and exists() false.
        new object[] { "!product.items.all(i, i.qty < 10)", new long[] { 1 } },
        new object[] { "product.items.all(i, i.qty < 10) && product.price > 1.0", new long[] { 2, 5, 7 } },
        // exists() fails on row 4, so the AND fails there (its price is over 1).
        new object[] { "!(product.items.exists(i, i.qty > 5) && product.price > 1.0)", new long[] { 2, 3, 7 } },
        new object[] { "(product.items.exists(i, i.qty > 5) ? 1 : 0) == 1", new long[] { 1, 5, 6 } },
        // NOT below the top: MySQL compares the any-of with TRUE there (NOT NOT (TRUE IN ...)
        // selected nothing on 8.0 and 8.4).
        new object[] { "!(!product.items.exists(i, i.qty > 5))", new long[] { 1, 5, 6 } },
        new object[] { "!(!product.items.all(i, i.qty < 10))", new long[] { 2, 3, 5, 7 } },
        new object[] { "!(product.price > 1.0 && !product.items.exists(i, i.qty > 5))", new long[] { 1, 3, 5, 6 } },
        // Row 4's brand is JSON null; rows 3 and 5 have none.
        new object[] { "!(product.metadata.brand == \"Acme\" || product.metadata.brand == \"Globex\")", new long[] { 4 } },
        new object[] { "product.metadata.brand == \"Acme\" || product.name == \"Thing\"", new long[] { 1, 3 } },
        new object[] { "!(product.metadata.brand in [])", new long[] { 1, 2, 4 } },
        // Row 3 has no labels and no variants.
        new object[] { "!product.metadata.labels.all(l, l != \"old\")", new long[] { 2 } },
        new object[] { "product.metadata.variants.all(v, v.color != \"red\")", new long[] { 2, 4, 5 } },
        // delta is 3 on row 2 and 5 on row 4, and missing on row 3.
        new object[] { "!(product.metadata.delta in [3, 5])", new long[] { 1, 5 } },
        new object[] { "[].map(x, x + \"a\").filter(y, y != \"b\").exists(z, z == product.name) || product.name == \"Thing\"", new long[] { 3 } },
    };

    protected void AssertSelects(string cel, long[] expected)
    {
        SuiteEnvironment spec = ConformanceSuite.Instance.Environments["product"];
        var ast = ConformanceEnvironments.Build(spec, false).Compile(cel);
        var options = ConformanceEnvironments.Options(spec, ConformanceRunner.Implemented[_engine.Name]);

        string sql = Cel2SqlConverter.Convert(ast, options);
        _engine.QueryIds("SELECT id FROM product WHERE " + sql, null).Order()
            .Should().Equal(expected, "inline SQL: " + sql);

        ConvertResult result = Cel2SqlConverter.ConvertParameterized(ast, options);
        _engine.QueryIds("SELECT id FROM product WHERE " + result.Sql, result.Parameters).Order()
            .Should().Equal(expected, "parameterized SQL: " + result.Sql);
    }
}

public sealed class PostgresMissingKeysIntegrationTest
    : MissingKeysIntegrationTestBase, IClassFixture<ConformanceEngine<PostgresFixture>>
{
    public PostgresMissingKeysIntegrationTest(ConformanceEngine<PostgresFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Selects(string cel, long[] expected) => AssertSelects(cel, expected);
}

public sealed class MySqlMissingKeysIntegrationTest
    : MissingKeysIntegrationTestBase, IClassFixture<ConformanceEngine<MySqlFixture>>
{
    public MySqlMissingKeysIntegrationTest(ConformanceEngine<MySqlFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Selects(string cel, long[] expected) => AssertSelects(cel, expected);
}

public sealed class SqliteMissingKeysIntegrationTest
    : MissingKeysIntegrationTestBase, IClassFixture<ConformanceEngine<SqliteFixture>>
{
    public SqliteMissingKeysIntegrationTest(ConformanceEngine<SqliteFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Selects(string cel, long[] expected) => AssertSelects(cel, expected);
}

public sealed class DuckDbMissingKeysIntegrationTest
    : MissingKeysIntegrationTestBase, IClassFixture<ConformanceEngine<DuckDbFixture>>
{
    public DuckDbMissingKeysIntegrationTest(ConformanceEngine<DuckDbFixture> engine) : base(engine) { }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Selects(string cel, long[] expected) => AssertSelects(cel, expected);
}
