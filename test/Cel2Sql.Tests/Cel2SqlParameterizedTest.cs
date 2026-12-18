using AwesomeAssertions;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Parameterized query tests: literals extracted into positional parameters while booleans
/// and nulls stay inlined. Mirrors Cel2SqlParameterizedTest.java.
/// (M1: PostgreSQL placeholder style $N; M3 adds ?, @pN dialects.)
/// </summary>
public class Cel2SqlParameterizedTest
{
    public static IEnumerable<object[]> ParameterizedCases()
    {
        // A string, two strings, an int, and active == true inlined are asserted, SQL and values,
        // by the conformance suite (conformance/cases/parameterized.yaml). The rows below still
        // check that an int is bound as a long (mixed_params_and_inlined).

        // double_equality
        yield return Case("double_equality", "height == 1.75", TestDialects.PostgreSql, "height = $1", new object?[] { 1.75 });
        yield return Case("double_equality", "height == 1.75", TestDialects.MySql, "height = ?", new object?[] { 1.75 });
        yield return Case("double_equality", "height == 1.75", TestDialects.Sqlite, "height = ?", new object?[] { 1.75 });
        yield return Case("double_equality", "height == 1.75", TestDialects.DuckDb, "height = $1", new object?[] { 1.75 });
        yield return Case("double_equality", "height == 1.75", TestDialects.BigQuery, "height = @p1", new object?[] { 1.75 });

        // boolean_inline_false: booleans are never parameterized
        yield return Case("boolean_inline_false", "active == false", TestDialects.PostgreSql, "active IS FALSE", Array.Empty<object?>());
        yield return Case("boolean_inline_false", "active == false", TestDialects.MySql, "active IS FALSE", Array.Empty<object?>());
        yield return Case("boolean_inline_false", "active == false", TestDialects.Sqlite, "active IS FALSE", Array.Empty<object?>());
        yield return Case("boolean_inline_false", "active == false", TestDialects.DuckDb, "active IS FALSE", Array.Empty<object?>());
        yield return Case("boolean_inline_false", "active == false", TestDialects.BigQuery, "active IS FALSE", Array.Empty<object?>());

        // null_inline: nulls are never parameterized
        yield return Case("null_inline", "null_var == null", TestDialects.PostgreSql, "null_var IS NULL", Array.Empty<object?>());
        yield return Case("null_inline", "null_var == null", TestDialects.MySql, "null_var IS NULL", Array.Empty<object?>());
        yield return Case("null_inline", "null_var == null", TestDialects.Sqlite, "null_var IS NULL", Array.Empty<object?>());
        yield return Case("null_inline", "null_var == null", TestDialects.DuckDb, "null_var IS NULL", Array.Empty<object?>());
        yield return Case("null_inline", "null_var == null", TestDialects.BigQuery, "null_var IS NULL", Array.Empty<object?>());

        // mixed_params_and_inlined
        yield return Case("mixed_params_and_inlined", "name == \"Alice\" && active == true && age > 21", TestDialects.PostgreSql, "name = $1 AND active IS TRUE AND age > $2", new object?[] { "Alice", 21L });
        yield return Case("mixed_params_and_inlined", "name == \"Alice\" && active == true && age > 21", TestDialects.MySql, "name = ? AND active IS TRUE AND age > ?", new object?[] { "Alice", 21L });
        yield return Case("mixed_params_and_inlined", "name == \"Alice\" && active == true && age > 21", TestDialects.Sqlite, "name = ? AND active IS TRUE AND age > ?", new object?[] { "Alice", 21L });
        yield return Case("mixed_params_and_inlined", "name == \"Alice\" && active == true && age > 21", TestDialects.DuckDb, "name = $1 AND active IS TRUE AND age > $2", new object?[] { "Alice", 21L });
        yield return Case("mixed_params_and_inlined", "name == \"Alice\" && active == true && age > 21", TestDialects.BigQuery, "name = @p1 AND active IS TRUE AND age > @p2", new object?[] { "Alice", 21L });
    }

    private static object[] Case(string name, string cel, string dialectName, string sql, object?[] parameters) =>
        new object[] { name, cel, dialectName, sql, parameters };

    [Theory]
    [MemberData(nameof(ParameterizedCases))]
    public void Parameterized(string name, string celExpr, string dialectName, string expectedSql, object?[] expectedParams)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var result = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(TestDialects.Get(dialectName)));
        result.Sql.Should().Be(expectedSql, "SQL for {0} [{1}]", name, dialectName);
        result.Parameters.Should().Equal(expectedParams, "Parameters for {0} [{1}]", name, dialectName);
    }
}
