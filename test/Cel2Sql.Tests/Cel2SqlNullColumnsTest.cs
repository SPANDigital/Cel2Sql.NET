using AwesomeAssertions;
using Cel2Sql.Cel;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// NULL columns, NULL list columns and comparisons with true and false (conformance SPEC.md,
/// "NULL columns", "NULL list columns", "Comparisons with true and false"), in the forms the
/// suite's cases do not reach: two columns compared, a column in a list literal as a
/// conditional's condition, membership in and comprehensions over a list column per dialect,
/// the length of a list column in arithmetic, and a boolean expression compared with a literal
/// under a negation. The OpenSearch forms are in OpenSearchDialectTest.
/// </summary>
public class Cel2SqlNullColumnsTest
{
    public static IEnumerable<object[]> Cases()
    {
        // == and != of two columns are null-safe wherever they are (suite v0.27.0 for == at the top).
        yield return new object[] { "name != email", TestDialects.PostgreSql, "name IS DISTINCT FROM email" };
        yield return new object[] { "name != email", TestDialects.Sqlite, "name IS NOT email" };
        yield return new object[] { "name != email", TestDialects.Spark, "NOT (name <=> email)" };
        yield return new object[] { "name == email", TestDialects.PostgreSql, "name IS NOT DISTINCT FROM email" };
        yield return new object[] { "name == email", TestDialects.MySql, "name <=> email" };
        yield return new object[] { "name == email", TestDialects.Sqlite, "name IS email" };
        // A column against a literal keeps = at the top.
        yield return new object[] { "name == \"a\"", TestDialects.PostgreSql, "name = 'a'" };
        yield return new object[] { "!(age == 20)", TestDialects.MySql, "NOT (age <=> 20)" };
        // A column in a list literal, as the condition of a conditional; MySQL's JSON_OVERLAPS
        // is false for a NULL column already.
        yield return new object[] { "(name in [\"a\", \"b\"] ? 1 : 0) == 1", TestDialects.PostgreSql,
            "(CASE CASE WHEN name IS NULL THEN FALSE ELSE name = ANY(ARRAY['a', 'b']) END WHEN TRUE THEN 1 WHEN FALSE THEN 0 END) = 1" };
        yield return new object[] { "(name in [\"a\", \"b\"] ? 1 : 0) == 1", TestDialects.MySql,
            "(CASE JSON_OVERLAPS(JSON_ARRAY(name), JSON_ARRAY('a', 'b')) WHEN TRUE THEN 1 WHEN FALSE THEN 0 END) = 1" };
        // Membership in a list column away from the top: guarded only where it is not NULL for a
        // NULL list already, and never on BigQuery, which stores no NULL array.
        yield return new object[] { "!(\"a\" in tags)", TestDialects.PostgreSql, "NOT ('a' = ANY(tags))" };
        yield return new object[] { "!(\"a\" in tags)", TestDialects.DuckDb, "NOT (CASE WHEN tags IS NOT NULL THEN 'a' = ANY(tags) END)" };
        yield return new object[] { "!(\"a\" in tags)", TestDialects.BigQuery, "NOT ('a' IN UNNEST(tags))" };
        yield return new object[] { "!(\"a\" in tags)", TestDialects.Spark, "NOT (array_contains(tags, 'a'))" };
        // exists() over a list column: guarded away from the top, never on BigQuery.
        yield return new object[] { "tags.exists(t, t == \"a\") || age > 3", TestDialects.PostgreSql,
            "EXISTS (SELECT 1 FROM UNNEST(tags) AS t WHERE t = 'a') OR age > 3" };
        yield return new object[] { "!tags.exists(t, t == \"a\")", TestDialects.BigQuery,
            "NOT EXISTS (SELECT 1 FROM UNNEST(tags) AS t WHERE t = 'a')" };
        // all() over a list column is guarded at the top too, and its element compared null-safe.
        yield return new object[] { "tags.all(t, t != \"a\")", TestDialects.MySql,
            "CASE WHEN tags IS NOT NULL THEN (SELECT COUNT(*) FROM JSON_TABLE(tags, '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS t WHERE NOT (NOT (t.`$value` <=> 'a'))) = 0 END" };
        // The length of a list column takes no COALESCE.
        yield return new object[] { "size(tags) + size(scores) > 1", TestDialects.MySql, "JSON_LENGTH(tags) + JSON_LENGTH(scores) > 1" };
        yield return new object[] { "size(tags) + size(scores) > 1", TestDialects.Sqlite, "json_array_length(tags) + json_array_length(scores) > 1" };
        // A boolean expression compared with a literal: != everywhere, == away from the top.
        yield return new object[] { "(adult && active) != true", TestDialects.PostgreSql, "(adult AND active) != TRUE" };
        yield return new object[] { "(age > 3) == false", TestDialects.PostgreSql, "age > 3 IS FALSE" };
        yield return new object[] { "!((age > 3) == false)", TestDialects.PostgreSql, "NOT ((age > 3) = FALSE)" };
        yield return new object[] { "adult != true", TestDialects.PostgreSql, "adult IS NOT TRUE" };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Converts(string cel, string dialectName, string want)
    {
        CelAst ast = CelTestEnv.Compile(cel);
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName))).Should().Be(want);
    }

    /// <summary>A literal compared with a column is bound, as any literal is.</summary>
    [Fact]
    public void BindsTheLiteral()
    {
        ConvertResult result = Cel2SqlConverter.ConvertParameterized(
            CelTestEnv.Compile("age != 20"), o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)));
        result.Sql.Should().Be("age IS DISTINCT FROM $1");
        result.Parameters.Should().Equal(20L);
    }
}
