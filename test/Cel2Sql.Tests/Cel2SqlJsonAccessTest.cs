using AwesomeAssertions;
using Cel2Sql.Cel;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// JSON access on flat JSON columns (<see cref="ConvertOptions.WithJsonVariables"/>), and where
/// DuckDB needs it in parentheses. Before DuckDB 2.0, <c>-&gt;</c> and <c>-&gt;&gt;</c> bind more
/// loosely than whatever stands to their left: <c>age &gt; 30 AND page-&gt;&gt;'title' = 'test'</c>
/// takes <c>age &gt; 30 AND page</c> as the left operand and fails. A single-step access is bare
/// only where nothing can precede it (the left operand of a comparison that is the whole
/// condition or a whole parenthesised group, or a function argument), and a chain of two or more
/// steps is always parenthesised (SPEC.md of the conformance suite, "JSON access on DuckDB").
/// The other dialects read every form correctly and are unchanged.
/// </summary>
public class Cel2SqlJsonAccessTest
{
    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddVariable("name", CelVarType.String)
        .AddVariable("age", CelVarType.Int)
        .AddVariable("page", CelVarType.Map(CelVarType.String, CelVarType.Dyn))
        .AddVariable("doc", CelVarType.Map(CelVarType.String, CelVarType.List(CelVarType.String)))
        .AddVariable("meta", CelVarType.Map(CelVarType.String, CelVarType.Map(CelVarType.String, CelVarType.String)))
        .AddVariable("counts", CelVarType.Map(CelVarType.String, CelVarType.Int))
        .Build();

    public static IEnumerable<object[]> DuckDbCases()
    {
        // The forms of conformance/cases/json.yaml (basic/field_select, json/json_access_*,
        // json/json_list_membership) are asserted there, on every dialect.

        // Bare: the left operand of a comparison that is the whole condition.
        yield return Case("page[\"title\"] == \"test\"", "page->>'title' = 'test'");
        // != of a dyn value is tested for JSON null first; the comparison is the ELSE, and
        // parenthesised (conformance SPEC.md, "Missing keys and JSON null").
        yield return Case("page.title != \"test\"",
            "CASE WHEN json_type(page->'title') = 'NULL' THEN TRUE ELSE (page->>'title') != 'test' END");
        // Bare: the left operand of a comparison that is a whole parenthesised group.
        yield return Case("age > 30 && (page.title == \"a\" || page.title == \"b\")",
            "age > 30 AND ((page->>'title') = 'a' OR (page->>'title') = 'b')");
        // Parenthesised: something can precede it.
        yield return Case("age > 30 && page[\"title\"] == \"test\"", "age > 30 AND (page->>'title') = 'test'");
        yield return Case("page.title == \"test\" && age > 30", "(page->>'title') = 'test' AND age > 30");
        // A chain of two or more steps is always parenthesised: DuckDB 2.0 misreads the chain.
        yield return Case("meta.specs.color == \"red\"", "(meta->'specs'->>'color') = 'red'");
        yield return Case("age > 30 && meta.specs.color == \"red\"", "age > 30 AND (meta->'specs'->>'color') = 'red'");
        yield return Case("meta[\"specs\"][\"color\"] == \"red\"", "(meta->'specs'->>'color') = 'red'");
        // Membership and string concatenation: always parenthesised (json/json_in_list,
        // json/json_string_concat_right), a chain only once.
        yield return Case("page.title in [\"test\", \"about\"]", "(page->>'title') = ANY(['test', 'about'])");
        yield return Case("meta.specs.color + \"!\" == \"red!\"", "(meta->'specs'->>'color') || '!' = 'red!'");
        yield return Case("\"!\" + meta.specs.color == \"!red\"", "'!' || (meta->'specs'->>'color') = '!red'");
        // Other operators: bare only where the access begins the expression.
        yield return Case("age > 30 && page.title in [\"test\", \"about\"]",
            "age > 30 AND (page->>'title') = ANY(['test', 'about'])");
        yield return Case("age > 30 && page.title.startsWith(\"te\")",
            "age > 30 AND (page->>'title') LIKE 'te%' ESCAPE '\\'");
        // A function argument begins its own expression.
        yield return Case("age > 30 && page.title.contains(\"es\")", "age > 30 AND CONTAINS(page->>'title', 'es')");
        // A numeric comparison casts the access, which is already in parentheses of its own.
        yield return Case("page.count > 5", "(page->>'count')::DOUBLE > 5");
        yield return Case("age > 30 && page.count > 5", "age > 30 AND (page->>'count')::DOUBLE > 5");
        yield return Case("5 < page.count", "5 < (page->>'count')::DOUBLE");
        // A comprehension over a JSON list casts it to VARCHAR[] (json/json_list_exists).
        // all() over a list read from a JSON key is guarded (json/json_dyn_list_all).
        yield return Case("age > 30 && doc.labels.all(l, l != \"x\")",
            "age > 30 AND CASE WHEN (doc->'labels') IS NOT NULL THEN NOT EXISTS (SELECT 1 FROM UNNEST(CAST(doc->'labels' AS VARCHAR[])) AS _t(l) WHERE NOT (l IS DISTINCT FROM 'x')) END");
        // The value column of json_each is JSON; json_extract_string gives the element as text.
        yield return Case("age > 30 && \"x\" in doc.labels",
            "age > 30 AND EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each(doc->'labels')) WHERE json_extract_string(\"$value\", '$') = 'x')");
        yield return Case("page.title in doc.labels",
            "EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each(doc->'labels')) WHERE json_extract_string(\"$value\", '$') = (page->>'title'))");
    }

    private static object[] Case(string cel, string sql) => new object[] { cel, sql };

    [Theory]
    [MemberData(nameof(DuckDbCases))]
    public void DuckDb(string celExpr, string expectedSql)
    {
        Convert(celExpr, TestDialects.DuckDb).Should().Be(expectedSql, "CEL '{0}'", celExpr);
    }

    /// <summary>
    /// PostgreSQL gives <c>||</c> and <c>-&gt;&gt;</c> the same precedence: a JSON access on the
    /// right of <c>||</c> is parenthesised (json/json_string_concat_left), a chain too.
    /// </summary>
    [Theory]
    [InlineData("\"x\" + meta.specs.color == \"xred\"", "'x' || (meta->'specs'->>'color') = 'xred'")]
    [InlineData("name + meta.k.v == \"ab\"", "name || (meta->'k'->>'v') = 'ab'")]
    [InlineData("meta.k.v + name == \"ab\"", "meta->'k'->>'v' || name = 'ab'")]
    public void PostgreSql_ConcatRightOperand(string celExpr, string expectedSql)
    {
        Convert(celExpr, TestDialects.PostgreSql).Should().Be(expectedSql, "CEL '{0}'", celExpr);
    }

    [Fact]
    public void DuckDb_Parameterized()
    {
        var ast = CelTestEnv.Compile(Env, "age > 30 && page.title == \"test\"");
        var result = Cel2SqlConverter.ConvertParameterized(ast, o => o
            .WithDialect(TestDialects.Get(TestDialects.DuckDb))
            .WithJsonVariables("page", "doc"));
        result.Sql.Should().Be("age > $1 AND (page->>'title') = $2");
        result.Parameters.Should().Equal(30L, "test");
    }

    private static string Convert(string celExpr, string dialectName)
    {
        var ast = CelTestEnv.Compile(Env, celExpr);
        return Cel2SqlConverter.Convert(ast, o => o
            .WithDialect(TestDialects.Get(dialectName))
            .WithJsonVariables("page", "doc", "meta", "counts"));
    }

    /// <summary>
    /// A JSON number (conformance SPEC.md, "JSON numbers") in places the suite does not
    /// cover: as an operand of *, % and unary minus, where the form is parenthesised on every
    /// dialect (the (x) + 0 form of MySQL, SQLite and Spark needs it); through a map index; and a
    /// dyn JSON value compared with a number on BigQuery, which has no :: cast.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.MySql, "counts.a * 2 == 4", "((counts->>'$.a') + 0) * 2 = 4")]
    [InlineData(TestDialects.Sqlite, "-counts.a == 3", "-((json_extract(counts, '$.a')) + 0) = 3")]
    [InlineData(TestDialects.Spark, "counts.a % 2 == 1", "MOD(CAST(get_json_object(counts, '$.a') AS BIGINT), 2) = 1")]
    [InlineData(TestDialects.MySql, "2 * counts.a + 1 == 5", "2 * ((counts->>'$.a') + 0) + 1 = 5")]
    [InlineData(TestDialects.PostgreSql, "counts.a * 2 == 4", "((counts->>'a')::numeric) * 2 = 4")]
    [InlineData(TestDialects.DuckDb, "-counts.a == 3", "-((counts->>'a')::DOUBLE) = 3")]
    [InlineData(TestDialects.BigQuery, "counts.a % 2 == 1", "MOD(CAST(JSON_VALUE(counts, '$.a') AS INT64), 2) = 1")]
    [InlineData(TestDialects.PostgreSql, "counts[\"a\"] + 1 == 2", "(counts->>'a')::numeric + 1 = 2")]
    [InlineData(TestDialects.DuckDb, "age > 30 && counts.a == 1", "age > 30 AND (counts->>'a')::DOUBLE = 1")]
    [InlineData(TestDialects.BigQuery, "page.count > 5", "CAST(JSON_VALUE(page, '$.count') AS FLOAT64) > 5")]
    [InlineData(TestDialects.BigQuery, "counts.a - 1 == 0", "CAST(JSON_VALUE(counts, '$.a') AS FLOAT64) - 1 = 0")]
    public void JsonNumbers(string dialect, string celExpr, string expectedSql)
    {
        Convert(celExpr, dialect).Should().Be(expectedSql, "CEL '{0}'", celExpr);
    }

    /// <summary>
    /// A JSON value whose CEL type is dyn as an operand of arithmetic with a number, outside a
    /// comprehension (the suite covers fields of comprehension elements): the number says that
    /// it is one, and it is written in the numeric form, parenthesised under * and /
    /// (conformance SPEC.md, "JSON numbers"). Uncast, page->>'count' * 1.5 is
    /// page->>('count' * 1.5) on PostgreSQL. CEL negates only a number, so a negated dyn JSON
    /// value is one too.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "page.count * 1.5 > 3.5", "((page->>'count')::numeric) * 1.5 > 3.5")]
    [InlineData(TestDialects.PostgreSql, "2.5 / page.count < 1.5", "2.5 / ((page->>'count')::numeric) < 1.5")]
    [InlineData(TestDialects.PostgreSql, "page.count + 1.5 == 3.5", "(page->>'count')::numeric + 1.5 = 3.5")]
    [InlineData(TestDialects.PostgreSql, "-page.count < 0.5", "-((page->>'count')::numeric) < 0.5")]
    [InlineData(TestDialects.MySql, "page.count * 1.5 > 3.5", "((page->>'$.count') + 0) * 1.5 > 3.5")]
    [InlineData(TestDialects.MySql, "page.count - 1.5 > 3.5", "(page->>'$.count') + 0 - 1.5 > 3.5")]
    [InlineData(TestDialects.Sqlite, "page.count * 2.5 > 5.5", "((json_extract(page, '$.count')) + 0) * 2.5 > 5.5")]
    [InlineData(TestDialects.DuckDb, "page.count * 1.5 > 3.5", "((page->>'count')::DOUBLE) * 1.5 > 3.5")]
    [InlineData(TestDialects.BigQuery, "page.count * 1.5 > 3.5", "(CAST(JSON_VALUE(page, '$.count') AS FLOAT64)) * 1.5 > 3.5")]
    [InlineData(TestDialects.Spark, "page.count / 2.5 > 1.5", "((get_json_object(page, '$.count')) + 0) / 2.5 > 1.5")]
    public void DynJsonArithmetic(string dialect, string celExpr, string expectedSql)
    {
        Convert(celExpr, dialect).Should().Be(expectedSql, "CEL '{0}'", celExpr);
    }

    [Fact]
    public void DynJsonArithmetic_Parameterized()
    {
        var ast = CelTestEnv.Compile(Env, "page.count * 1.5 > 3.5");
        var result = Cel2SqlConverter.ConvertParameterized(ast, o => o
            .WithDialect(TestDialects.Get(TestDialects.PostgreSql))
            .WithJsonVariables("page"));
        result.Sql.Should().Be("((page->>'count')::numeric) * $1 > $2");
        result.Parameters.Should().Equal(1.5, 3.5);
    }
}
