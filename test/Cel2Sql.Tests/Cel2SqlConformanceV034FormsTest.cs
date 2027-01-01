using System.Text;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Dialects;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Errors;
using Google.Api.Expr.V1Alpha1;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.34.0 rules that the suite's cases do not reach: membership
/// in a <c>dyn</c> JSON value and in a map held in JSON, the guard of a trailing list index,
/// literal indexes that are a uint, a double or read nothing, and computed indexes into a JSON
/// list; with the limits, the classification by type and syntax tree alone, and the public
/// dialect helpers. tree is a dyn JSON variable, page a map held in JSON; product.tree is a jsonb
/// column and product.tree_json a json column.
/// </summary>
public class Cel2SqlConformanceV034FormsTest
{
    private static readonly SuiteEnvironment Default = ConformanceSuite.Instance.Environments["default"];
    private static readonly SuiteEnvironment Product = ConformanceSuite.Instance.Environments["product"];

    private static readonly string[] AllDialects =
    {
        TestDialects.PostgreSql, TestDialects.MySql, TestDialects.Sqlite, TestDialects.DuckDb,
        TestDialects.BigQuery, TestDialects.Spark, "OpenSearch",
    };

    private static IDialect DialectOf(string dialect) =>
        dialect == "OpenSearch" ? new OpenSearchDialect() : TestDialects.Get(dialect);

    private static string Convert(string cel, string dialect, bool parameterized = false)
    {
        SuiteEnvironment env = cel.Contains("product.", StringComparison.Ordinal) ? Product : Default;
        try
        {
            CelAst ast = ConformanceEnvironments.Build(env, false).Compile(cel);
            Action<ConvertOptions> options = ConformanceEnvironments.Options(env, DialectOf(dialect));
            return parameterized
                ? Cel2SqlConverter.ConvertParameterized(ast, options).Sql
                : Cel2SqlConverter.Convert(ast, options);
        }
        catch (ConversionException e)
        {
            return "ERR " + e.Message;
        }
    }

    private const string Age = "CASE WHEN age BETWEEN 0 AND 2147483647 THEN age END";
    private const string PgAge = "CASE WHEN age BETWEEN 0 AND 2147483647 THEN CAST(age AS INTEGER) END";

    // --- Forms --------------------------------------------------------------------------------

    [Theory]
    // Membership in a map held in JSON is the object branch alone.
    [InlineData(TestDialects.PostgreSql, "\"title\" in page", "CASE WHEN jsonb_typeof(page) = 'object' THEN page->'title' IS NOT NULL END")]
    [InlineData(TestDialects.MySql, "\"title\" in page", "CASE WHEN JSON_TYPE(page) = 'OBJECT' THEN 'title' MEMBER OF(JSON_KEYS(page)) END")]
    [InlineData(TestDialects.Sqlite, "\"title\" in page", "CASE WHEN json_type(page) = 'object' THEN EXISTS (SELECT 1 FROM json_each(page) WHERE key = 'title') END")]
    [InlineData(TestDialects.DuckDb, "\"title\" in page", "CASE WHEN json_type(page) = 'OBJECT' THEN list_contains(json_keys(page), 'title') END")]
    [InlineData(TestDialects.BigQuery, "\"title\" in page", "CASE WHEN JSON_TYPE(page) = 'object' THEN page['title'] IS NOT NULL END")]
    [InlineData(TestDialects.Spark, "\"title\" in page", "map_contains_key(from_json(page, 'MAP<STRING, STRING>'), 'title')")]
    // A dyn variable itself.
    [InlineData(TestDialects.PostgreSql, "\"a\" in tree",
        "CASE jsonb_typeof(tree) WHEN 'array' THEN 'a' = ANY(ARRAY(SELECT jsonb_array_elements_text(tree))) WHEN 'object' THEN tree->'a' IS NOT NULL END")]
    [InlineData(TestDialects.Spark, "\"a\" in tree",
        "CASE WHEN from_json(tree, 'ARRAY<STRING>') IS NOT NULL THEN array_contains(from_json(tree, 'ARRAY<STRING>'), 'a') ELSE map_contains_key(from_json(tree, 'MAP<STRING, STRING>'), 'a') END")]
    // Away from the top the list branch is COALESCE(..., FALSE) where the dialect's is NULL for a null element.
    [InlineData(TestDialects.PostgreSql, "!(\"it's\" in tree.labels)",
        "NOT (CASE jsonb_typeof(tree->'labels') WHEN 'array' THEN COALESCE('it''s' = ANY(ARRAY(SELECT jsonb_array_elements_text(tree->'labels'))), FALSE) WHEN 'object' THEN tree->'labels'->'it''s' IS NOT NULL END)")]
    [InlineData(TestDialects.BigQuery, "!(\"it's\" in tree.labels)",
        "NOT (CASE JSON_TYPE(JSON_QUERY(tree, '$.labels')) WHEN 'array' THEN COALESCE('it\\'s' IN UNNEST(JSON_VALUE_ARRAY(JSON_QUERY(tree, '$.labels'))), FALSE) WHEN 'object' THEN JSON_QUERY(tree, '$.labels')['it\\'s'] IS NOT NULL END)")]
    [InlineData(TestDialects.MySql, "!(\"it's\" in tree.labels)",
        "NOT (CASE JSON_TYPE(tree->'$.labels') WHEN 'ARRAY' THEN JSON_OVERLAPS(JSON_ARRAY('it''s'), tree->'$.labels') WHEN 'OBJECT' THEN 'it''s' MEMBER OF(JSON_KEYS(tree->'$.labels')) END)")]
    // A loop element's key.
    [InlineData(TestDialects.PostgreSql, "tree.rows.exists(r, \"q\" in r.a)",
        "EXISTS (SELECT 1 FROM jsonb_array_elements(tree->'rows') AS r WHERE CASE jsonb_typeof(r->'a') WHEN 'array' THEN 'q' = ANY(ARRAY(SELECT jsonb_array_elements_text(r->'a'))) WHEN 'object' THEN r->'a'->'q' IS NOT NULL END)")]
    // The trailing index guard: jsonb only, each list indexed by a last step or before another index.
    [InlineData(TestDialects.PostgreSql, "product.tree.labels[0] == \"x\"",
        "CASE WHEN jsonb_typeof(product.tree->'labels') = 'array' THEN product.tree->'labels'->>0 END = 'x'")]
    [InlineData(TestDialects.PostgreSql, "product.tree_json.labels[0] == \"x\"", "product.tree_json->'labels'->>0 = 'x'")]
    [InlineData(TestDialects.MySql, "product.tree_json.labels[0] == \"x\"",
        "CASE WHEN JSON_TYPE(product.tree_json->'$.labels') = 'ARRAY' THEN product.tree_json->>'$.labels[0]' END = 'x'")]
    [InlineData(TestDialects.PostgreSql, "tree.rows[0].a == \"x\"", "tree->'rows'->0->>'a' = 'x'")]
    [InlineData(TestDialects.PostgreSql, "\"a\" in tree.rows[0]",
        "CASE jsonb_typeof(CASE WHEN jsonb_typeof(tree->'rows') = 'array' THEN tree->'rows'->0 END) WHEN 'array' THEN 'a' = ANY(ARRAY(SELECT jsonb_array_elements_text(CASE WHEN jsonb_typeof(tree->'rows') = 'array' THEN tree->'rows'->0 END))) WHEN 'object' THEN CASE WHEN jsonb_typeof(tree->'rows') = 'array' THEN tree->'rows'->0 END->'a' IS NOT NULL END")]
    // A literal uint or whole double is the int it is; 2^31 - 1 is the last index.
    [InlineData(TestDialects.PostgreSql, "tree.labels[1u] == \"x\"", "CASE WHEN jsonb_typeof(tree->'labels') = 'array' THEN tree->'labels'->>1 END = 'x'")]
    [InlineData(TestDialects.Sqlite, "tree.labels[1.0] == \"x\"", "json_extract(tree, '$.labels[1]') = 'x'")]
    [InlineData(TestDialects.Sqlite, "tree.labels[-0.0] == \"x\"", "json_extract(tree, '$.labels[0]') = 'x'")]
    [InlineData(TestDialects.Sqlite, "tree.labels[2147483647] == \"x\"", "json_extract(tree, '$.labels[2147483647]') = 'x'")]
    [InlineData(TestDialects.Sqlite, "tree.labels[2147483647.0] == \"x\"", "json_extract(tree, '$.labels[2147483647]') = 'x'")]
    // Past 2^31 - 1, negative or a fraction: the read is NULL, its forms kept.
    [InlineData(TestDialects.Sqlite, "tree.labels[2147483648] == \"x\"", "NULL = 'x'")]
    [InlineData(TestDialects.Sqlite, "tree.labels[2147483648u] == \"x\"", "NULL = 'x'")]
    [InlineData(TestDialects.Sqlite, "tree.labels[18446744073709551615u] == \"x\"", "NULL = 'x'")]
    [InlineData(TestDialects.Sqlite, "tree.labels[1e19] == \"x\"", "NULL = 'x'")]
    [InlineData(TestDialects.Sqlite, "tree.labels[0.5] == \"x\"", "NULL = 'x'")]
    [InlineData(TestDialects.DuckDb, "tree.labels[-1] != \"x\"", "CASE WHEN json_type(NULL) = 'NULL' THEN TRUE ELSE NULL != 'x' END")]
    [InlineData(TestDialects.PostgreSql, "size(tree.grid[-1]) == 2", "jsonb_array_length(NULL) = 2")]
    [InlineData(TestDialects.MySql, "size(tree.grid[-1]) == 2", "JSON_LENGTH(NULL) = 2")]
    // A computed index: an int, the last step, one before a key, two in a row.
    [InlineData(TestDialects.PostgreSql, "size(tree.grid[age]) == 2",
        "jsonb_array_length(CASE WHEN jsonb_typeof(tree->'grid') = 'array' THEN tree->'grid'->(" + PgAge + ") END) = 2")]
    [InlineData(TestDialects.MySql, "size(tree.grid[age]) == 2",
        "JSON_LENGTH(CASE WHEN JSON_TYPE(tree->'$.grid') = 'ARRAY' THEN JSON_EXTRACT(tree, CONCAT('$.grid[', " + Age + ", ']')) END) = 2")]
    [InlineData(TestDialects.BigQuery, "tree.rows[age].n > 1",
        "CAST(JSON_VALUE(JSON_QUERY_ARRAY(tree, '$.rows')[SAFE_OFFSET(" + Age + ")], '$.n') AS FLOAT64) > 1")]
    [InlineData(TestDialects.BigQuery, "tree.grid[age][age] == \"x\"",
        "JSON_VALUE(JSON_QUERY_ARRAY(JSON_QUERY_ARRAY(tree, '$.grid')[SAFE_OFFSET(" + Age + ")])[SAFE_OFFSET(" + Age + ")]) = 'x'")]
    [InlineData(TestDialects.Sqlite, "tree.grid[age][age] == \"x\"",
        "json_extract(tree, '$.grid[' || (" + Age + ") || '][' || (" + Age + ") || ']') = 'x'")]
    [InlineData(TestDialects.Spark, "has(tree.rows[age].a.b)",
        "CASE WHEN get_json_object(tree, concat('$.rows[', " + Age + ", '].a')) IS NOT NULL THEN map_contains_key(from_json(get_json_object(tree, concat('$.rows[', " + Age + ", ']')), 'STRUCT<`a`: MAP<STRING, STRING>>').`a`, 'b') END")]
    [InlineData(TestDialects.DuckDb, "has(tree.rows[age].a.b)",
        "json_exists(tree, '$.rows[' || (" + Age + ") || '].a.b')")]
    // A computed index read from JSON several keys deep.
    [InlineData(TestDialects.Spark, "tree.labels[tree.a.b.n] == \"x\"",
        "get_json_object(tree, concat('$.labels[', CASE WHEN from_json(tree, 'STRUCT<`a`: STRUCT<`b`: STRUCT<`n`: DOUBLE>>>').`a`.`b`.`n` BETWEEN 0 AND 2147483647 AND from_json(tree, 'STRUCT<`a`: STRUCT<`b`: STRUCT<`n`: DOUBLE>>>').`a`.`b`.`n` = FLOOR(from_json(tree, 'STRUCT<`a`: STRUCT<`b`: STRUCT<`n`: DOUBLE>>>').`a`.`b`.`n`) THEN CAST(from_json(tree, 'STRUCT<`a`: STRUCT<`b`: STRUCT<`n`: DOUBLE>>>').`a`.`b`.`n` AS INT) END, ']')) = 'x'")]
    public void TheFormIs(string dialect, string cel, string expected)
    {
        Convert(cel, dialect).Should().Be(expected);
    }

    [Theory]
    // OpenSearch has no membership in a JSON value and no list index.
    [InlineData("OpenSearch", "\"q\" in tree.labels")]
    [InlineData("OpenSearch", "\"title\" in page")]
    [InlineData("OpenSearch", "tree.labels[-1] == \"x\"")]
    [InlineData("OpenSearch", "tree.labels[age] == \"x\"")]
    // Spark: has() of a key read off a list element, has() on a loop element, membership at a trailing index.
    [InlineData(TestDialects.Spark, "has(tree.rows[0].b)")]
    [InlineData(TestDialects.Spark, "tree.rows.exists(r, has(r.a))")]
    [InlineData(TestDialects.Spark, "\"c\" in tree.grid[1]")]
    [InlineData(TestDialects.Spark, "\"c\" in tree.grid[age]")]
    public void TheDialectHasNoForm(string dialect, string cel)
    {
        Convert(cel, dialect).Should().Be("ERR " + ErrorMessages.UnsupportedDialectFeature);
        Convert(cel, dialect, parameterized: true).Should().Be("ERR " + ErrorMessages.UnsupportedDialectFeature);
    }

    [Theory]
    // An index that is neither an int nor a key of a JSON value, and an index read from JSON
    // through another computed index, are not covered.
    [InlineData("tree.labels[double(age)] == \"x\"")]
    [InlineData("tree.labels[dyn(age)] == \"x\"")]
    [InlineData("tree.rows[tree.rows[tree.n].m].a == \"x\"")]
    public void AComputedIndexThatIsNotCoveredIsRefused(string cel)
    {
        foreach (string dialect in AllDialects.Where(d => d != "OpenSearch"))
        {
            Convert(cel, dialect).Should().Be("ERR " + ErrorMessages.UnsupportedExpression, "{0} on {1}", cel, dialect);
        }
    }

    [Fact]
    public void ANegativeIndexIntoANativeListIsStillRefused()
    {
        foreach (string dialect in AllDialects.Where(d => d != "OpenSearch"))
        {
            Convert("string_list[-1] == \"x\"", dialect).Should().Be("ERR " + ErrorMessages.InvalidArguments);
        }
    }

    [Theory]
    [InlineData("tree.rows[age].a == \"x\"", "tree[\"rows\"][age][\"a\"] == \"x\"")]
    [InlineData("\"q\" in tree.a.labels", "\"q\" in tree[\"a\"][\"labels\"]")]
    [InlineData("!(\"q\" in tree.rows[0].a)", "!(\"q\" in tree[\"rows\"][0][\"a\"])")]
    [InlineData("tree.labels[tree.n] != \"x\"", "tree[\"labels\"][tree[\"n\"]] != \"x\"")]
    [InlineData("tree.labels[-1] != \"x\"", "tree[\"labels\"][-1] != \"x\"")]
    [InlineData("has(tree.rows[age].a.b)", "has(tree[\"rows\"][age][\"a\"].b)")]
    // A list index of a key read by index is dyn, as in the field form, and takes the null test.
    [InlineData("tree.labels[0] != \"x\"", "tree[\"labels\"][0] != \"x\"")]
    // x in [] of a key of a loop element is not folded in either form.
    [InlineData("product.items.exists(i, !(i.qty in []))", "product.items.exists(i, !(i[\"qty\"] in []))")]
    [InlineData("tree.rows.exists(r, !(r.a.b in []))", "tree.rows.exists(r, !(r[\"a\"][\"b\"] in []))")]
    public void TheIndexFormIsTheFieldForm(string field, string index)
    {
        foreach (string dialect in AllDialects)
        {
            foreach (bool parameterized in new[] { false, true })
            {
                Convert(index, dialect, parameterized).Should().Be(Convert(field, dialect, parameterized),
                    "{0} on {1} (parameterized: {2})", index, dialect, parameterized);
            }
        }
    }

    [Fact]
    public void TheParameterizedFormBindsTheValueSought()
    {
        SuiteEnvironment env = Default;
        CelAst ast = ConformanceEnvironments.Build(env, false).Compile("\"it's\" in tree.labels");
        ConvertResult r = Cel2SqlConverter.ConvertParameterized(ast, ConformanceEnvironments.Options(env, TestDialects.Get(TestDialects.PostgreSql)));
        r.Sql.Should().Be("CASE jsonb_typeof(tree->'labels') WHEN 'array' THEN $1 = ANY(ARRAY(SELECT jsonb_array_elements_text(tree->'labels'))) WHEN 'object' THEN tree->'labels'->$2 IS NOT NULL END");
        r.Parameters.Should().HaveCount(2);
    }

    // --- Keys, indexes and the public helpers ---------------------------------------------

    private static readonly string[] HostileKeys = { "0", "[0]", "-1", "?", "a'b", "0') OR 1=1 --" };

    public static IEnumerable<object[]> HostileKeyCases() =>
        from key in HostileKeys
        from shape in new[] { "\"q\" in tree[K]", "\"q\" in tree.rows[age][K]", "tree.labels[tree[K]] == \"x\"" }
        from dialect in AllDialects
        select new object[] { dialect, shape, key };

    [Theory]
    [MemberData(nameof(HostileKeyCases))]
    public void AKeyShapedLikeAPathStepIsRefused(string dialect, string shape, string key)
    {
        string cel = shape.Replace("K", "\"" + key.Replace("'", "'") + "\"");
        foreach (bool parameterized in new[] { false, true })
        {
            Convert(cel, dialect, parameterized).Should().BeOneOf(
                "ERR Invalid field name", "ERR " + ErrorMessages.UnsupportedDialectFeature);
        }
    }

    [Fact]
    public void AComputedIndexStepComesOnlyFromTheConverter()
    {
        DialectBase.IsJsonIndexStep("?").Should().BeFalse();
        DialectBase.IsJsonComputedIndexStep("?", out _).Should().BeFalse();
        DialectBase.IsJsonNullIndexStep("?").Should().BeFalse();
        var w = new StringBuilder();
        string computed = DialectBase.JsonComputedIndexStep(() => w.Append('K'));
        DialectBase.IsJsonIndexStep(computed).Should().BeTrue();
        DialectBase.IsJsonComputedIndexStep(computed, out SqlWriter? writer).Should().BeTrue();
        writer.Should().NotBeNull();
        DialectBase.IsJsonNullIndexStep(computed).Should().BeFalse();
        DialectBase.IsJsonNullIndexStep(DialectBase.JsonNullIndexStep(w)).Should().BeTrue();
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql, "x->'labels'->>'?'")]
    [InlineData(TestDialects.MySql, "x->>'$.labels.?'")]
    [InlineData(TestDialects.Sqlite, "json_extract(x, '$.labels.?')")]
    public void TheTextOfAComputedStepIsAKey(string dialect, string expected)
    {
        // A caller of the public path writer passes text only: "?" is a key, whatever the
        // converter's own computed steps hold.
        var w = new StringBuilder();
        TestDialects.Get(dialect).WriteJsonPathAccess(w, () => w.Append('x'), new[] { "labels", "?" }, true);
        w.ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData(TestDialects.Sqlite)]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.BigQuery)]
    public void AWriterOfLiteralIndexesRefusesAComputedStep(string dialect)
    {
        // WriteJsonListIndex writes literal indexes only: given a computed step in its path it
        // fails, never writes the step's text.
        var w = new StringBuilder();
        string computed = DialectBase.JsonComputedIndexStep(() => w.Append('K'));
        Action write = () => TestDialects.Get(dialect).WriteJsonListIndex(w, () => w.Append('x'), new[] { "rows", computed }, 0);
        write.Should().Throw<ArgumentException>();
    }

    // --- Limits -------------------------------------------------------------------------------

    private static (string? Message, TimeSpan Elapsed) ConvertOnABigStack(CelAst ast, Action<ConvertOptions> options, int stack = 512 * 1024 * 1024)
    {
        string? message = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var thread = new Thread(() =>
        {
            try { Cel2SqlConverter.Convert(ast, options); message = "converted"; }
            catch (ConversionException e) { message = e.Message + " " + e.InternalDetails; }
        }, stack);
        thread.Start();
        thread.Join();
        sw.Stop();
        return (message, sw.Elapsed);
    }

    /// <summary>
    /// <c>tree.labels[i][i]...[i] == "x"</c> with <paramref name="steps"/> indexes, built on the
    /// syntax tree (the parser has a depth limit of its own); each index and each step keeps
    /// the id of the template's, and so its checked type (dyn for a step).
    /// </summary>
    private static CelAst IndexChain(string index, int steps)
    {
        CelAst compiled = ConformanceEnvironments.Build(Default, false).Compile("tree.labels[" + index + "] == \"x\"");
        var root = ((Expr)compiled.Expr.Key).Clone();
        Expr first = root.CallExpr.Args[0];
        Expr idx = first.CallExpr.Args[1];
        Expr chain = first;
        for (int k = 1; k < steps; k++)
        {
            chain = new Expr
            {
                Id = first.Id,
                CallExpr = new Expr.Types.Call { Function = "_[_]", Args = { chain, idx.Clone() } },
            };
        }
        root.CallExpr.Args[0] = chain;
        return compiled.WithExpr(new CelExprNode(root));
    }

    [Theory]
    [InlineData("0", 200)]
    [InlineData("0", 10_000)]
    [InlineData("-1", 200)]
    [InlineData("-1", 10_000)]
    [InlineData("age", 200)]
    [InlineData("age", 10_000)]
    [InlineData("tree.n", 200)]
    [InlineData("tree.n", 10_000)]
    public void AChainOfIndexesFailsFastWithTheDepthError(string index, int steps)
    {
        foreach (string dialect in AllDialects.Where(d => d != "OpenSearch"))
        {
            var (message, elapsed) = ConvertOnABigStack(IndexChain(index, steps),
                ConformanceEnvironments.Options(Default, TestDialects.Get(dialect)));
            message.Should().Contain("maximum recursion depth", "{0} x {1} on {2}", index, steps, dialect);
            elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public void IndexesNestedInIndexesStopAtTheOutputLimit()
    {
        // Each level writes the index below it more than once: the output grows with the
        // nesting, and the output limit stops it.
        string cel = "age";
        for (int k = 0; k < 40; k++) cel = "size(tree.grid[" + cel + "])";
        CelAst ast = ConformanceEnvironments.Build(Default, false).Compile("tree.labels[" + cel + "] != \"x\"");
        foreach (string dialect in AllDialects.Where(d => d != "OpenSearch"))
        {
            var (message, elapsed) = ConvertOnABigStack(ast, ConformanceEnvironments.Options(Default, TestDialects.Get(dialect)));
            message.Should().Match(m => m!.Contains("output length exceeds") || m.Contains("maximum recursion depth"), dialect);
            elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData("tree.rows.exists(x, false || \"q\" in x.a)", 1000)]
    [InlineData("tree.rows.exists(x, false || \"q\" in x.a)", 2000)]
    [InlineData("tree.rows.exists(x, false || \"q\" in x.a)", 4000)]
    [InlineData("tree.rows.exists(x, false || x.labels[age] == \"v\")", 1000)]
    [InlineData("tree.rows.exists(x, false || x.labels[age] == \"v\")", 2000)]
    [InlineData("tree.rows.exists(x, false || x.labels[age] == \"v\")", 4000)]
    public void NestedComprehensionsWithTheNewFormsFailWithTheNestingErrorQuickly(string cel, int levels)
    {
        CelAst compiled = ConformanceEnvironments.Build(Default, false).Compile(cel);
        var template = ((Expr)compiled.Expr.Key).Clone();
        long id = 5_000_000;
        Expr? inner = null;
        for (int k = 0; k < levels; k++)
        {
            Expr level = template.Clone();
            string name = "v" + k;
            string templateVar = level.ComprehensionExpr.IterVar;
            level.ComprehensionExpr.IterVar = name;
            var keep = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
            foreach (Expr node in Nodes(level.ComprehensionExpr.IterRange)) keep.Add(node);
            foreach (Expr node in Nodes(level))
            {
                // The range and the leaves keep their ids, and so their checked types.
                bool leaf = node.ExprKindCase is Expr.ExprKindOneofCase.ConstExpr or Expr.ExprKindOneofCase.IdentExpr;
                if (!keep.Contains(node) && !leaf) node.Id = id++;
                if (node.ExprKindCase == Expr.ExprKindOneofCase.IdentExpr && node.IdentExpr.Name == templateVar)
                {
                    node.IdentExpr.Name = name;
                }
            }
            if (inner != null) level.ComprehensionExpr.LoopStep.CallExpr.Args[1].CallExpr.Args[0] = inner;
            inner = level;
        }
        CelAst ast = compiled.WithExpr(new CelExprNode(inner!));
        var (message, elapsed) = ConvertOnABigStack(ast, ConformanceEnvironments.Options(Default, TestDialects.Get(TestDialects.PostgreSql)));
        message.Should().Contain("nesting");
        elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    private static IEnumerable<Expr> Nodes(Expr root)
    {
        var stack = new Stack<Expr>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Expr e = stack.Pop();
            yield return e;
            switch (e.ExprKindCase)
            {
                case Expr.ExprKindOneofCase.SelectExpr: stack.Push(e.SelectExpr.Operand); break;
                case Expr.ExprKindOneofCase.CallExpr:
                    if (e.CallExpr.Target != null) stack.Push(e.CallExpr.Target);
                    foreach (Expr a in e.CallExpr.Args) stack.Push(a);
                    break;
                case Expr.ExprKindOneofCase.ListExpr:
                    foreach (Expr a in e.ListExpr.Elements) stack.Push(a);
                    break;
                case Expr.ExprKindOneofCase.ComprehensionExpr:
                    var c = e.ComprehensionExpr;
                    stack.Push(c.IterRange); stack.Push(c.AccuInit); stack.Push(c.LoopCondition);
                    stack.Push(c.LoopStep); stack.Push(c.Result);
                    break;
            }
        }
    }
}
