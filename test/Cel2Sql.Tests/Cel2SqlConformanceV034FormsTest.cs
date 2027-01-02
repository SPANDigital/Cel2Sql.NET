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

    /// <summary>As <see cref="Convert"/>, in the default environment with more string variables (columns) and a depth limit.</summary>
    private static string ConvertWith(string cel, string dialect, string[] columns, int? maxDepth = null, bool parameterized = false, bool strings = false)
    {
        var env = new SuiteEnvironment
        {
            Dataset = Default.Dataset,
            Variables = new Dictionary<string, string>(Default.Variables),
            Functions = Default.Functions,
        };
        foreach (string c in columns) env.Variables[c] = "string";
        try
        {
            CelAst ast = ConformanceEnvironments.Build(env, strings).Compile(cel);
            Action<ConvertOptions> baseOptions = ConformanceEnvironments.Options(env, DialectOf(dialect));
            Action<ConvertOptions> options = o =>
            {
                baseOptions(o);
                if (maxDepth is int d) o.WithMaxDepth(d);
            };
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
    [InlineData(TestDialects.Sqlite, "\"title\" in page", "CASE WHEN json_type(page) = 'object' THEN EXISTS (SELECT 1 FROM (SELECT key AS \"$key\" FROM json_each(page)) WHERE \"$key\" = 'title') END")]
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
        "EXISTS (SELECT 1 FROM jsonb_array_elements(tree->'rows') AS r(r) WHERE CASE jsonb_typeof(r->'a') WHEN 'array' THEN 'q' = ANY(ARRAY(SELECT jsonb_array_elements_text(r->'a'))) WHEN 'object' THEN r->'a'->'q' IS NOT NULL END)")]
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
    // From v0.35.0 an index that is a double or dyn() of an int, and an index read from JSON
    // through another computed index, are read (conformance SPEC.md, "Computed list indexes").
    [InlineData("tree.labels[double(age)] == \"x\"",
        "CASE WHEN jsonb_typeof(tree->'labels') = 'array' THEN tree->'labels'->>(CASE WHEN CAST(age AS DOUBLE PRECISION) BETWEEN 0 AND 2147483647 AND CAST(age AS DOUBLE PRECISION) = FLOOR(CAST(age AS DOUBLE PRECISION)) THEN CAST(CAST(age AS DOUBLE PRECISION) AS INTEGER) END) END = 'x'")]
    [InlineData("tree.labels[dyn(age)] == \"x\"",
        "CASE WHEN jsonb_typeof(tree->'labels') = 'array' THEN tree->'labels'->>(CASE WHEN age BETWEEN 0 AND 2147483647 THEN CAST(age AS INTEGER) END) END = 'x'")]
    public void AComputedIndexOfADoubleOrOfDynIsRead(string cel, string expected)
    {
        Convert(cel, TestDialects.PostgreSql).Should().Be(expected);
        foreach (string dialect in AllDialects.Where(d => d != "OpenSearch"))
        {
            Convert(cel, dialect).Should().NotStartWith("ERR", "{0} on {1}", cel, dialect);
        }
    }

    [Fact]
    public void AnIndexReadThroughAComputedIndexIsReadButOnSpark()
    {
        const string cel = "tree.rows[tree.rows[tree.n].m].a == \"x\"";
        foreach (string dialect in AllDialects.Where(d => d != "OpenSearch" && d != TestDialects.Spark))
        {
            Convert(cel, dialect).Should().NotStartWith("ERR", "{0} on {1}", cel, dialect);
        }
        Convert(cel, TestDialects.Spark).Should().Be("ERR " + ErrorMessages.UnsupportedDialectFeature);
    }

    [Fact]
    public void ANegativeIndexIntoANativeListReadsNothing()
    {
        // From v0.35.0 (conformance SPEC.md, "List indexes that read nothing").
        foreach (string dialect in AllDialects.Where(d => d != "OpenSearch"))
        {
            Convert("string_list[-1] == \"x\"", dialect).Should().Be("NULL = 'x'");
        }
    }

    [Theory]
    [InlineData("tree.rows[age].a == \"x\"", "tree[\"rows\"][age][\"a\"] == \"x\"")]
    [InlineData("\"q\" in tree.a.labels", "\"q\" in tree[\"a\"][\"labels\"]")]
    [InlineData("!(\"q\" in tree.rows[0].a)", "!(\"q\" in tree[\"rows\"][0][\"a\"])")]
    [InlineData("tree.labels[tree.n] != \"x\"", "tree[\"labels\"][tree[\"n\"]] != \"x\"")]
    [InlineData("tree.labels[-1] != \"x\"", "tree[\"labels\"][-1] != \"x\"")]
    [InlineData("has(tree.rows[age].a.b)", "has(tree[\"rows\"][age][\"a\"].b)")]
    // An index read from JSON by key, and the keys after it.
    [InlineData("tree.rows[tree.n].a.b == \"x\"", "tree.rows[tree[\"n\"]][\"a\"][\"b\"] == \"x\"")]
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

    // --- Review follow-ups ---------------------------------------------------------------------

    [Theory]
    // A computed index that is a JSON value of a typed map takes the JSON number test: its text
    // is never compared with the bounds (PostgreSQL "operator does not exist: text >= integer").
    [InlineData(TestDialects.PostgreSql, "tree.labels[string_int_map[\"one\"]] == \"x\"",
        "CASE WHEN jsonb_typeof(tree->'labels') = 'array' THEN tree->'labels'->>(CASE WHEN jsonb_typeof(string_int_map->'one') = 'number' THEN CASE WHEN (string_int_map->>'one')::numeric BETWEEN 0 AND 2147483647 AND (string_int_map->>'one')::numeric = FLOOR((string_int_map->>'one')::numeric) THEN CAST((string_int_map->>'one')::numeric AS INTEGER) END END) END = 'x'")]
    [InlineData(TestDialects.BigQuery, "tree.labels[string_int_map.one] == \"x\"",
        "JSON_VALUE(JSON_QUERY_ARRAY(tree, '$.labels')[SAFE_OFFSET(CASE WHEN JSON_TYPE(JSON_QUERY(string_int_map, '$.one')) = 'number' THEN CASE WHEN CAST(JSON_VALUE(string_int_map, '$.one') AS FLOAT64) BETWEEN 0 AND 2147483647 AND CAST(JSON_VALUE(string_int_map, '$.one') AS FLOAT64) = FLOOR(CAST(JSON_VALUE(string_int_map, '$.one') AS FLOAT64)) THEN CAST(CAST(JSON_VALUE(string_int_map, '$.one') AS FLOAT64) AS INT64) END END)]) = 'x'")]
    // An int index that reads JSON is written in its numeric form, not as text of the outer read.
    [InlineData(TestDialects.PostgreSql, "tree.labels[nums_doc.nums[0]] == \"x\"",
        "CASE WHEN jsonb_typeof(tree->'labels') = 'array' THEN tree->'labels'->>(CASE WHEN jsonb_typeof(CASE WHEN jsonb_typeof(nums_doc->'nums') = 'array' THEN nums_doc->'nums'->0 END) = 'number' THEN CASE WHEN ((CASE WHEN jsonb_typeof(nums_doc->'nums') = 'array' THEN nums_doc->'nums'->0 END) #>> '{}')::numeric BETWEEN 0 AND 2147483647 AND ((CASE WHEN jsonb_typeof(nums_doc->'nums') = 'array' THEN nums_doc->'nums'->0 END) #>> '{}')::numeric = FLOOR(((CASE WHEN jsonb_typeof(nums_doc->'nums') = 'array' THEN nums_doc->'nums'->0 END) #>> '{}')::numeric) THEN CAST(((CASE WHEN jsonb_typeof(nums_doc->'nums') = 'array' THEN nums_doc->'nums'->0 END) #>> '{}')::numeric AS INTEGER) END END) END = 'x'")]
    // Membership in the loop element itself: the element stays JSON and takes the dyn CASE;
    // SQLite dispatches on the element's json_each type.
    [InlineData(TestDialects.PostgreSql, "tree.rows.exists(r, \"q\" in r)",
        "EXISTS (SELECT 1 FROM jsonb_array_elements(tree->'rows') AS r(r) WHERE CASE jsonb_typeof(r) WHEN 'array' THEN 'q' = ANY(ARRAY(SELECT jsonb_array_elements_text(r))) WHEN 'object' THEN r->'q' IS NOT NULL END)")]
    [InlineData(TestDialects.Sqlite, "tree.rows.exists(r, \"q\" in r)",
        "EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(json_extract(tree, '$.rows'))) AS r WHERE CASE r.\"$type\" WHEN 'array' THEN EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each(r.\"$value\")) WHERE \"$value\" = 'q') WHEN 'object' THEN EXISTS (SELECT 1 FROM (SELECT key AS \"$key\" FROM json_each(r.\"$value\")) WHERE \"$key\" = 'q') END)")]
    [InlineData(TestDialects.MySql, "tree.rows.exists(r, \"q\" in r)",
        "(SELECT COUNT(*) FROM JSON_TABLE(tree->>'$.rows', '$[*]' COLUMNS(`$value` JSON PATH '$')) AS r WHERE CASE JSON_TYPE(r.`$value`) WHEN 'ARRAY' THEN JSON_OVERLAPS(JSON_ARRAY('q'), r.`$value`) WHEN 'OBJECT' THEN 'q' MEMBER OF(JSON_KEYS(r.`$value`)) END) > 0")]
    [InlineData(TestDialects.Sqlite, "tree.rows.exists(r, has(r.a) || \"a\" in r)",
        "EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(json_extract(tree, '$.rows'))) AS r WHERE CASE WHEN r.\"$type\" = 'object' THEN json_type(r.\"$value\", '$.a') IS NOT NULL END OR CASE r.\"$type\" WHEN 'array' THEN EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each(r.\"$value\")) WHERE \"$value\" = 'a') WHEN 'object' THEN EXISTS (SELECT 1 FROM (SELECT key AS \"$key\" FROM json_each(r.\"$value\")) WHERE \"$key\" = 'a') END)")]
    // A path below the element keeps the v0.34.0 form (loop_tree_in_field_field).
    [InlineData(TestDialects.Sqlite, "tree.rows.exists(r, \"q\" in r.a)",
        "EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(json_extract(tree, '$.rows'))) AS r WHERE CASE json_type(r.\"$value\", '$.a') WHEN 'array' THEN EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each(json_extract(r.\"$value\", '$.a'))) WHERE \"$value\" = 'q') WHEN 'object' THEN EXISTS (SELECT 1 FROM (SELECT key AS \"$key\" FROM json_each(json_extract(r.\"$value\", '$.a'))) WHERE \"$key\" = 'q') END)")]
    // A key sought that is an expression: parenthesized where an operator could bind to the JSON read.
    [InlineData(TestDialects.PostgreSql, "(name + \"x\") in page", "CASE WHEN jsonb_typeof(page) = 'object' THEN page->(name || 'x') IS NOT NULL END")]
    [InlineData(TestDialects.Sqlite, "(name + \"x\") in page", "CASE WHEN json_type(page) = 'object' THEN EXISTS (SELECT 1 FROM (SELECT key AS \"$key\" FROM json_each(page)) WHERE \"$key\" = name || 'x') END")]
    [InlineData(TestDialects.MySql, "(name + \"x\") in page", "CASE WHEN JSON_TYPE(page) = 'OBJECT' THEN CONCAT(name, 'x') MEMBER OF(JSON_KEYS(page)) END")]
    [InlineData(TestDialects.PostgreSql, "name in page", "CASE WHEN jsonb_typeof(page) = 'object' THEN page->name IS NOT NULL END")]
    // A JSON loop element used as a string is read as text (jsonb = 'x' fails on PostgreSQL).
    [InlineData(TestDialects.PostgreSql, "tree.rows.exists(r, r == \"x\" || \"q\" in r)",
        "EXISTS (SELECT 1 FROM jsonb_array_elements(tree->'rows') AS r(r) WHERE CASE WHEN jsonb_typeof(r) = 'string' THEN (r #>> '{}') = 'x' ELSE FALSE END OR CASE jsonb_typeof(r) WHEN 'array' THEN 'q' = ANY(ARRAY(SELECT jsonb_array_elements_text(r))) WHEN 'object' THEN r->'q' IS NOT NULL END)")]
    [InlineData(TestDialects.DuckDb, "tree.rows.exists(r, r.startsWith(\"x\") || has(r.a))",
        "EXISTS (SELECT 1 FROM UNNEST(CAST(tree->'rows' AS JSON[])) AS _t(r) WHERE (r->>'$') LIKE 'x%' ESCAPE '\\' OR json_exists(r, '$.a'))")]
    [InlineData(TestDialects.MySql, "tree.rows.exists(r, r == name || has(r.a))",
        "(SELECT COUNT(*) FROM JSON_TABLE(tree->>'$.rows', '$[*]' COLUMNS(`$value` JSON PATH '$')) AS r WHERE CASE WHEN JSON_TYPE(r.`$value`) = 'STRING' THEN JSON_UNQUOTE(r.`$value`) = name ELSE FALSE END OR JSON_CONTAINS_PATH(r.`$value`, 'one', '$.a')) > 0")]
    [InlineData(TestDialects.BigQuery, "tree.rows.exists(r, r == \"x\" || \"q\" in r)",
        "EXISTS (SELECT 1 FROM UNNEST(JSON_QUERY_ARRAY(JSON_QUERY(tree, '$.rows'))) AS r WHERE CASE WHEN JSON_TYPE(r) = 'string' THEN JSON_VALUE(r) = 'x' ELSE FALSE END OR CASE JSON_TYPE(r) WHEN 'array' THEN 'q' IN UNNEST(JSON_VALUE_ARRAY(r)) WHEN 'object' THEN r['q'] IS NOT NULL END)")]
    public void TheReviewFormIs(string dialect, string cel, string expected)
    {
        Convert(cel, dialect).Should().Be(expected);
    }

    [Theory]
    [InlineData(TestDialects.Sqlite, "key in tree",
        "CASE json_type(tree) WHEN 'array' THEN EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(tree)) WHERE \"$type\" IN ('text', 'null') AND \"$value\" IS key) WHEN 'object' THEN EXISTS (SELECT 1 FROM (SELECT key AS \"$key\" FROM json_each(tree)) WHERE \"$key\" = key) END")]
    [InlineData(TestDialects.Sqlite, "value in page", "CASE WHEN json_type(page) = 'object' THEN EXISTS (SELECT 1 FROM (SELECT key AS \"$key\" FROM json_each(page)) WHERE \"$key\" = value) END")]
    [InlineData(TestDialects.Sqlite, "value in doc.labels", "COALESCE(value IN (SELECT value FROM json_each(json_extract(doc, '$.labels')) WHERE value IS NOT NULL), FALSE)")]
    [InlineData(TestDialects.DuckDb, "key in tree",
        "CASE json_type(tree) WHEN 'ARRAY' THEN EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each(tree)) WHERE json_type(\"$value\") IN ('VARCHAR', 'NULL') AND json_extract_string(\"$value\", '$') IS NOT DISTINCT FROM key) WHEN 'OBJECT' THEN list_contains(json_keys(tree), key) END")]
    [InlineData(TestDialects.DuckDb, "value in doc.labels",
        "COALESCE(value IN (SELECT json_extract_string(value, '$') FROM json_each(doc->'labels') WHERE json_extract_string(value, '$') IS NOT NULL), FALSE)")]
    [InlineData(TestDialects.PostgreSql, "key in tree",
        "CASE jsonb_typeof(tree) WHEN 'array' THEN tree @> jsonb_build_array(key) WHEN 'object' THEN tree->key IS NOT NULL END")]
    [InlineData(TestDialects.BigQuery, "value in page", "CASE WHEN JSON_TYPE(page) = 'object' THEN page[value] IS NOT NULL END")]
    [InlineData(TestDialects.Spark, "value in page", "map_contains_key(from_json(page, 'MAP<STRING, STRING>'), value)")]
    [InlineData(TestDialects.MySql, "value in doc.labels", "JSON_OVERLAPS(JSON_ARRAY(value), doc->'$.labels')")]
    [InlineData(TestDialects.MySql, "value in tree",
        "CASE JSON_TYPE(tree) WHEN 'ARRAY' THEN JSON_OVERLAPS(JSON_ARRAY(value), tree) WHEN 'OBJECT' THEN value MEMBER OF(JSON_KEYS(tree)) END")]
    public void AColumnSoughtIsNotTakenForASubquerysColumn(string dialect, string cel, string expected)
    {
        // A column named key or value is written outside the json_each subquery, whose key and
        // value would otherwise hide it (WHERE key = key).
        ConvertWith(cel, dialect, new[] { "key", "value" }).Should().Be(expected);
        ConvertWith(cel, dialect, new[] { "key", "value" }, parameterized: true).Should().Be(expected);
    }

    [Theory]
    // A NULL column sought is in no list and no object's keys: FALSE, not NULL, under NOT.
    [InlineData(TestDialects.Sqlite, "!(key in tree)",
        "NOT (CASE json_type(tree) WHEN 'array' THEN EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(tree)) WHERE \"$type\" IN ('text', 'null') AND \"$value\" IS key) WHEN 'object' THEN EXISTS (SELECT 1 FROM (SELECT key AS \"$key\" FROM json_each(tree)) WHERE \"$key\" = key) END)")]
    [InlineData(TestDialects.DuckDb, "!(key in tree)",
        "NOT (CASE json_type(tree) WHEN 'ARRAY' THEN EXISTS (SELECT 1 FROM (SELECT value AS \"$value\" FROM json_each(tree)) WHERE json_type(\"$value\") IN ('VARCHAR', 'NULL') AND json_extract_string(\"$value\", '$') IS NOT DISTINCT FROM key) WHEN 'OBJECT' THEN CASE WHEN key IS NULL THEN FALSE ELSE list_contains(json_keys(tree), key) END END)")]
    [InlineData(TestDialects.Sqlite, "!(value in doc.labels)",
        "NOT (CASE WHEN json_extract(doc, '$.labels') IS NOT NULL THEN COALESCE(value IN (SELECT value FROM json_each(json_extract(doc, '$.labels')) WHERE value IS NOT NULL), FALSE) END)")]
    // A method on a bare column is written outside the subquery too.
    [InlineData(TestDialects.Sqlite, "key.lowerAscii() in page", "CASE WHEN json_type(page) = 'object' THEN EXISTS (SELECT 1 FROM (SELECT key AS \"$key\" FROM json_each(page)) WHERE \"$key\" = LOWER(key)) END")]
    [InlineData(TestDialects.DuckDb, "value.lowerAscii() in tree.labels",
        "CASE json_type(tree->'labels') WHEN 'ARRAY' THEN LOWER(value) IN (SELECT json_extract_string(value, '$') FROM json_each(tree->'labels') WHERE json_extract_string(value, '$') IS NOT NULL) WHEN 'OBJECT' THEN list_contains(json_keys(tree->'labels'), LOWER(value)) END")]
    // A value sought that is read from JSON: the CASE follows the JSON value sought in, and a
    // missing value sought stays NULL.
    [InlineData(TestDialects.PostgreSql, "tree.k in tree.o",
        "CASE jsonb_typeof(tree->'o') WHEN 'array' THEN tree->>'k' = ANY(ARRAY(SELECT jsonb_array_elements_text(tree->'o'))) WHEN 'object' THEN tree->'o'->(tree->>'k') IS NOT NULL END")]
    [InlineData(TestDialects.Sqlite, "tree.k in tree.o",
        "CASE json_type(tree, '$.o') WHEN 'array' THEN json_extract(tree, '$.k') IN (SELECT value FROM json_each(json_extract(tree, '$.o')) WHERE value IS NOT NULL) WHEN 'object' THEN EXISTS (SELECT 1 FROM (SELECT key AS \"$key\" FROM json_each(json_extract(tree, '$.o'))) WHERE \"$key\" = json_extract(tree, '$.k')) END")]
    [InlineData(TestDialects.MySql, "tree.k in tree.o",
        "CASE JSON_TYPE(tree->'$.o') WHEN 'ARRAY' THEN tree->>'$.k' MEMBER OF(tree->'$.o') WHEN 'OBJECT' THEN tree->>'$.k' MEMBER OF(JSON_KEYS(tree->'$.o')) END")]
    [InlineData(TestDialects.DuckDb, "page.title in tree",
        "CASE json_type(tree) WHEN 'ARRAY' THEN (page->>'title') IN (SELECT json_extract_string(value, '$') FROM json_each(tree) WHERE json_extract_string(value, '$') IS NOT NULL) WHEN 'OBJECT' THEN list_contains(json_keys(tree), (page->>'title')) END")]
    // Away from the top the list branch's COALESCE is guarded: a missing value sought stays NULL.
    [InlineData(TestDialects.PostgreSql, "!(tree.k in tree.o)",
        "NOT (CASE WHEN jsonb_typeof(tree->'k') = 'null' THEN FALSE ELSE CASE jsonb_typeof(tree->'o') WHEN 'array' THEN CASE WHEN tree->>'k' IS NOT NULL THEN COALESCE(tree->>'k' = ANY(ARRAY(SELECT jsonb_array_elements_text(tree->'o'))), FALSE) END WHEN 'object' THEN CASE WHEN tree->>'k' IS NOT NULL THEN tree->'o'->(tree->>'k') IS NOT NULL END END END)")]
    // Any right operand of -> that is not a literal is parenthesized where it is an operator.
    [InlineData(TestDialects.PostgreSql, "tree.a in page", "CASE WHEN jsonb_typeof(page) = 'object' THEN page->(tree->>'a') IS NOT NULL END")]
    public void TheMembershipFormIs(string dialect, string cel, string expected)
    {
        ConvertWith(cel, dialect, new[] { "key", "value" }, strings: true).Should().Be(expected);
    }

    [Theory]
    // A computed index that is a JSON value with no key path (a JSON variable itself) is refused,
    // never read as NULL.
    [InlineData("tree.labels[tree] == \"x\"")]
    [InlineData("tree.labels[labels] == \"x\"")]
    public void AComputedIndexThatIsAJsonRootIsRefused(string cel)
    {
        foreach (string dialect in AllDialects)
        {
            Convert(cel, dialect).Should().Be("ERR " + ErrorMessages.UnsupportedExpression, "{0} on {1}", cel, dialect);
        }
    }

    [Theory]
    [InlineData("tree.rows.exists(r, \"q\" in r)")]
    [InlineData("tree.rows.exists(r, has(r.a) || \"a\" in r)")]
    [InlineData("tree.grid.exists(g, !(\"a\" in g))")]
    public void SparkRefusesMembershipInTheLoopElement(string cel)
    {
        Convert(cel, TestDialects.Spark).Should().Be("ERR " + ErrorMessages.UnsupportedDialectFeature);
    }

    [Theory]
    [InlineData("tree[\"a-b\"][-1].x == \"q\"")]
    [InlineData("tree.rows[-1][\"a-b\"] == \"q\"")]
    [InlineData("tree.rows[-1][tree[\"a-b\"]] == \"q\"")]
    [InlineData("tree[\"a-b\"][-1] != \"q\"")]
    [InlineData("size(tree[\"a-b\"][-1].x) == 1")]
    [InlineData("\"q\" in tree[\"a-b\"][-1].x")]
    public void AKeyOfAPathThatReadsNothingIsStillChecked(string cel)
    {
        foreach (string dialect in AllDialects.Where(d => d != "OpenSearch"))
        {
            Convert(cel, dialect).Should().Be("ERR Invalid field name", "{0} on {1}", cel, dialect);
        }
        // OpenSearch may refuse the form (size(), a list index) before it reaches the key.
        Convert(cel, "OpenSearch").Should().BeOneOf("ERR Invalid field name", "ERR " + ErrorMessages.UnsupportedDialectFeature);
    }

    public static IEnumerable<object[]> DepthBypasses()
    {
        string chain = string.Concat(Enumerable.Repeat(".a", 110));
        yield return new object[] { "tree.rows[-1]" + chain + " == \"x\"", 100 };
        yield return new object[] { "tree.rows[-1]" + chain + " != \"x\"", 100 };
        yield return new object[] { "tree.rows[tree.n" + chain + "].b == \"x\"", 100 };
        yield return new object[] { "tree.rows[age]" + chain + " == \"x\"", 100 };
        yield return new object[] { "has(tree.a.b[1u].c)", 3 };
        yield return new object[] { "has(tree.a.b[1.0].c)", 3 };
        yield return new object[] { "has(tree.a.b[age].c)", 3 };
        yield return new object[] { "tree.a.b.c[-1] == \"x\"", 4 };
        yield return new object[] { "tree.a.b.c[-1] != \"x\"", 4 };
        yield return new object[] { "size(tree.a.b[-1].c) == 1", 3 };
        // Through the right of membership, the deep subtree in a computed index.
        yield return new object[] { "\"x\" in tree.rows[tree.n" + chain + "].b", 100 };
        yield return new object[] { "\"x\" in tree.rows[age + age + age + age + age + age].b", 5 };
    }

    [Theory]
    [MemberData(nameof(DepthBypasses))]
    public void NoIndexFormBypassesTheDepthLimit(string cel, int maxDepth)
    {
        foreach (string dialect in AllDialects.Where(d => d != "OpenSearch"))
        {
            ConvertWith(cel, dialect, Array.Empty<string>(), maxDepth).Should().Be("ERR " + ErrorMessages.ConversionFailed, "{0} on {1}", cel, dialect);
        }
    }

    [Fact]
    public void AValueSoughtNestedInValuesSoughtStopsAtTheOutputLimit()
    {
        // The dyn CASE writes the value sought in both branches; nested, the output doubles at
        // each level, and the output limit stops it at once.
        string cel = "name";
        for (int k = 0; k < 30; k++) cel = "((" + cel + " in tree) ? \"a\" : \"b\")";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // Spark refuses the column sought in a dyn value at once (suite v0.35.0).
        foreach (string dialect in AllDialects.Where(d => d != "OpenSearch"))
        {
            Convert(cel + " in tree", dialect).Should().Be("ERR " + (dialect == TestDialects.Spark
                ? ErrorMessages.UnsupportedDialectFeature : ErrorMessages.ConversionFailed), dialect);
        }
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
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
