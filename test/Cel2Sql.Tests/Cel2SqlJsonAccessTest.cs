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
        .Build();

    public static IEnumerable<object[]> DuckDbCases()
    {
        // Bare: the left operand of a comparison that is the whole condition.
        yield return Case("page.title == \"test\"", "page->>'title' = 'test'");
        yield return Case("page[\"title\"] == \"test\"", "page->>'title' = 'test'");
        yield return Case("page.title != \"test\"", "page->>'title' != 'test'");
        // Bare: the left operand of a comparison that is a whole parenthesised group.
        yield return Case("!(page.title == \"test\")", "NOT (page->>'title' = 'test')");
        yield return Case("age > 30 && (page.title == \"a\" || page.title == \"b\")",
            "age > 30 AND ((page->>'title') = 'a' OR (page->>'title') = 'b')");
        // Parenthesised: something can precede it.
        yield return Case("age > 30 && page.title == \"test\"", "age > 30 AND (page->>'title') = 'test'");
        yield return Case("age > 30 && page[\"title\"] == \"test\"", "age > 30 AND (page->>'title') = 'test'");
        yield return Case("page.title == \"test\" || page.title == \"about\"",
            "(page->>'title') = 'test' OR (page->>'title') = 'about'");
        yield return Case("\"test\" == page.title", "'test' = (page->>'title')");
        yield return Case("page.title == \"test\" && age > 30", "(page->>'title') = 'test' AND age > 30");
        // A chain of two or more steps is always parenthesised: DuckDB 2.0 misreads the chain.
        yield return Case("meta.specs.color == \"red\"", "(meta->'specs'->>'color') = 'red'");
        yield return Case("age > 30 && meta.specs.color == \"red\"", "age > 30 AND (meta->'specs'->>'color') = 'red'");
        yield return Case("meta[\"specs\"][\"color\"] == \"red\"", "(meta->'specs'->>'color') = 'red'");
        // Other operators: bare only where the access begins the expression.
        yield return Case("page.title in [\"test\", \"about\"]", "page->>'title' = ANY(['test', 'about'])");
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
        // The value column of json_each is JSON; json_extract_string gives the element as text.
        yield return Case("\"x\" in doc.labels",
            "EXISTS (SELECT 1 FROM json_each(doc->'labels') WHERE json_extract_string(value, '$') = 'x')");
        yield return Case("age > 30 && \"x\" in doc.labels",
            "age > 30 AND EXISTS (SELECT 1 FROM json_each(doc->'labels') WHERE json_extract_string(value, '$') = 'x')");
        yield return Case("page.title in doc.labels",
            "EXISTS (SELECT 1 FROM json_each(doc->'labels') WHERE json_extract_string(value, '$') = (page->>'title'))");
    }

    private static object[] Case(string cel, string sql) => new object[] { cel, sql };

    [Theory]
    [MemberData(nameof(DuckDbCases))]
    public void DuckDb(string celExpr, string expectedSql)
    {
        Convert(celExpr, TestDialects.DuckDb).Should().Be(expectedSql, "CEL '{0}'", celExpr);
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

    public static IEnumerable<object[]> OtherDialectCases()
    {
        string[] expressions =
        {
            "age > 30 && page.title == \"test\"",
            "page.title == \"test\" || page.title == \"about\"",
            "\"test\" == page.title",
        };
        string[] dialects = { TestDialects.PostgreSql, TestDialects.MySql, TestDialects.Sqlite, TestDialects.BigQuery, TestDialects.Spark };
        foreach (string d in dialects)
            foreach (string cel in expressions)
                yield return new object[] { cel, d };
    }

    /// <summary>Only DuckDB parenthesises a JSON access: no other dialect's text has <c>(page-</c>.</summary>
    [Theory]
    [MemberData(nameof(OtherDialectCases))]
    public void OtherDialects_AreNotParenthesised(string celExpr, string dialectName)
    {
        Convert(celExpr, dialectName).Should().NotContain("(page-", "CEL '{0}' [{1}]", celExpr, dialectName);
    }

    [Fact]
    public void PostgreSql_IsUnchanged()
    {
        Convert("age > 30 && page.title == \"test\"", TestDialects.PostgreSql)
            .Should().Be("age > 30 AND page->>'title' = 'test'");
        Convert("\"test\" == page.title", TestDialects.PostgreSql).Should().Be("'test' = page->>'title'");
    }

    private static string Convert(string celExpr, string dialectName)
    {
        var ast = CelTestEnv.Compile(Env, celExpr);
        return Cel2SqlConverter.Convert(ast, o => o
            .WithDialect(TestDialects.Get(dialectName))
            .WithJsonVariables("page", "doc", "meta"));
    }
}
