using AwesomeAssertions;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Comprehension tests covering all(), exists(), exists_one(), filter(), and map()
/// macros on lists on MySQL and SQLite. Mirrors Cel2SqlComprehensionTest.java. The same
/// macros on PostgreSQL, DuckDB and BigQuery are asserted by the conformance suite
/// (conformance/cases/comprehensions.yaml), which expects a different SQL shape on MySQL and
/// SQLite (gaps.yaml).
/// </summary>
public class Cel2SqlComprehensionTest
{
    public static IEnumerable<object[]> ComprehensionCases()
    {
        // all: NOT EXISTS with UNNEST/json_each
        yield return Case("all", "string_list.all(x, x != \"bad\")", TestDialects.MySql,
            "(SELECT COUNT(*) FROM (SELECT value AS x FROM JSON_TABLE(string_list, '$[*]' COLUMNS(value TEXT PATH '$')) AS jt) AS _t WHERE NOT (x != 'bad')) = 0");
        yield return Case("all", "string_list.all(x, x != \"bad\")", TestDialects.Sqlite,
            "NOT EXISTS (SELECT 1 FROM (SELECT value AS x FROM json_each(string_list)) AS _t WHERE NOT (x != 'bad'))");

        // exists: EXISTS with UNNEST/json_each
        yield return Case("exists", "string_list.exists(x, x == \"good\")", TestDialects.MySql,
            "(SELECT COUNT(*) FROM (SELECT value AS x FROM JSON_TABLE(string_list, '$[*]' COLUMNS(value TEXT PATH '$')) AS jt) AS _t WHERE x = 'good') > 0");
        yield return Case("exists", "string_list.exists(x, x == \"good\")", TestDialects.Sqlite,
            "EXISTS (SELECT 1 FROM (SELECT value AS x FROM json_each(string_list)) AS _t WHERE x = 'good')");

        // exists_one: COUNT subquery
        yield return Case("exists_one", "string_list.exists_one(x, x == \"unique\")", TestDialects.MySql,
            "(SELECT COUNT(*) FROM (SELECT value AS x FROM JSON_TABLE(string_list, '$[*]' COLUMNS(value TEXT PATH '$')) AS jt) AS _t WHERE x = 'unique') = 1");
        yield return Case("exists_one", "string_list.exists_one(x, x == \"unique\")", TestDialects.Sqlite,
            "(SELECT COUNT(*) FROM (SELECT value AS x FROM json_each(string_list)) AS _t WHERE x = 'unique') = 1");

        // filter: ARRAY subquery / json_group_array
        yield return Case("filter", "string_list.filter(x, x != \"bad\")", TestDialects.MySql,
            "(SELECT JSON_ARRAYAGG(x) FROM (SELECT value AS x FROM JSON_TABLE(string_list, '$[*]' COLUMNS(value TEXT PATH '$')) AS jt) AS _t WHERE x != 'bad')");
        yield return Case("filter", "string_list.filter(x, x != \"bad\")", TestDialects.Sqlite,
            "(SELECT json_group_array(x) FROM (SELECT value AS x FROM json_each(string_list)) AS _t WHERE x != 'bad')");

        // map_transform: ARRAY subquery with transform / json_group_array
        yield return Case("map_transform", "string_list.map(x, x + \"_suffix\")", TestDialects.MySql,
            "(SELECT JSON_ARRAYAGG(CONCAT(x, '_suffix')) FROM (SELECT value AS x FROM JSON_TABLE(string_list, '$[*]' COLUMNS(value TEXT PATH '$')) AS jt) AS _t)");
        yield return Case("map_transform", "string_list.map(x, x + \"_suffix\")", TestDialects.Sqlite,
            "(SELECT json_group_array(x || '_suffix') FROM (SELECT value AS x FROM json_each(string_list)) AS _t)");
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
}
