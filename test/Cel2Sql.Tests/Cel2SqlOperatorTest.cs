using AwesomeAssertions;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Operator tests: arithmetic, modulo and parenthesization. Logical AND/OR and string
/// concatenation are asserted by the conformance suite (conformance/cases/operators.yaml).
/// Mirrors Cel2SqlOperatorTest.java. (M1: PostgreSQL rows; M3 adds the other dialects.)
/// </summary>
public class Cel2SqlOperatorTest
{
    public static IEnumerable<object[]> OperatorCases()
    {
        // Uniform across all five SQL dialects. The cases the conformance suite asserts with the
        // same CEL and SQL (conformance/cases/operators.yaml) are not repeated here.
        var uniform = new (string Name, string Cel, string Sql)[]
        {
            ("parenthesized_and_inside_or", "(age >= 10 && name == \"a\") || name == \"b\"",
                "age >= 10 AND name = 'a' OR name = 'b'"),
            ("subtraction", "10 - 5 == 5", "10 - 5 = 5"),
            ("multiplication", "3 * 4 == 12", "3 * 4 = 12"),
            ("division", "10 / 2 == 5", "10 / 2 = 5"),
        };
        foreach (var (name, cel, sql) in uniform)
            foreach (var dialect in TestDialects.FiveSqlDialects)
                yield return new object[] { name, cel, dialect, sql };

        // Modulo: BigQuery has no % operator, so it writes MOD(). The arguments of MOD() keep the
        // parentheses an infix % would need.
        var moduloByDialect = new (string Dialect, string Cel, string Sql)[]
        {
            (TestDialects.PostgreSql, "5 % 3 == 2", "5 % 3 = 2"),
            (TestDialects.MySql, "5 % 3 == 2", "5 % 3 = 2"),
            (TestDialects.Sqlite, "5 % 3 == 2", "5 % 3 = 2"),
            (TestDialects.DuckDb, "5 % 3 == 2", "5 % 3 = 2"),
            (TestDialects.Spark, "5 % 3 == 2", "5 % 3 = 2"),
            (TestDialects.BigQuery, "(7 + 1) % 3 == 2", "MOD((7 + 1), 3) = 2"),
            (TestDialects.BigQuery, "10 % 4 % 3 == 2", "MOD(MOD(10, 4), 3) = 2"),
            (TestDialects.BigQuery, "1 + 7 % 3 == 2", "1 + MOD(7, 3) = 2"),
        };
        foreach (var (dialect, cel, sql) in moduloByDialect)
            yield return new object[] { "modulo", cel, dialect, sql };
    }

    [Theory]
    [MemberData(nameof(OperatorCases))]
    public void Operator(string name, string celExpr, string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName)));
        sql.Should().Be(expectedSql, "{0}: CEL '{1}' [{2}]", name, celExpr, dialectName);
    }
}
