using AwesomeAssertions;
using Cel2Sql.Conformance;
using Cel2Sql.Dialects;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Missing keys and JSON null (conformance SPEC.md, "Missing keys and JSON null"), in the
/// positions the suite's cases do not reach: a condition is at the top only where nothing but
/// AND and OR stands above it; an operand of AND under NOT, and the condition of a conditional,
/// are not. The forms the suite asserts are checked there, on every dialect. The environments
/// are the suite's (<c>product</c>, <c>default</c>); IntegrationTests runs the same shapes on the
/// engines (MissingKeysIntegrationTest).
/// </summary>
public class Cel2SqlMissingKeysTest
{
    private const string OpenSearch = "OpenSearch";

    private static string Convert(string env, string cel, string dialect)
    {
        SuiteEnvironment spec = ConformanceSuite.Instance.Environments[env];
        IDialect d = dialect == OpenSearch ? new OpenSearchDialect() : TestDialects.Get(dialect);
        return Cel2SqlConverter.Convert(ConformanceEnvironments.Build(spec, false).Compile(cel),
            ConformanceEnvironments.Options(spec, d));
    }

    private static object[] Case(string env, string cel, string dialect, string expected) =>
        new object[] { env, cel, dialect, expected };

    private const string PgItems = "jsonb_array_elements(product.items) AS i";
    private const string MySqlItems = "JSON_TABLE(product.items, '$[*]' COLUMNS(value JSON PATH '$')) AS i";

    public static IEnumerable<object[]> Forms()
    {
        // At the top, == of a dyn value keeps its plain form, inside OR too.
        yield return Case("product", "product.metadata.brand == \"Acme\" || product.name == \"Thing\"", TestDialects.PostgreSql,
            "product.metadata->>'brand' = 'Acme' OR product.name = 'Thing'");
        // Under NOT, an operand of OR is not at the top.
        yield return Case("product", "!(product.metadata.brand == \"Acme\" || product.name == \"Thing\")", TestDialects.PostgreSql,
            "NOT (CASE WHEN jsonb_typeof(product.metadata->'brand') = 'null' THEN FALSE ELSE product.metadata->>'brand' = 'Acme' END"
            + " OR product.name IS NOT DISTINCT FROM 'Thing')");
        // all() over a list of objects is FALSE NOT IN wherever it is, the top included.
        yield return Case("product", "product.items.all(i, i.qty < 10) && product.price > 1.0", TestDialects.PostgreSql,
            "FALSE NOT IN (SELECT (i->>'qty')::numeric < 10 FROM " + PgItems + ") AND product.price > 1.0");
        yield return Case("product", "!product.items.all(i, i.qty < 10)", TestDialects.PostgreSql,
            "NOT (FALSE NOT IN (SELECT (i->>'qty')::numeric < 10 FROM " + PgItems + "))");
        // exists() under NOT but not directly, and as the condition of a conditional.
        yield return Case("product", "!(product.items.exists(i, i.qty > 5) && product.price > 1.0)", TestDialects.PostgreSql,
            "NOT (TRUE IN (SELECT (i->>'qty')::numeric > 5 FROM " + PgItems + ") AND product.price > 1.0)");
        yield return Case("product", "(product.items.exists(i, i.qty > 5) ? 1 : 0) == 1", TestDialects.PostgreSql,
            "(CASE TRUE IN (SELECT (i->>'qty')::numeric > 5 FROM " + PgItems + ") WHEN TRUE THEN 1 WHEN FALSE THEN 0 END) = 1");
        // MySQL: outside TRUE IN directly under NOT and FALSE NOT IN at the top, the any-of is
        // compared with TRUE (a semijoin over JSON_TABLE selects nothing on 8.0 and 8.4).
        yield return Case("product", "product.items.all(i, i.qty < 10) && product.price > 1.0", TestDialects.MySql,
            "FALSE NOT IN (SELECT (i.value->>'$.qty') + 0 < 10 FROM " + MySqlItems + ") AND product.price > 1.0");
        yield return Case("product", "!product.items.all(i, i.qty < 10)", TestDialects.MySql,
            "NOT ((FALSE NOT IN (SELECT (i.value->>'$.qty') + 0 < 10 FROM " + MySqlItems + ")) = TRUE)");
        yield return Case("product", "!(product.items.exists(i, i.qty > 5) && product.price > 1.0)", TestDialects.MySql,
            "NOT ((TRUE IN (SELECT (i.value->>'$.qty') + 0 > 5 FROM " + MySqlItems + ")) = TRUE AND product.price > 1.0)");
        yield return Case("product", "(product.items.exists(i, i.qty > 5) ? 1 : 0) == 1", TestDialects.MySql,
            "(CASE (TRUE IN (SELECT (i.value->>'$.qty') + 0 > 5 FROM " + MySqlItems + ")) = TRUE WHEN TRUE THEN 1 WHEN FALSE THEN 0 END) = 1");
        // A NOT below the top: only the operand of a NOT at the top takes the bare TRUE IN;
        // NOT NOT (TRUE IN (...)) is FALSE IN to MySQL's optimizer and selected nothing.
        yield return Case("product", "!(!product.items.exists(i, i.qty > 5))", TestDialects.MySql,
            "NOT NOT ((TRUE IN (SELECT (i.value->>'$.qty') + 0 > 5 FROM " + MySqlItems + ")) = TRUE)");
        yield return Case("product", "!(!product.items.all(i, i.qty < 10))", TestDialects.MySql,
            "NOT NOT ((FALSE NOT IN (SELECT (i.value->>'$.qty') + 0 < 10 FROM " + MySqlItems + ")) = TRUE)");
        yield return Case("product", "!(product.price > 1.0 && !product.items.exists(i, i.qty > 5))", TestDialects.MySql,
            "NOT (product.price > 1.0 AND NOT ((TRUE IN (SELECT (i.value->>'$.qty') + 0 > 5 FROM " + MySqlItems + ")) = TRUE))");
        yield return Case("product", "!(!product.items.exists(i, i.qty > 5))", TestDialects.PostgreSql,
            "NOT NOT (TRUE IN (SELECT (i->>'qty')::numeric > 5 FROM " + PgItems + "))");
        // Inside the CASE of a guarded list it is not compared.
        yield return Case("product", "product.metadata.variants.all(v, v.color != \"red\")", TestDialects.MySql,
            "CASE WHEN product.metadata->'$.variants' IS NOT NULL THEN FALSE NOT IN (SELECT CASE WHEN JSON_TYPE(v.value->'$.color') = 'NULL'"
            + " THEN TRUE ELSE v.value->>'$.color' != 'red' END FROM JSON_TABLE(product.metadata->>'$.variants', '$[*]'"
            + " COLUMNS(value JSON PATH '$')) AS v) END");
        // A dyn JSON value sought in a list of numbers is a number (SPEC.md, "JSON numbers").
        yield return Case("product", "!(product.metadata.delta in [3, 5])", TestDialects.PostgreSql,
            "NOT (CASE WHEN jsonb_typeof(product.metadata->'delta') = 'null' THEN FALSE ELSE (product.metadata->>'delta')::numeric = ANY(ARRAY[3, 5]) END)");
        yield return Case("product", "!(product.metadata.delta in [3, 5])", TestDialects.MySql,
            "NOT (CASE WHEN JSON_TYPE(product.metadata->'$.delta') = 'NULL' THEN FALSE ELSE (product.metadata->>'$.delta') + 0 MEMBER OF(JSON_ARRAY(3, 5)) END)");
        // A dyn value in [] away from the top: tested for JSON null, then guarded.
        yield return Case("product", "!(product.metadata.brand in [])", TestDialects.PostgreSql,
            "NOT (CASE WHEN jsonb_typeof(product.metadata->'brand') = 'null' THEN FALSE ELSE CASE WHEN product.metadata->>'brand' IS NOT NULL THEN FALSE END END)");
        // At the top it is the constant.
        yield return Case("product", "product.metadata.brand in [] || product.name == \"Thing\"", TestDialects.PostgreSql,
            "FALSE OR product.name = 'Thing'");
        // map() and filter() of [] are [], however they are chained.
        yield return Case("product", "[].map(x, x + \"a\").filter(y, y != \"b\").exists(z, z == product.name) || product.name == \"Thing\"",
            TestDialects.PostgreSql, "FALSE OR product.name = 'Thing'");
        // MySQL: a JSON value sought in a JSON list is MEMBER OF, NULL where it is missing.
        yield return Case("default", "page.title in doc.labels", TestDialects.MySql, "page->>'$.title' MEMBER OF(doc->'$.labels')");
        // OpenSearch: a value of a map<K, V> variable is indexed.
        yield return Case("default", "!(page.title in []) && age > 20", OpenSearch, "page.title IS NOT NULL AND age > 20");
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public void Converts(string env, string cel, string dialect, string expected) =>
        Convert(env, cel, dialect).Should().Be(expected);

    public static IEnumerable<object[]> OpenSearchFailures() => new[]
    {
        // A dyn value may be JSON null, which OpenSearch does not index.
        new object[] { "!(product.metadata.brand in [])" },
        new object[] { "!(product.metadata.brand == \"Acme\" || product.name == \"Thing\")" },
        new object[] { "product.metadata.brand != \"Acme\"" },
        // A missing list cannot be told from an empty one.
        new object[] { "!product.metadata.labels.exists(l, l == \"new\")" },
    };

    [Theory]
    [MemberData(nameof(OpenSearchFailures))]
    public void OpenSearchCannotTellJsonNullOrAMissingList(string cel)
    {
        Action convert = () => Convert("product", cel, OpenSearch);
        convert.Should().Throw<ConversionException>();
    }
}
