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
        // Double literals (conformance SPEC.md, "Double literals"): the shortest round-trip
        // digits, with a point for zero and for 1e-4 <= |x| < 1e15 (a whole number keeps its
        // ".0"), and otherwise d[.ddd]e[-]X with a lower-case e, no plus and no leading zeros,
        // however the CEL source spells the number. The edges of both ranges are here.
        ("double_literal_whole_large", "10000000000.0", "10000000000.0"),
        ("double_literal_whole_from_exponent", "1e10", "10000000000.0"),
        ("double_literal_negative_whole", "-3.0", "-3.0"),
        ("double_literal_shortest", "0.1", "0.1"),
        ("double_literal_fraction_15_digits", "123456789012345.6", "123456789012345.6"),
        ("double_literal_below_1e15", "999999999999999.0", "999999999999999.0"),
        ("double_literal_below_1e15_fraction", "999999999999999.9", "999999999999999.9"),
        ("double_literal_1e15", "1e15", "1e15"),
        ("double_literal_1e15_positional", "1000000000000000.0", "1e15"),
        ("double_literal_exponent_16_digits", "1e16", "1e16"),
        ("double_literal_exponent_large", "1e17", "1e17"),
        ("double_literal_exponent_fraction", "2.5e17", "2.5e17"),
        ("double_literal_exponent_upper_case_plus", "1E+100", "1e100"),
        ("double_literal_exponent_negative", "-2.5e17", "-2.5e17"),
        ("double_literal_1e_minus_4", "0.0001", "0.0001"),
        ("double_literal_1e_minus_4_from_exponent", "1e-4", "0.0001"),
        ("double_literal_above_1e_minus_4", "0.00012345", "0.00012345"),
        ("double_literal_below_1e_minus_4", "9.999e-5", "9.999e-5"),
        ("double_literal_exponent_small", "1e-5", "1e-5"),
        ("double_literal_exponent_small_fraction", "0.00000015", "1.5e-7"),
        ("double_literal_zero", "0.0", "0.0"),
        ("double_literal_negative_zero", "-0.0", "-0.0"),
        ("double_literal_min_subnormal", "5e-324", "5e-324"),
        ("double_literal_max", "1.7976931348623157e308", "1.7976931348623157e308"),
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
