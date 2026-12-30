using AwesomeAssertions;
using Cel2Sql.Cel;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Membership in the empty list literal, and the boolean comprehensions over it, are the
/// constant that is their value (conformance SPEC.md, "Empty lists"), and a JSON value in a
/// list is <c>MEMBER OF</c> on MySQL (SPEC.md, "A JSON value in a list"): the forms the
/// suite's cases (arrays/in_empty_list, arrays/not_in_empty_list,
/// comprehensions/exists_empty_list, json/json_in_list, json/json_not_in_list) do not reach.
/// OpenSearch's constant conditions are in OpenSearchDialectTest.
/// </summary>
public class Cel2SqlEmptyListTest
{
    public static IEnumerable<object[]> EmptyListCases()
    {
        foreach (string d in TestDialects.Available)
        {
            yield return new object[] { "[].all(x, x == name)", d, "TRUE" };
            yield return new object[] { "[].exists_one(x, x == name)", d, "FALSE" };
            yield return new object[] { "![].all(x, x == name)", d, "NOT TRUE" };
            yield return new object[] { "age > 3 && !(name in [])", d, "age > 3 AND NOT FALSE" };
            yield return new object[] { "name in [] || [].all(x, x == name)", d, "FALSE OR TRUE" };
        }
        // Inside a comprehension's predicate.
        yield return new object[] { "tags.exists(t, t in [])", TestDialects.PostgreSql, "EXISTS (SELECT 1 FROM UNNEST(tags) AS t WHERE FALSE)" };
        yield return new object[] { "tags.all(t, !(t in []))", TestDialects.DuckDb, "CASE WHEN tags IS NOT NULL THEN NOT EXISTS (SELECT 1 FROM UNNEST(tags) AS _t(t) WHERE NOT (NOT FALSE)) END" };
        // As the condition of a conditional.
        yield return new object[] { "(name in [] ? 1 : 2) == 2", TestDialects.PostgreSql, "(CASE FALSE WHEN TRUE THEN 1 WHEN FALSE THEN 2 END) = 2" };
    }

    [Theory]
    [MemberData(nameof(EmptyListCases))]
    public void EmptyListIsAConstant(string cel, string dialectName, string want)
    {
        CelAst ast = CelTestEnv.Compile(cel);
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName))).Should().Be(want);
        ConvertResult bound = Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(TestDialects.Get(dialectName)));
        bound.Sql.Should().NotContain("[]").And.NotContain("ARRAY()").And.NotContain("json_array()");
    }

    [Fact]
    public void TheAstIsNotChanged()
    {
        CelAst ast = CelTestEnv.Compile("name in [] || [].exists(x, x == name)");
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql))).Should().Be("FALSE OR FALSE");
        IReadOnlyList<CelExprNode> args = ast.Expr.Call().Args;
        args[0].Kind.Should().Be(CelExprKind.Call);
        args[1].Kind.Should().Be(CelExprKind.Comprehension);
    }

    [Fact]
    public void ANonEmptyListIsUnchanged()
    {
        CelAst ast = CelTestEnv.Compile("name in [\"a\"] || [\"b\"].exists(x, x == name)");
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)))
            .Should().Be("name = ANY(ARRAY['a']) OR EXISTS (SELECT 1 FROM UNNEST(ARRAY['b']) AS x WHERE x IS NOT DISTINCT FROM name)");
    }

    public static IEnumerable<object[]> JsonValueMembershipCases()
    {
        // MySQL: a JSON value, which is NULL where the document lacks the key, is MEMBER OF the
        // list; a column keeps JSON_OVERLAPS.
        yield return new object[] { "page[\"title\"] in [\"a\", \"b\"]", TestDialects.MySql, "page->>'$.title' MEMBER OF(JSON_ARRAY('a', 'b'))" };
        // A dyn value away from the top is tested for JSON null first.
        yield return new object[] { "!(page.title in [\"a\"])", TestDialects.MySql,
            "NOT (CASE WHEN JSON_TYPE(page->'$.title') = 'NULL' THEN FALSE ELSE page->>'$.title' MEMBER OF(JSON_ARRAY('a')) END)" };
        yield return new object[] { "page.meta.title in [\"a\"]", TestDialects.MySql, "page->>'$.meta.title' MEMBER OF(JSON_ARRAY('a'))" };
        yield return new object[] { "name in [\"a\", \"b\"]", TestDialects.MySql, "JSON_OVERLAPS(JSON_ARRAY(name), JSON_ARRAY('a', 'b'))" };
        // The other dialects' membership is NULL for a NULL element already.
        yield return new object[] { "page.title in [\"a\"]", TestDialects.PostgreSql, "page->>'title' = ANY(ARRAY['a'])" };
        yield return new object[] { "page.title in [\"a\"]", TestDialects.Sqlite, "json_extract(page, '$.title') IN (SELECT value FROM json_each(json_array('a')))" };
    }

    [Theory]
    [MemberData(nameof(JsonValueMembershipCases))]
    public void JsonValueMembership(string cel, string dialectName, string want) =>
        Cel2SqlConverter.Convert(CelTestEnv.Compile(cel), o => o.WithDialect(TestDialects.Get(dialectName)).WithJsonVariables("page"))
            .Should().Be(want);

    [Fact]
    public void JsonValueMembershipIsParameterized()
    {
        ConvertResult r = Cel2SqlConverter.ConvertParameterized(CelTestEnv.Compile("page.title in [\"a\", \"b\"]"),
            o => o.WithDialect(TestDialects.Get(TestDialects.MySql)).WithJsonVariables("page"));
        r.Sql.Should().Be("page->>'$.title' MEMBER OF(JSON_ARRAY(?, ?))");
        r.Parameters.Should().Equal("a", "b");
    }
}
