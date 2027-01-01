using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.33.0 rules under "JSON key chains" (SPEC.md) that the
/// suite's cases do not reach: a chain on a loop element, a chain after a list index, and
/// <c>has()</c> where CEL fails. tree is a dyn JSON variable; product.tree and product.metadata
/// are jsonb columns, product.tree_json and product.attributes json columns.
/// </summary>
public class Cel2SqlConformanceV033FormsTest
{
    private static readonly SuiteEnvironment Default = ConformanceSuite.Instance.Environments["default"];
    private static readonly SuiteEnvironment Product = ConformanceSuite.Instance.Environments["product"];

    private static readonly string[] Dialects =
    {
        TestDialects.PostgreSql, TestDialects.MySql, TestDialects.Sqlite, TestDialects.DuckDb,
        TestDialects.BigQuery, TestDialects.Spark, "OpenSearch",
    };

    private static string Convert(string cel, string dialect)
    {
        SuiteEnvironment env = cel.Contains("product.", StringComparison.Ordinal) ? Product : Default;
        Cel2Sql.Dialects.IDialect d = dialect == "OpenSearch" ? new OpenSearchDialect() : TestDialects.Get(dialect);
        try
        {
            return Cel2SqlConverter.Convert(ConformanceEnvironments.Build(env, false).Compile(cel),
                ConformanceEnvironments.Options(env, d));
        }
        catch (ConversionException e)
        {
            return "ERR " + e.Message;
        }
    }

    /// <summary>An index form and the field form with the same keys, in contexts beyond the suite's cases.</summary>
    private static readonly (string Index, string Field)[] Pairs =
    {
        // a loop element: the null test beside a column, numbers, has() under all(), nested loops
        ("product.items.exists(i, i[\"sku\"][\"code\"] != product.slug)", "product.items.exists(i, i.sku.code != product.slug)"),
        ("product.items.filter(i, i[\"qty\"] > 3).size() == 1", "product.items.filter(i, i.qty > 3).size() == 1"),
        ("product.items.all(i, has(i[\"sku\"].code))", "product.items.all(i, has(i.sku.code))"),
        ("tree.rows.exists(r, r[\"a\"][\"objs\"].exists(o, o[\"k\"] == \"v\"))", "tree.rows.exists(r, r.a.objs.exists(o, o.k == \"v\"))"),
        ("!tree.rows.exists(r, !has(r[\"a\"].b))", "!tree.rows.exists(r, !has(r.a.b))"),
        // after a list index: a second index, has() of one key after it, a schema json column
        ("tree[\"rows\"][0][\"a\"][\"labels\"][1] == \"q\"", "tree.rows[0].a.labels[1] == \"q\""),
        ("has(tree[\"rows\"][0].b)", "has(tree.rows[0].b)"),
        ("!has(tree[\"rows\"][0].b)", "!has(tree.rows[0].b)"),
        ("product.attributes[\"variants\"][0][\"color\"] != \"red\"", "product.attributes.variants[0].color != \"red\""),
        ("size(product.tree_json[\"rows\"][0][\"a\"][\"labels\"]) > 0", "size(product.tree_json.rows[0].a.labels) > 0"),
    };

    [Theory]
    [MemberData(nameof(PairsByDialect))]
    public void AnIndexFormIsTheFieldForm(string dialect, string index, string field)
    {
        Convert(index, dialect).Should().Be(Convert(field, dialect));
    }

    public static IEnumerable<object[]> PairsByDialect()
    {
        foreach (string d in Dialects)
        {
            foreach ((string index, string field) in Pairs)
            {
                yield return new object[] { d, index, field };
            }
        }
    }

    /// <summary>
    /// The forms themselves: a list index followed by more steps is JSON (PostgreSQL
    /// "trailing junk after numeric literal" for <c>-&gt;&gt;0.a</c>); an iteration variable over
    /// strings named as the JSON variable is text; has() is guarded away from the top only.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "tree.rows[0][1].a == \"q\"", "tree->'rows'->0->1->>'a' = 'q'")]
    [InlineData(TestDialects.MySql, "tree.rows[0][1].a == \"q\"", "CASE WHEN JSON_TYPE(tree->'$.rows') = 'ARRAY' AND JSON_TYPE(tree->'$.rows[0]') = 'ARRAY' THEN tree->>'$.rows[0][1].a' END = 'q'")]
    [InlineData(TestDialects.BigQuery, "tree.rows[0].a.labels[1] == \"q\"", "JSON_VALUE(tree, '$.rows[0].a.labels[1]') = 'q'")]
    [InlineData(TestDialects.PostgreSql, "string_list.exists(tree, tree.startsWith(\"a\"))",
        "EXISTS (SELECT 1 FROM UNNEST(string_list) AS tree WHERE tree LIKE 'a%' ESCAPE E'\\\\')")]
    [InlineData(TestDialects.PostgreSql, "has(tree.a.b) || has(tree.c)", "jsonb_extract_path(tree, 'a', 'b') IS NOT NULL OR tree->'c' IS NOT NULL")]
    [InlineData(TestDialects.Sqlite, "!has(tree.rows[0].b)",
        "NOT (CASE WHEN json_type(tree, '$.rows[0]') = 'object' THEN json_type(tree, '$.rows[0].b') IS NOT NULL END)")]
    [InlineData(TestDialects.Spark, "has(tree.rows[0].a.c.d)",
        "CASE WHEN get_json_object(tree, '$.rows[0].a.c') IS NOT NULL THEN map_contains_key(from_json(get_json_object(tree, '$.rows[0]'), 'STRUCT<`a`: STRUCT<`c`: MAP<STRING, STRING>>>').`a`.`c`, 'd') END")]
    [InlineData(TestDialects.Spark, "has(tree.rows[0].b)", "ERR Unsupported dialect feature")]
    [InlineData(TestDialects.MySql, "!has(tree.rows[0].b)",
        "NOT (CASE WHEN JSON_TYPE(tree->'$.rows') = 'ARRAY' AND JSON_TYPE(tree->'$.rows[0]') = 'OBJECT' THEN JSON_CONTAINS_PATH(tree, 'one', '$.rows[0].b') END)")]
    [InlineData(TestDialects.MySql, "tree.rows[0].a.labels[1] == \"q\"",
        "CASE WHEN JSON_TYPE(tree->'$.rows') = 'ARRAY' AND JSON_TYPE(tree->'$.rows[0].a.labels') = 'ARRAY' THEN tree->>'$.rows[0].a.labels[1]' END = 'q'")]
    [InlineData(TestDialects.MySql, "tree.rows[0] == \"q\"", "CASE WHEN JSON_TYPE(tree->'$.rows') = 'ARRAY' THEN tree->>'$.rows[0]' END = 'q'")]
    [InlineData(TestDialects.PostgreSql, "has(tree.rows[0].a.b) || has(tree.c)",
        "tree->'rows'->0->'a'->'b' IS NOT NULL OR tree->'c' IS NOT NULL")]
    [InlineData("OpenSearch", "tree.rows[0].a == \"q\"", "ERR Unsupported dialect feature")]
    public void TheFormIs(string dialect, string cel, string expected)
    {
        Convert(cel, dialect).Should().Be(expected);
    }

    /// <summary>
    /// A chain of 10,000 keys after a list index fails with the depth error in linear time: each
    /// step, the index too, is one level, and the depth is checked as each is reached.
    /// </summary>
    [Fact]
    public void TenThousandKeysAfterAnIndexFailWithTheDepthErrorQuickly()
    {
        CelAst compiled = ConformanceEnvironments.Build(Default, false).Compile("tree.rows[0].a == \"x\"");
        var root = ((Google.Api.Expr.V1Alpha1.Expr)compiled.Expr.Key).Clone();
        var step = root.CallExpr.Args[0];
        var chain = step.SelectExpr.Operand;
        long id = 1_000_000;
        for (int k = 0; k < 10_000; k++)
        {
            var next = step.Clone();
            next.Id = id++;
            next.SelectExpr.Operand = chain;
            chain = next;
        }
        root.CallExpr.Args[0] = chain;
        CelAst ast = compiled.WithExpr(new CelExprNode(root));
        Action<ConvertOptions> options = ConformanceEnvironments.Options(Default, TestDialects.Get(TestDialects.PostgreSql));
        string? details = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var thread = new Thread(() =>
        {
            try { Cel2SqlConverter.Convert(ast, options); }
            catch (ConversionException e) { details = e.InternalDetails; }
        }, 256 * 1024 * 1024);
        thread.Start();
        thread.Join();
        sw.Stop();
        details.Should().Contain("maximum recursion depth 100 exceeded");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }
}
