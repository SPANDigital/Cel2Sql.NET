using AwesomeAssertions;
using Cel2Sql.Conformance;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.32.0 rule "JSON key chains" (SPEC.md) that the suite's
/// cases do not reach: a string-literal index on a JSON value is the field of that name, so a
/// chain in any mix of the two forms gives exactly the SQL of the field chain, or fails as it
/// does, on every dialect and in every context. tree is a dyn JSON variable; product.tree and
/// product.metadata are jsonb columns, product.tree_json and product.attributes json columns.
/// </summary>
public class Cel2SqlConformanceV032FormsTest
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

    /// <summary>A key chain and the field chain with the same keys, in contexts beyond the suite's cases.</summary>
    private static readonly (string Index, string Field)[] Pairs =
    {
        // numeric comparison on schema columns, json and jsonb
        ("product.tree[\"a\"].n > 4", "product.tree.a.n > 4"),
        ("product.tree_json[\"a\"][\"n\"] >= 4", "product.tree_json.a.n >= 4"),
        ("product.metadata[\"specs\"][\"weight\"] < 2.5", "product.metadata.specs.weight < 2.5"),
        // the JSON null test, one step and mixed, json and jsonb
        ("product.attributes[\"specs\"].lateral != \"no\"", "product.attributes.specs.lateral != \"no\""),
        ("!(product.tree_json.a[\"c\"][\"d\"] == \"deep\")", "!(product.tree_json.a.c.d == \"deep\")"),
        ("tree[\"a\"].c[\"d\"] != \"deep\"", "tree.a.c.d != \"deep\""),
        // size(), in and comprehensions over schema columns
        ("size(product.tree[\"a\"].labels) > 1", "size(product.tree.a.labels) > 1"),
        ("size(product.tree_json[\"a\"][\"labels\"]) > 1", "size(product.tree_json.a.labels) > 1"),
        ("\"p\" in product.tree[\"a\"][\"labels\"]", "\"p\" in product.tree.a.labels"),
        ("!(\"p\" in product.tree_json[\"a\"].labels)", "!(\"p\" in product.tree_json.a.labels)"),
        ("product.tree_json[\"a\"].labels.all(l, l != \"z\")", "product.tree_json.a.labels.all(l, l != \"z\")"),
        ("product.tree[\"a\"][\"labels\"].exists(l, l == \"p\")", "product.tree.a.labels.exists(l, l == \"p\")"),
        // a list index after the chain, and a chain after a list index
        ("product.tree_json[\"a\"][\"labels\"][0] == \"p\"", "product.tree_json.a.labels[0] == \"p\""),
        ("tree.rows[0][\"a\"][\"b\"] == \"x\"", "tree.rows[0].a.b == \"x\""),
        // string functions and concatenation
        ("product.tree_json[\"a\"].c[\"d\"].startsWith(\"de\")", "product.tree_json.a.c.d.startsWith(\"de\")"),
        ("tree[\"a\"][\"b\"] + \"y\" == \"xy\"", "tree.a.b + \"y\" == \"xy\""),
        ("tree[\"a\"][\"b\"].contains(\"x\")", "tree.a.b.contains(\"x\")"),
        // has() ends in a field
        ("has(product.tree_json[\"a\"][\"c\"].d)", "has(product.tree_json.a.c.d)"),
        ("has(product.metadata[\"specs\"].color)", "has(product.metadata.specs.color)"),
        // an iteration variable named as the JSON variable hides it only inside its scope
        ("tree[\"a\"][\"labels\"].exists(tree, tree == \"p\")", "tree.a.labels.exists(tree, tree == \"p\")"),
        // the element of a comprehension over a JSON array of objects
        ("tree.a.objs.exists(o, o[\"k\"] == \"v\")", "tree.a.objs.exists(o, o.k == \"v\")"),
        // a key that is not a plain name fails as the field would
        ("product.tree[\"a\"][\"b c\"] == \"x\"", "product.tree.a[\"b c\"] == \"x\""),
    };

    [Theory]
    [MemberData(nameof(PairsByDialect))]
    public void AKeyChainIsTheFieldChain(string dialect, string index, string field)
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
    /// The field chain itself in these forms: a dyn value's list is read as JSON at every step
    /// (PostgreSQL "function jsonb_array_elements_text(text) does not exist" for ->>), and
    /// functions follow the root column, json or jsonb.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "\"q\" in tree.a.labels",
        "CASE jsonb_typeof(tree->'a'->'labels') WHEN 'array' THEN 'q' = ANY(ARRAY(SELECT jsonb_array_elements_text(tree->'a'->'labels'))) WHEN 'object' THEN tree->'a'->'labels'->'q' IS NOT NULL END")]
    [InlineData(TestDialects.MySql, "\"q\" in tree.a.labels",
        "CASE JSON_TYPE(tree->'$.a.labels') WHEN 'ARRAY' THEN JSON_OVERLAPS(JSON_ARRAY('q'), tree->'$.a.labels') WHEN 'OBJECT' THEN 'q' MEMBER OF(JSON_KEYS(tree->'$.a.labels')) END")]
    [InlineData(TestDialects.DuckDb, "\"q\" in tree[\"a\"][\"labels\"]",
        "CASE json_type((tree->'a'->'labels')) WHEN 'ARRAY' THEN EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each((tree->'a'->'labels'))) WHERE json_extract_string(\"$value\", '$') = 'q') WHEN 'OBJECT' THEN list_contains(json_keys((tree->'a'->'labels')), 'q') END")]
    [InlineData(TestDialects.BigQuery, "\"q\" in tree[\"a\"].labels",
        "CASE JSON_TYPE(JSON_QUERY(JSON_QUERY(tree, '$.a'), '$.labels')) WHEN 'array' THEN 'q' IN UNNEST(JSON_VALUE_ARRAY(JSON_QUERY(JSON_QUERY(tree, '$.a'), '$.labels'))) WHEN 'object' THEN JSON_QUERY(JSON_QUERY(tree, '$.a'), '$.labels')['q'] IS NOT NULL END")]
    [InlineData(TestDialects.PostgreSql, "product.tree_json[\"a\"].labels.exists(l, l == \"p\")",
        "EXISTS (SELECT 1 FROM json_array_elements_text(product.tree_json->'a'->'labels') AS l(l) WHERE l = 'p')")]
    [InlineData(TestDialects.PostgreSql, "size(product.tree_json[\"a\"][\"labels\"]) > 0",
        "json_array_length(product.tree_json->'a'->'labels') > 0")]
    [InlineData(TestDialects.PostgreSql, "product.tree[\"a\"].c.d == \"deep\"",
        "product.tree->'a'->'c'->>'d' = 'deep'")]
    [InlineData(TestDialects.PostgreSql, "tree[\"a\"][\"labels\"].exists(tree, tree == \"p\")",
        "EXISTS (SELECT 1 FROM jsonb_array_elements_text(tree->'a'->'labels') AS tree(tree) WHERE tree = 'p')")]
    public void TheChainIsWrittenAsTheFieldChain(string dialect, string cel, string expected)
    {
        Convert(cel, dialect).Should().Be(expected);
    }
}
