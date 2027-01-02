using AwesomeAssertions;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Comprehension tests for what the conformance suite (conformance/cases/comprehensions.yaml)
/// does not assert: filter() and map() as values on MySQL, where the suite has no MySQL form,
/// and the forms the converter writes for a comprehension over map() or filter() results and
/// for the nesting limit beyond the suite's cases. Mirrors Cel2SqlComprehensionTest.java.
/// all(), exists() and exists_one() on every dialect, and filter() and map() on the others,
/// are asserted by the suite.
/// </summary>
public class Cel2SqlComprehensionTest
{
    public static IEnumerable<object[]> ComprehensionCases()
    {
        // filter: JSON_ARRAYAGG over JSON_TABLE ... AS x, the element is x.value
        yield return Case("filter", "string_list.filter(x, x != \"bad\")", TestDialects.MySql,
            "(SELECT JSON_ARRAYAGG(x.`$value`) FROM JSON_TABLE(string_list, '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS x WHERE NOT (x.`$value` <=> 'bad'))");

        // map_transform: JSON_ARRAYAGG with the transform
        yield return Case("map_transform", "string_list.map(x, x + \"_suffix\")", TestDialects.MySql,
            "(SELECT JSON_ARRAYAGG(CONCAT(x.`$value`, '_suffix')) FROM JSON_TABLE(string_list, '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS x)");

        // all() over the result of filter() on MySQL: the filtered elements are a derived
        // table, because a subquery in the argument of JSON_TABLE does not see the row.
        yield return Case("filter_then_all", "string_list.filter(x, x != \"bad\").all(y, y == \"good\")", TestDialects.MySql,
            "CASE WHEN string_list IS NOT NULL THEN (SELECT COUNT(*) FROM (SELECT x.`$value` AS value FROM JSON_TABLE(string_list, '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS x WHERE NOT (x.`$value` <=> 'bad')) AS y WHERE NOT (y.value <=> 'good')) = 0 END");

        // A derived table over a derived table: map() of filter(), then exists().
        yield return Case("filter_map_exists", "string_list.filter(x, x != \"bad\").map(y, y + \"!\").exists(z, z == \"good!\")", TestDialects.MySql,
            "(SELECT COUNT(*) FROM (SELECT CONCAT(y.value, '!') AS value FROM (SELECT x.`$value` AS value FROM JSON_TABLE(string_list, '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS x WHERE NOT (x.`$value` <=> 'bad')) AS y) AS z WHERE z.value = 'good!') > 0");

        // The iteration variable shadows a column of the same name.
        yield return Case("shadowing", "string_list.exists(name, name == \"a\")", TestDialects.Sqlite,
            "EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(string_list)) AS name WHERE name.\"$value\" = 'a')");
    }

    private static object[] Case(string name, string cel, string dialectName, string sql) =>
        new object[] { name, cel, dialectName, sql };

    [Theory]
    [MemberData(nameof(ComprehensionCases))]
    public void Comprehension(string name, string celExpr, string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName)));
        sql.Should().Be(expectedSql, "{0}: CEL '{1}' [{2}]", name, celExpr, dialectName);
    }

    /// <summary>
    /// A comprehension in the source of another counts at the level where it is written: a
    /// filter() that is the source of the third level is a fourth (SPEC.md, "Limits"), on MySQL,
    /// where it is a derived table, as elsewhere.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.PostgreSql)]
    public void ComprehensionInASourceCountsTowardsTheLimit(string dialectName)
    {
        string three = "string_list.exists(a, string_list.filter(x, x != a).exists(c, c == a))";
        string four = "string_list.exists(a, string_list.exists(b, string_list.filter(x, x != a).exists(c, c == b)))";
        Cel2SqlConverter.Convert(CelTestEnv.Compile(three), o => o.WithDialect(TestDialects.Get(dialectName)))
            .Should().NotBeNullOrEmpty();
        var act = () => Cel2SqlConverter.Convert(CelTestEnv.Compile(four), o => o.WithDialect(TestDialects.Get(dialectName)));
        act.Should().Throw<ConversionException>()
            .Which.UserMessage.Should().Be(ErrorMessages.ComprehensionDepthExceeded);
    }
}
