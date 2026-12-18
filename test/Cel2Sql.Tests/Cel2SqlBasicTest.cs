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
        // A whole number keeps its decimal point (conformance SPEC.md, "Double literals"), at
        // every magnitude written without an exponent; the suite's cases have 2.0 to 100000.0.
        ("double_literal_whole_large", "10000000000.0", "10000000000.0"),
        ("double_literal_whole_from_exponent", "1e10", "10000000000.0"),
        ("double_literal_negative_whole", "-3.0", "-3.0"),
        // Otherwise the shortest round-trip form, with .NET's exponent for large and small magnitudes.
        ("double_literal_whole_16_digits", "1e16", "10000000000000000.0"),
        ("double_literal_exponent_large", "1e17", "1E+17"),
        ("double_literal_exponent_fraction", "2.5e17", "2.5E+17"),
        ("double_literal_exponent_small", "1e-5", "1E-05"),
        ("double_literal_shortest", "0.1", "0.1"),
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
