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
/// Follow-ups to the review of the suite v0.33.0 change: keys that look like indexes, a list
/// index followed by another, has() after an index on a row variable's JSON column, SQLite's
/// element object test, and nested comprehensions in linear time.
/// </summary>
public class Cel2SqlV033ReviewTest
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

    // --- Keys that look like indexes, or would break out of the SQL -----------------------

    private static readonly string[] HostileKeys =
    {
        "[0]') IS NULL OR 1=1 -- ]", "a'b", "a\"b", "a]b", "a$b", "a.b", "a\\b", "a`b", "a\nb",
        "0abc", "1'--", "0", "12", "[0]", "-1", "a b",
    };

    private static readonly string[] KeyShapes =
    {
        "tree.a[K].b == \"blocked\"", "tree[K] == \"x\"", "tree.rows[0][K] == \"x\"",
        "has(tree.a[K].b)", "!has(tree[K].b)", "tree.rows.exists(r, r[K] == \"x\")",
        "has(tree.rows[0][K].c)", "product.metadata[K].b == \"x\"", "product.tree_json.rows[0][K] == \"x\"",
    };

    public static IEnumerable<object[]> HostileKeyCases() =>
        from key in HostileKeys
        from shape in KeyShapes
        from dialect in AllDialects
        select new object[] { dialect, shape, key };

    [Theory]
    [MemberData(nameof(HostileKeyCases))]
    public void AKeyThatIsNotAPlainNameIsRefused(string dialect, string shape, string key)
    {
        string literal = "\"" + key.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"";
        string cel = shape.Replace("K", literal);
        foreach (bool parameterized in new[] { false, true })
        {
            string result = Convert(cel, dialect, parameterized);
            result.Should().StartWith("ERR ", "{0} on {1} (parameterized: {2}) gave {3}", cel, dialect, parameterized, result);
            result.Should().BeOneOf("ERR Invalid field name", "ERR field name cannot be empty", "ERR Unsupported dialect feature");
        }
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql, "x->'0'') OR 1=1 --'->>'a'")]
    [InlineData(TestDialects.DuckDb, "x->'0'') OR 1=1 --'->>'a'")]
    [InlineData(TestDialects.Sqlite, "json_extract(x, '$.0'') OR 1=1 --.a')")]
    public void TheDigitsOfAKeyNeverMakeAnIndexStep(string dialect, string expected)
    {
        // A caller of the public path writer passes text only: whatever it holds, it is a key,
        // written escaped, never an index written raw.
        var w = new StringBuilder();
        TestDialects.Get(dialect).WriteJsonPathAccess(w, () => w.Append('x'), new[] { "0') OR 1=1 --", "a" }, true);
        w.ToString().Should().Be(expected);
    }

    [Fact]
    public void TheIndexStepOfAPathComesOnlyFromTheConverter()
    {
        DialectBase.IsJsonIndexStep("0").Should().BeFalse();
        DialectBase.IsJsonIndexStep(new string('0', 1)).Should().BeFalse();
        DialectBase.IsJsonIndexStep(DialectBase.JsonIndexStep(0)).Should().BeTrue();
    }

    // --- Forms ----------------------------------------------------------------------------

    [Theory]
    // A list index followed by another is one path, never an index into text; on PostgreSQL's
    // jsonb and on MySQL each list is read only where it is an array (suite v0.34.0).
    [InlineData(TestDialects.PostgreSql, "tree.rows[0][1] == \"q\"",
        "CASE WHEN jsonb_typeof(tree->'rows') = 'array' AND jsonb_typeof(tree->'rows'->0) = 'array' THEN tree->'rows'->0->>1 END = 'q'")]
    [InlineData(TestDialects.PostgreSql, "product.tree_json.rows[0][1] == \"q\"", "product.tree_json->'rows'->0->>1 = 'q'")]
    [InlineData(TestDialects.DuckDb, "tree.rows[0][1][2] == \"q\"", "(tree->'rows'->0->1->>2) = 'q'")]
    [InlineData(TestDialects.MySql, "tree.rows[0][1] == \"q\"",
        "CASE WHEN JSON_TYPE(tree->'$.rows') = 'ARRAY' AND JSON_TYPE(tree->'$.rows[0]') = 'ARRAY' THEN tree->>'$.rows[0][1]' END = 'q'")]
    [InlineData(TestDialects.Sqlite, "tree.rows[0][1] == \"q\"", "json_extract(tree, '$.rows[0][1]') = 'q'")]
    [InlineData(TestDialects.BigQuery, "tree.rows[0][1] == \"q\"", "JSON_VALUE(tree, '$.rows[0][1]') = 'q'")]
    [InlineData(TestDialects.Spark, "tree.rows[0][1] == \"q\"", "get_json_object(tree, '$.rows[0][1]') = 'q'")]
    [InlineData(TestDialects.PostgreSql, "tree.rows[0][1] != \"q\"",
        "CASE WHEN jsonb_typeof(CASE WHEN jsonb_typeof(tree->'rows') = 'array' AND jsonb_typeof(tree->'rows'->0) = 'array' THEN tree->'rows'->0->1 END) = 'null' THEN TRUE ELSE CASE WHEN jsonb_typeof(tree->'rows') = 'array' AND jsonb_typeof(tree->'rows'->0) = 'array' THEN tree->'rows'->0->>1 END != 'q' END")]
    // has() after an index on a row variable's JSON column is the JSON path's test.
    [InlineData(TestDialects.PostgreSql, "has(product.tree_json.rows[0].a)", "product.tree_json->'rows'->0->'a' IS NOT NULL")]
    [InlineData(TestDialects.PostgreSql, "has(product.tree.rows[0].a)", "product.tree->'rows'->0->'a' IS NOT NULL")]
    [InlineData(TestDialects.PostgreSql, "!has(product.tree_json.rows[0].a)",
        "NOT (CASE WHEN json_typeof(product.tree_json->'rows'->0) = 'object' THEN product.tree_json->'rows'->0->'a' IS NOT NULL END)")]
    [InlineData(TestDialects.MySql, "has(product.tree_json.rows[0].a)",
        "CASE WHEN JSON_TYPE(product.tree_json->'$.rows') = 'ARRAY' THEN JSON_CONTAINS_PATH(product.tree_json, 'one', '$.rows[0].a') END")]
    [InlineData(TestDialects.Sqlite, "has(product.tree_json.rows[0].a)", "json_type(product.tree_json, '$.rows[0].a') IS NOT NULL")]
    [InlineData(TestDialects.DuckDb, "has(product.tree_json.rows[0].a)", "json_exists(product.tree_json, '$.rows[0].a')")]
    [InlineData(TestDialects.BigQuery, "has(product.tree_json.rows[0].a)", "JSON_QUERY(product.tree_json, '$.rows[0].a') IS NOT NULL")]
    [InlineData(TestDialects.Spark, "has(product.tree_json.rows[0].a)", "ERR Unsupported dialect feature")]
    [InlineData("OpenSearch", "has(product.tree_json.rows[0].a)", "ERR Unsupported dialect feature")]
    // SQLite's json_each gives a string element unquoted: the element's type is tested.
    [InlineData(TestDialects.Sqlite, "product.items.exists(i, !has(i.sku))",
        "EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(product.items)) AS i WHERE NOT (CASE WHEN i.\"$type\" = 'object' THEN json_type(i.\"$value\", '$.sku') IS NOT NULL END))")]
    [InlineData(TestDialects.PostgreSql, "product.items.exists(i, !has(i.sku))",
        "EXISTS (SELECT 1 FROM jsonb_array_elements(product.items) AS i(i) WHERE NOT (CASE WHEN jsonb_typeof(i) = 'object' THEN i->'sku' IS NOT NULL END))")]
    // A loop variable that hides the JSON variable tree is a native value.
    [InlineData(TestDialects.PostgreSql, "[matrix].exists(tree, tree[0][0] == \"q\")",
        "EXISTS (SELECT 1 FROM UNNEST(ARRAY[matrix]) AS tree WHERE tree[1][1] = 'q')")]
    [InlineData(TestDialects.PostgreSql, "[matrix].exists(tree, size(tree[0]) > 0)",
        "EXISTS (SELECT 1 FROM UNNEST(ARRAY[matrix]) AS tree WHERE COALESCE(ARRAY_LENGTH(tree[1], 1), 0) > 0)")]
    public void TheFormIs(string dialect, string cel, string expected)
    {
        Convert(cel, dialect).Should().Be(expected);
    }

    // --- A loop variable always wins over a global JSON name ------------------------------

    private static readonly string[] ShadowingForms =
    {
        "[matrix].exists(V, V[0][0] == \"q\")",
        "[matrix].exists(V, V[0][0] != \"q\")",
        "[matrix].exists(V, size(V[0]) > 0)",
        "[matrix].exists(V, \"q\" in V[0])",
        "[matrix].exists(V, V[0][0].startsWith(\"q\"))",
        "[[{\"a\": \"x\"}]].exists(V, has(V[0].a))",
        "[[{\"a\": \"x\"}]].exists(V, !has(V[0].a))",
        "[[{\"a\": \"x\"}]].exists(V, V[0].a == \"x\")",
        "[{\"a\": {\"b\": \"x\"}}].exists(V, V.a.b == \"x\")",
        "[{\"a\": {\"b\": \"x\"}}].exists(V, V[\"a\"][\"b\"] == \"x\")",
        "[{\"a\": {\"b\": \"x\"}}].exists(V, has(V.a.b))",
        "[{\"a\": \"x\"}].exists(V, has(V.a))",
        "[\"x\"].exists(V, V == \"x\")",
    };

    public static IEnumerable<object[]> ShadowingCases() =>
        from form in ShadowingForms
        from dialect in AllDialects
        select new object[] { dialect, form };

    [Theory]
    [MemberData(nameof(ShadowingCases))]
    public void ALoopVariableNamedAfterAJsonVariableIsTheLoopVariable(string dialect, string form)
    {
        // tree is a JSON variable of the environment; zz is not. Inside the loop both are only
        // the loop's element, so the SQL is the same but for the name.
        string shadowing = Convert(form.Replace("V", "tree"), dialect);
        string other = Convert(form.Replace("V", "zz"), dialect).Replace("zz", "tree");
        shadowing.Should().Be(other);
    }

    // --- Nested comprehensions are classified in linear time ------------------------------

    [Fact]
    public void FourThousandNestedComprehensionsFailWithTheNestingErrorQuickly()
    {
        CelAst compiled = ConformanceEnvironments.Build(Default, false).Compile("[1].exists(x, x == 1)");
        var template = ((Expr)compiled.Expr.Key).Clone();
        long id = 5_000_000;
        Expr? inner = null;
        for (int k = 0; k < 4000; k++)
        {
            Expr level = template.Clone();
            foreach (Expr node in Nodes(level)) node.Id = id++;
            if (inner != null) level.ComprehensionExpr.LoopStep.CallExpr.Args[1] = inner;
            inner = level;
        }
        CelAst ast = compiled.WithExpr(new CelExprNode(inner!));
        Action<ConvertOptions> options = ConformanceEnvironments.Options(Default, TestDialects.Get(TestDialects.PostgreSql));
        string? message = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var thread = new Thread(() =>
        {
            try { Cel2SqlConverter.Convert(ast, options); }
            catch (ConversionException e) { message = e.Message + " " + e.InternalDetails; }
        }, 512 * 1024 * 1024);
        thread.Start();
        thread.Join();
        sw.Stop();
        message.Should().Contain("nesting");
        // Before, the pre-pass searched every loop step for every enclosing loop: 10 s here.
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    /// <summary>
    /// Nested comprehensions built from <paramref name="cel"/>, each level's predicate (the
    /// second operand of its loop step's <c>||</c>, or of the predicate's own <c>||</c> where
    /// <paramref name="intoPredicateOr"/>) replaced by the next level; where
    /// <paramref name="rangeOnOuterElement"/>, each inner level ranges over <c>r.rows</c> of the
    /// element of the level around it.
    /// </summary>
    private static (CelAst Ast, Action<ConvertOptions> Options) Nested(string cel, int levels, bool intoPredicateOr, bool rangeOnOuterElement)
    {
        CelAst compiled = ConformanceEnvironments.Build(Default, false).Compile(cel);
        var template = ((Expr)compiled.Expr.Key).Clone();
        long id = 5_000_000;
        Expr? inner = null;
        for (int k = 0; k < levels; k++)
        {
            Expr level = template.Clone();
            // Each level's element has a name of its own, so a read of it finds that level.
            string name = "v" + k;
            string templateVar = level.ComprehensionExpr.IterVar;
            level.ComprehensionExpr.IterVar = name;
            // The range keeps the template's ids, so it keeps its checked type (a JSON list).
            var rangeIds = new HashSet<Expr>(Nodes(level.ComprehensionExpr.IterRange), ReferenceEqualityComparer.Instance);
            foreach (Expr node in Nodes(level))
            {
                if (!rangeIds.Contains(node)) node.Id = id++;
                if (node.ExprKindCase == Expr.ExprKindOneofCase.IdentExpr && node.IdentExpr.Name == templateVar)
                {
                    node.IdentExpr.Name = name;
                }
            }
            if (inner != null)
            {
                if (rangeOnOuterElement)
                {
                    inner.ComprehensionExpr.IterRange = new Expr
                    {
                        Id = id++,
                        SelectExpr = new Expr.Types.Select
                        {
                            Operand = new Expr { Id = id++, IdentExpr = new Expr.Types.Ident { Name = name } },
                            Field = "rows",
                        },
                    };
                }
                Expr predicate = level.ComprehensionExpr.LoopStep.CallExpr.Args[1];
                if (intoPredicateOr) predicate.CallExpr.Args[0] = inner;
                else level.ComprehensionExpr.LoopStep.CallExpr.Args[1] = inner;
            }
            inner = level;
        }
        return (compiled.WithExpr(new CelExprNode(inner!)),
            ConformanceEnvironments.Options(Default, TestDialects.Get(TestDialects.PostgreSql)));
    }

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

    [Fact]
    public void TenThousandNestedJsonRangesFailWithTheNestingError()
    {
        // Each range is r.rows of the element around it, and each element is read by index, so
        // classifying the innermost element asks every enclosing one: only the first
        // MAX_COMPREHENSION_DEPTH levels are classified, so this recursion is bounded.
        var (ast, options) = Nested("tree.rows.exists(r, r[\"k\"] == \"v\")", 10_000, false, true);
        var (message, elapsed) = ConvertOnABigStack(ast, options);
        message.Should().Contain("nesting");
        elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        // On a 1 MB stack another pass runs out of stack first: a ConversionException too, not a crash.
        var (small, _) = ConvertOnABigStack(ast, options, 1024 * 1024);
        small.Should().NotBeNull().And.NotBe("converted");
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2000)]
    [InlineData(4000)]
    public void NestedJsonRangesThatReadTheirElementAreClassifiedInLinearTime(int levels)
    {
        // tree.rows.exists(x, tree.rows.exists(x, ...) || x["k"] == "v"): every level's element
        // is read by index, and each classification searches the loop step below it.
        var (ast, options) = Nested("tree.rows.exists(x, false || x[\"k\"] == \"v\")", levels, true, false);
        var (message, elapsed) = ConvertOnABigStack(ast, options);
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
