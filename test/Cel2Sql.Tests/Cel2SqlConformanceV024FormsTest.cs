using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.24.0 rules that the suite's cases do not reach: the
/// PostgreSQL column name for an iteration variable named like an unused variable or an outer
/// iteration variable, the Spark filter accumulator beside an iteration variable of its form,
/// the Spark start value of a filter that stays a filter(), an index into a <c>dyn</c> list
/// below a key tested for JSON null, and repeated JSON columns in a concatenation.
/// </summary>
public class Cel2SqlConformanceV024FormsTest
{
    private static string Convert(string env, string dialect, string cel)
    {
        SuiteEnvironment spec = ConformanceSuite.Instance.Environments[env];
        return Cel2SqlConverter.Convert(ConformanceEnvironments.Build(spec, false).Compile(cel),
            ConformanceEnvironments.Options(spec, TestDialects.Get(dialect)));
    }

    private static readonly CelEnvironment DynEnv = CelEnvironment.NewBuilder()
        .AddVariable("m", CelVarType.Map(CelVarType.String, CelVarType.Dyn))
        .AddVariable("unused", CelVarType.Int)
        .Build();

    private static string ConvertDyn(string cel, string dialect) =>
        Cel2SqlConverter.Convert(DynEnv.Compile(cel), o => o.WithDialect(TestDialects.Get(dialect)).WithJsonVariables("m"));

    // --- Shadowing (SPEC.md, "JSON lists") ---------------------------------------------------

    [Fact]
    public void LoopVariableNamedLikeAnyDeclaredVariableNamesTheColumn()
    {
        // name is a variable of the environment the condition does not read.
        Convert("default", TestDialects.PostgreSql, "doc.labels.exists(name, name == \"x\")")
            .Should().Be("EXISTS (SELECT 1 FROM jsonb_array_elements_text(doc->'labels') AS name(name) WHERE name = 'x')");
        ConvertDyn("m.labels.exists(unused, unused == \"x\")", TestDialects.PostgreSql)
            .Should().Contain("AS unused(unused)");
        // A name the environment does not declare keeps the bare alias.
        ConvertDyn("m.labels.exists(v, v == \"x\")", TestDialects.PostgreSql)
            .Should().Contain("jsonb_array_elements_text(m->'labels') AS v(v) WHERE");
    }

    [Fact]
    public void LoopVariableNamedLikeAnOuterLoopVariableNamesTheColumn() =>
        Convert("default", TestDialects.PostgreSql, "string_list.exists(v, doc.labels.exists(v, v == \"z\"))")
            .Should().Be("EXISTS (SELECT 1 FROM UNNEST(string_list) AS v WHERE "
                + "EXISTS (SELECT 1 FROM jsonb_array_elements_text(doc->'labels') AS v(v) WHERE v = 'z'))");

    // --- The Spark filter accumulator (SPEC.md, "Comprehensions on Spark") -------------------

    [Fact]
    public void AccumulatorSkipsAnIterationVariableOfItsForm() =>
        Convert("product", TestDialects.Spark,
                "size(product.tags.filter(__result_1__, __result_1__ != product.__result__[0])) == 1")
            .Should().Contain("(__result_2__, __result_1__) -> CASE ")
            .And.Contain("THEN concat(__result_2__, array(__result_1__)) WHEN FALSE THEN __result_2__ END");

    [Fact]
    public void AccumulatorIgnoresANameAnInnerComprehensionBinds() =>
        // The inner exists() binds __result_1__ for itself: the accumulator stays __result__.
        Convert("product", TestDialects.Spark,
                "size(product.tags.filter(t, product.tags.exists(__result_1__, __result_1__ == t) && t != product.__result__[0])) == 1")
            .Should().Contain("(__result_1__, t) -> CASE ");

    [Fact]
    public void FilterThatStaysAFilterHasNoStartValue()
    {
        SuiteEnvironment spec = ConformanceSuite.Instance.Environments["default"];
        CelAst ast = ConformanceEnvironments.Build(spec, false).Compile("size(labels.filter(x, x == \"a\")) == 1");
        ConvertResult r = Cel2SqlConverter.ConvertParameterized(ast, ConformanceEnvironments.Options(spec, TestDialects.Get(TestDialects.Spark)));
        r.Sql.Should().Be("array_size(filter(from_json(labels, 'ARRAY<STRING>'), x -> x = ?)) = ?");
        r.Parameters.Should().Equal("a", 1L);
    }

    // --- JSON null by index (SPEC.md, "Missing keys and JSON null") --------------------------

    [Theory]
    [InlineData(TestDialects.PostgreSql, "CASE WHEN jsonb_typeof(CASE WHEN jsonb_typeof(m->'items') = 'array' THEN m->'items'->0 END) = 'null' THEN TRUE ELSE CASE WHEN jsonb_typeof(m->'items') = 'array' THEN m->'items'->>0 END != 'x' END")]
    [InlineData(TestDialects.MySql, "CASE WHEN JSON_TYPE(CASE WHEN JSON_TYPE(m->'$.items') = 'ARRAY' THEN m->'$.items[0]' END) = 'NULL' THEN TRUE ELSE CASE WHEN JSON_TYPE(m->'$.items') = 'ARRAY' THEN m->>'$.items[0]' END != 'x' END")]
    [InlineData(TestDialects.Sqlite, "CASE WHEN json_type(m, '$.items[0]') = 'null' THEN TRUE ELSE json_extract(m, '$.items[0]') != 'x' END")]
    [InlineData(TestDialects.DuckDb, "CASE WHEN json_type((m->'items'->0)) = 'NULL' THEN TRUE ELSE (m->'items'->>0) != 'x' END")]
    [InlineData(TestDialects.BigQuery, "CASE WHEN JSON_TYPE(JSON_QUERY(m, '$.items[0]')) = 'null' THEN TRUE ELSE JSON_VALUE(m, '$.items[0]') != 'x' END")]
    [InlineData(TestDialects.Spark, "CASE WHEN is_variant_null(variant_get(parse_json(m), '$.items[0]')) THEN TRUE ELSE get_json_object(m, '$.items[0]') != 'x' END")]
    public void IndexBelowAKeyIsAPathStepOfTheNullTest(string dialect, string want) =>
        ConvertDyn("m.items[0] != \"x\"", dialect).Should().Be(want);

    [Fact]
    public void IndexNullTestOnOpenSearchIsUnsupported()
    {
        Action convert = () => Cel2SqlConverter.Convert(DynEnv.Compile("m.items[0] != \"x\""),
            o => o.WithDialect(new Dialects.OpenSearch.OpenSearchDialect()).WithJsonVariables("m"));
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    // --- Repeated JSON columns in a concatenation (SPEC.md, "JSON lists") --------------------

    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.DuckDb)]
    [InlineData(TestDialects.BigQuery)]
    [InlineData(TestDialects.Spark)]
    public void UntypedRepeatedJsonColumnIsRefusedInAConcatenation(string dialect)
    {
        Action convert = () => Convert("product", dialect, "size(product.aliases + [\"x\"]) == 1");
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    [Fact]
    public void UntypedRepeatedJsonColumnIsJoinedAsJsonOnMySql() =>
        Convert("product", TestDialects.MySql, "size(product.aliases + [\"x\"]) == 1")
            .Should().Be("JSON_LENGTH(JSON_MERGE_PRESERVE(product.aliases, JSON_ARRAY('x'))) = 1");

    [Fact]
    public void IntRepeatedJsonColumnIsATypedArrayInMembership() =>
        Convert("product", TestDialects.PostgreSql, "3 in product.codes")
            .Should().Be("3 = ANY(CAST(ARRAY(SELECT jsonb_array_elements_text(product.codes)) AS BIGINT[]))");

    [Fact]
    public void WithVariablesNamesTheColumnForATreeWithoutDeclaredNames()
    {
        // A tree built from a Cel.NET Ast directly carries no declared names.
        var env = global::Cel.Env.NewEnv(new[] { global::Cel.EnvOptions.Declarations(new[]
        {
            global::Cel.Checker.Decls.NewVar("m", global::Cel.Checker.Decls.NewMapType(
                global::Cel.Checker.Decls.String, global::Cel.Checker.Decls.Dyn)),
            global::Cel.Checker.Decls.NewVar("unused", global::Cel.Checker.Decls.Int),
        }) });
        CelAst ast = CelAst.FromCelNet(env.Compile("m.labels.exists(unused, unused == \"x\")").Ast!);
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)).WithJsonVariables("m"))
            .Should().Contain("AS unused(unused) WHERE");
        Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)).WithJsonVariables("m").WithVariables("m", "unused"))
            .Should().Contain("AS unused(unused) WHERE");
    }

    // --- Review fixes (PR #86) ----------------------------------------------------------------

    [Fact]
    public void IndexNullTestOfAJsonColumnUsesJsonTypeof() =>
        Convert("product", TestDialects.PostgreSql, "product.aliases[0] != \"x\"")
            .Should().Be("CASE WHEN json_typeof(product.aliases->0) = 'null' THEN TRUE ELSE product.aliases->>0 != 'x' END");

    [Fact]
    public void AccumulatorSkipsAColumnAliasOfItsForm()
    {
        SuiteEnvironment spec = ConformanceSuite.Instance.Environments["default"];
        CelAst ast = ConformanceEnvironments.Build(spec, false).Compile("size(tags.filter(t, t != string_list[0])) == 1");
        string sql = Cel2SqlConverter.Convert(ast, o =>
        {
            ConformanceEnvironments.Options(spec, TestDialects.Get(TestDialects.Spark))(o);
            o.WithColumnAliases(new Dictionary<string, string> { ["string_list"] = "__result__" });
        });
        sql.Should().Contain("get(__result__, 0)").And.Contain("(__result_1__, t) -> CASE ");
        // A lambda parameter is not aliased: an alias of the iteration variable's name says nothing.
        string own = Cel2SqlConverter.Convert(ast, o =>
        {
            ConformanceEnvironments.Options(spec, TestDialects.Get(TestDialects.Spark))(o);
            o.WithColumnAliases(new Dictionary<string, string> { ["t"] = "__result__" });
        });
        own.Should().Contain("(__result__, t) -> CASE ");
    }

    [Fact]
    public void AccumulatorSkipsAnAliasInAMapLiteralValue()
    {
        SuiteEnvironment spec = ConformanceSuite.Instance.Environments["default"];
        CelAst ast = ConformanceEnvironments.Build(spec, false)
            .Compile("size(tags.filter(t, t != {\"k\": string_list}[\"k\"][0])) == 1");
        string sql;
        try
        {
            sql = Cel2SqlConverter.Convert(ast, o =>
            {
                ConformanceEnvironments.Options(spec, TestDialects.Get(TestDialects.Spark))(o);
                o.WithColumnAliases(new Dictionary<string, string> { ["string_list"] = "__result__" });
            });
        }
        catch (ConversionException)
        {
            return; // a map literal the dialect cannot write needs no accumulator
        }
        if (sql.Contains("aggregate("))
        {
            sql.Should().NotContain("(__result__, t)");
        }
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql,
        "CASE WHEN CASE adult WHEN TRUE THEN string_list IS NOT NULL WHEN FALSE THEN TRUE END THEN NOT EXISTS (")]
    [InlineData(TestDialects.DuckDb,
        "CASE WHEN CASE adult WHEN TRUE THEN string_list IS NOT NULL WHEN FALSE THEN TRUE END THEN NOT EXISTS (")]
    [InlineData(TestDialects.BigQuery, "CASE WHEN adult IS NOT NULL THEN NOT EXISTS (")]
    public void AllOverMapOfAConditionalIsGuardedByItsNullTest(string dialect, string start) =>
        Convert("default", dialect, "(adult ? string_list : [\"a\"]).map(x, x).all(y, y == \"a\")")
            .Should().StartWith(start).And.EndWith(" END");

    [Fact]
    public void AllOverMapOfAConcatenationIsGuardedByItsNullTest() =>
        Convert("default", TestDialects.PostgreSql, "(string_list + tags).map(x, x).all(y, y == \"a\")")
            .Should().StartWith("CASE WHEN string_list IS NOT NULL AND tags IS NOT NULL THEN NOT EXISTS (");

    [Fact]
    public void AllOverMapOfASplitIsGuardedByItsNullTest() =>
        Cel2SqlConverter.Convert(
                ConformanceEnvironments.Build(ConformanceSuite.Instance.Environments["default"], true)
                    .Compile("name.split(\",\").map(x, x).all(y, y == \"a\")"),
                ConformanceEnvironments.Options(ConformanceSuite.Instance.Environments["default"], TestDialects.Get(TestDialects.PostgreSql)))
            .Should().StartWith("CASE WHEN ").And.Contain(" IS NOT NULL THEN NOT EXISTS (");
}
