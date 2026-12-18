using AwesomeAssertions;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Basic conversion tests covering equality, comparison, null handling, boolean
/// logic, negation, and ternary expressions. Mirrors Cel2SqlBasicTest.java.
/// These cases produce identical SQL across all dialects.
/// </summary>
public class Cel2SqlBasicTest
{
    // (name, celExpr, expectedSql) — same expected SQL for every dialect. The cases the
    // conformance suite asserts with the same CEL and SQL (conformance/cases) are not repeated.
    private static readonly (string Name, string Cel, string Sql)[] Cases =
    {
        ("less_equal", "age <= 20", "age <= 20"),
        ("greater_than", "age > 20", "age > 20"),
        ("is_not_null", "null_var != null", "null_var IS NOT NULL"),
        ("is_true", "adult == true", "adult IS TRUE"),
        ("is_false", "adult == false", "adult IS FALSE"),
        ("is_not_false", "adult != false", "adult IS NOT FALSE"),
        ("negative_var", "-age", "-age"),
        ("field_select", "page.title == \"test\"", "page.title = 'test'"),
        ("string_literal", "\"hello\"", "'hello'"),
        ("int_literal", "42", "42"),
        ("double_literal", "3.14", "3.14"),
        ("bool_true", "true", "TRUE"),
        ("bool_false", "false", "FALSE"),
    };

    public static IEnumerable<object[]> BasicCases()
    {
        foreach (var (name, cel, sql) in Cases)
            foreach (var dialect in TestDialects.FiveSqlDialects)
                yield return new object[] { name, cel, dialect, sql };
    }

    [Theory]
    [MemberData(nameof(BasicCases))]
    public void Basic(string name, string celExpr, string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName)));
        sql.Should().Be(expectedSql, "{0}: CEL '{1}' [{2}]", name, celExpr, dialectName);
    }
}
