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
            // The CEL parser balances a chain of && or || ((a && b) && (c && d)); AND and OR
            // are associative, so neither side of one is put in parentheses under the same
            // operator. Under the other operator, or on the right of -, it still is.
            ("and_chain_of_four", "age > 1 && age > 2 && age > 3 && age > 4",
                "age > 1 AND age > 2 AND age > 3 AND age > 4"),
            ("or_chain_of_five", "age == 1 || age == 2 || age == 3 || age == 4 || age == 5",
                "age = 1 OR age = 2 OR age = 3 OR age = 4 OR age = 5"),
            ("explicit_right_and", "age > 1 && (age > 2 && age > 3)",
                "age > 1 AND age > 2 AND age > 3"),
            ("or_under_and_on_the_right", "age > 1 && (age == 2 || age == 3)",
                "age > 1 AND (age = 2 OR age = 3)"),
            ("ors_under_and", "(age == 1 || age == 2) && (age == 3 || age == 4)",
                "(age = 1 OR age = 2) AND (age = 3 OR age = 4)"),
            ("subtraction_on_the_right", "10 - (5 - 2) == 7", "10 - (5 - 2) = 7"),
            ("subtraction", "10 - 5 == 5", "10 - 5 = 5"),
            ("multiplication", "3 * 4 == 12", "3 * 4 = 12"),
        };
        foreach (var (name, cel, sql) in uniform)
            foreach (var dialect in TestDialects.FiveSqlDialects)
                yield return new object[] { name, cel, dialect, sql };

        // Integer division truncates toward zero (conformance SPEC.md, "Integer division").
        var divisionByDialect = new (string Dialect, string Sql)[]
        {
            (TestDialects.PostgreSql, "10 / 2 = 5"),
            (TestDialects.MySql, "10 DIV 2 = 5"),
            (TestDialects.Sqlite, "10 / 2 = 5"),
            (TestDialects.DuckDb, "10 // 2 = 5"),
            (TestDialects.BigQuery, "DIV(10, 2) = 5"),
            (TestDialects.Spark, "10 div 2 = 5"),
        };
        foreach (var (dialect, sql) in divisionByDialect)
            yield return new object[] { "division", "10 / 2 == 5", dialect, sql };

        // Modulo: MOD() on every dialect but OpenSearch (conformance SPEC.md, "Integer
        // division"). The arguments of MOD() are whole expressions, without parentheses.
        var moduloByDialect = new (string Dialect, string Cel, string Sql)[]
        {
            (TestDialects.PostgreSql, "5 % 3 == 2", "MOD(5, 3) = 2"),
            (TestDialects.MySql, "5 % 3 == 2", "MOD(5, 3) = 2"),
            (TestDialects.Sqlite, "5 % 3 == 2", "MOD(5, 3) = 2"),
            (TestDialects.DuckDb, "5 % 3 == 2", "MOD(5, 3) = 2"),
            (TestDialects.Spark, "5 % 3 == 2", "MOD(5, 3) = 2"),
            (TestDialects.BigQuery, "5 % 3 == 2", "MOD(5, 3) = 2"),
            (TestDialects.PostgreSql, "(7 + 1) % 3 == 2", "MOD(7 + 1, 3) = 2"),
            (TestDialects.BigQuery, "(7 + 1) % 3 == 2", "MOD(7 + 1, 3) = 2"),
            (TestDialects.MySql, "10 % 4 % 3 == 2", "MOD(MOD(10, 4), 3) = 2"),
            (TestDialects.BigQuery, "10 % 4 % 3 == 2", "MOD(MOD(10, 4), 3) = 2"),
            (TestDialects.DuckDb, "1 + 7 % 3 == 2", "1 + MOD(7, 3) = 2"),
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
