using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.26.0 rules that the suite's cases do not reach: the
/// generated names of iteration variables that differ only in case from a name they read
/// (SPEC.md, "JSON lists", Two names that differ only in case, both read), the any-of forms
/// over a list of scalars compared with a <c>dyn</c> value ("Missing keys and JSON null",
/// Elements that lack a field), Spark's <c>filter()</c> over the JSON-null forms
/// ("Comprehensions on Spark") and BigQuery's <c>SAFE_OFFSET</c> ("Computed list indexes").
/// </summary>
public class Cel2SqlConformanceV026FormsTest
{
    private static CelAst Compile(string env, string cel) =>
        ConformanceEnvironments.Build(ConformanceSuite.Instance.Environments[env], false).Compile(cel);

    private static Action<ConvertOptions> Options(string env, string dialect) =>
        ConformanceEnvironments.Options(ConformanceSuite.Instance.Environments[env], TestDialects.Get(dialect));

    private static string Convert(string env, string cel, string dialect) =>
        Cel2SqlConverter.Convert(Compile(env, cel), Options(env, dialect));

    // --- Names that differ only in case, both read -------------------------------------------

    [Fact]
    public void AnOuterNameInAnotherCaseThatTheInnerOneReadsRenamesTheInnerOne()
    {
        Convert("default", "[\"x\"].exists(Y, doc.labels.exists(y, y == Y))", TestDialects.PostgreSql)
            .Should().Be("EXISTS (SELECT 1 FROM UNNEST(ARRAY['x']) AS Y WHERE EXISTS (SELECT 1 FROM "
                + "jsonb_array_elements_text(doc->'labels') AS y_1(y_1) WHERE y_1 IS NOT DISTINCT FROM Y))");
    }

    [Fact]
    public void NamesThatAreNotBothReadAreKept()
    {
        // The inner comprehension does not read Y: nothing is renamed.
        Convert("default", "[\"x\"].exists(Y, doc.labels.exists(y, y == \"a\"))", TestDialects.PostgreSql)
            .Should().NotContain("y_1");
        // The outer comprehension reads its own y and the inner Y, which it does not bind for
        // itself: only the inner Y, which reads the outer y, is renamed.
        Convert("default", "doc.labels.exists(y, [\"x\"].exists(Y, y == Y))", TestDialects.PostgreSql)
            .Should().Contain("AS Y_1 WHERE y IS NOT DISTINCT FROM Y_1").And.Contain("AS y(y) WHERE");
    }

    [Fact]
    public void AGeneratedNameSkipsVariablesIterationVariablesAndEarlierNames()
    {
        // AGE_1 is read as a variable of the expression, so AGE becomes AGE_2.
        Convert("default", "labels.exists(AGE, AGE == \"x\" || age > 40) || labels.exists(AGE_1, AGE_1 == \"z\")",
                TestDialects.PostgreSql)
            .Should().Contain("AS AGE_2(AGE_2) WHERE AGE_2 = 'x' OR age > 40").And.Contain("AS AGE_1(AGE_1) WHERE AGE_1 = 'z'");
        // Two comprehensions renamed from the same name take y_1 and then y_2.
        Convert("default", "[\"x\"].exists(Y, doc.labels.exists(y, y == Y)) && [\"x\"].exists(Y, doc.labels.exists(y, y == Y))",
                TestDialects.Sqlite)
            .Should().Contain("AS y_1 WHERE y_1.\"$value\" IS Y.\"$value\"").And.Contain("AS y_2 WHERE y_2.\"$value\" IS Y.\"$value\"");
    }

    [Fact]
    public void AColumnAliasIsTaken()
    {
        string sql = Cel2SqlConverter.Convert(Compile("default", "labels.exists(AGE, AGE == \"x\" || age > 40)"),
            o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)).WithJsonVariables("labels")
                .WithColumnAliases(new Dictionary<string, string> { ["age"] = "AGE_1" }));
        sql.Should().Be("EXISTS (SELECT 1 FROM jsonb_array_elements_text(labels) AS AGE_2(AGE_2) WHERE AGE_2 = 'x' OR AGE_1 > 40)");
    }

    [Fact]
    public void ManySiblingRenamesTakeSuccessiveNames()
    {
        // Every sibling renames its inner y (Y is the same base name ignoring case); y_3 is an
        // iteration variable of the expression, so it is skipped. The names stay distinct and
        // in order.
        const int count = 200;
        var parts = new List<string> { "[\"q\"].exists(y_3, y_3 == \"q\")" };
        for (int i = 0; i < count; i++)
        {
            parts.Add("[\"x\"].exists(Y, doc.labels.exists(y, y == Y))");
        }
        string sql = Cel2SqlConverter.Convert(Compile("default", string.Join(" || ", parts)),
            o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)).WithJsonVariables("doc").WithMaxOutputLength(1_000_000));
        int expected = 1;
        for (int i = 0; i < count; i++, expected++)
        {
            if (expected == 3) expected++;
            sql.Should().Contain("AS y_" + expected + "(y_" + expected + ") WHERE y_" + expected + " IS NOT DISTINCT FROM Y)");
        }
        sql.Should().NotContain("AS y_3(y_3) WHERE y_3 IS NOT DISTINCT FROM Y");
        sql.Should().NotContain("AS y_" + expected + " ");
    }

    [Fact]
    public void TheRenameHoldsOnEveryDialectAndInTheParameterizedConversion()
    {
        foreach (string dialect in new[] { TestDialects.MySql, TestDialects.DuckDb, TestDialects.BigQuery, TestDialects.Spark })
        {
            Convert("default", "labels.exists(AGE, AGE == \"x\" || age > 40)", dialect).Should().Contain("AGE_1");
        }
        ConvertResult r = Cel2SqlConverter.ConvertParameterized(
            Compile("default", "labels.exists(AGE, AGE == \"x\" || age > 40)"), Options("default", TestDialects.PostgreSql));
        r.Sql.Should().Be("EXISTS (SELECT 1 FROM jsonb_array_elements_text(labels) AS AGE_1(AGE_1) WHERE AGE_1 = $1 OR age > $2)");
    }

    [Fact]
    public void TheCallersTreeIsNotChanged()
    {
        CelAst ast = Compile("default", "[\"x\"].exists(Y, doc.labels.exists(y, y == Y))");
        string first = Cel2SqlConverter.Convert(ast, Options("default", TestDialects.PostgreSql));
        Cel2SqlConverter.Convert(ast, Options("default", TestDialects.PostgreSql)).Should().Be(first);
        ast.Expr.Comprehension().LoopStep.Call().Args[1].Comprehension().IterVar.Should().Be("y");
    }

    [Fact]
    public void DeepNestingStaysWithinTheDepthLimit()
    {
        // Each level reads the one above it in another case: every one is renamed, and the
        // depth limit still applies.
        string cel = "doc.labels.exists(a, true)";
        for (int i = 0; i < 40; i++)
        {
            cel = "[\"x\"].exists(" + (i % 2 == 0 ? "A" : "a") + ", " + cel.Replace("true", (i % 2 == 0 ? "A" : "a") + " == \"q\" || true") + ")";
        }
        Action deep = () => Cel2SqlConverter.Convert(Compile("default", cel),
            o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)).WithMaxDepth(20));
        deep.Should().Throw<ConversionException>();
    }

    // --- A list of scalars compared with a dyn value -----------------------------------------

    [Fact]
    public void ExistsAtTheTopKeepsExists()
    {
        Convert("product", "product.tags.exists(t, t == product.metadata.brand)", TestDialects.PostgreSql)
            .Should().StartWith("EXISTS (SELECT 1 FROM jsonb_array_elements_text(product.tags) AS t(t) WHERE CASE WHEN ");
    }

    [Fact]
    public void ExistsBelowTheTopIsTrueIn()
    {
        Convert("product", "product.price > 1.0 || !product.tags.exists(t, t == product.metadata.brand)", TestDialects.DuckDb)
            .Should().Contain("THEN TRUE IN (SELECT CASE WHEN t IS NULL OR ");
    }

    [Fact]
    public void AComparisonWithAConstantKeepsTheOldForms()
    {
        Convert("product", "product.tags.all(t, t != \"x\")", TestDialects.PostgreSql)
            .Should().Contain("NOT EXISTS (SELECT 1 FROM jsonb_array_elements_text(product.tags) AS t(t) WHERE NOT (");
    }

    // --- Spark filter() over the JSON-null forms ----------------------------------------------

    [Fact]
    public void SparkFilterBesideAConstantTakesTheAggregate()
    {
        // Suite v0.27.0: the constant JSON-null form is NULL for a missing key, so filter() takes
        // the strict aggregate() (json/json_null_filter_constant_missing_key).
        Convert("product", "size(product.tags.filter(t, product.metadata.brand != \"x\")) == 0", TestDialects.Spark)
            .Should().StartWith("array_size(aggregate(");
    }

    // --- BigQuery SAFE_OFFSET -----------------------------------------------------------------

    [Fact]
    public void BigQueryIndexesWithSafeOffset()
    {
        Convert("default", "string_list[0] == \"a\"", TestDialects.BigQuery).Should().Be("string_list[SAFE_OFFSET(0)] = 'a'");
        Convert("default", "string_list[age] == \"a\"", TestDialects.BigQuery).Should().Contain("[SAFE_OFFSET(age)]");
    }
}
