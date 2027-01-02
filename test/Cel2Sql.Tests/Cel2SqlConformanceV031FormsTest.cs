using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.31.0 rules that the suite's cases do not reach: a JSON key
/// gets no reserved-word check on the six SQL dialects, in every place a key is written
/// (SPEC.md, "Reserved words", "JSON keys"), and each dialect's column-name limit (SPEC.md,
/// "Limits", "Column names"), including OpenSearch's 50,000 characters, which no case pins.
/// </summary>
public class Cel2SqlConformanceV031FormsTest
{
    private static readonly SuiteEnvironment Default = ConformanceSuite.Instance.Environments["default"];
    private static readonly SuiteEnvironment Product = ConformanceSuite.Instance.Environments["product"];

    private static string Convert(string cel, string dialect)
    {
        SuiteEnvironment env = cel.Contains("product.") ? Product : Default;
        return Cel2SqlConverter.Convert(ConformanceEnvironments.Build(env, false).Compile(cel),
            ConformanceEnvironments.Options(env, TestDialects.Get(dialect)));
    }

    private static string ConvertOpenSearch(string cel) =>
        Cel2SqlConverter.Convert(ConformanceEnvironments.Build(Default, false).Compile(cel),
            ConformanceEnvironments.Options(Default, new OpenSearchDialect()));

    private static readonly CelEnvironment MetaEnv = CelEnvironment.NewBuilder()
        .AddVariable("meta", CelVarType.Map(CelVarType.String, CelVarType.Map(CelVarType.String, CelVarType.String)))
        .Build();

    private static string ConvertIn(string cel, string dialect)
    {
        Cel2Sql.Dialects.IDialect d = dialect == "OpenSearch" ? new OpenSearchDialect() : TestDialects.Get(dialect);
        if (cel.Contains("product.", StringComparison.Ordinal))
        {
            return Cel2SqlConverter.Convert(ConformanceEnvironments.Build(Product, false).Compile(cel),
                ConformanceEnvironments.Options(Product, d));
        }
        if (cel.Contains("meta", StringComparison.Ordinal))
        {
            return Cel2SqlConverter.Convert(MetaEnv.Compile(cel), o => o.WithDialect(d).WithJsonVariables("meta"));
        }
        SuiteEnvironment env = Default;
        return Cel2SqlConverter.Convert(ConformanceEnvironments.Build(env, false).Compile(cel),
            ConformanceEnvironments.Options(env, d));
    }

    /// <summary>
    /// A reserved word as a JSON key, read as a field, by index, in a nested path, in a mix of
    /// both (doc.a["b"], doc["a"].b), under has(), and on a comprehension's element: on the six
    /// SQL dialects one JSON path, as the field form doc.a.b is, with the key inside it; on
    /// OpenSearch a bare path, where a key on its list fails. "ERR x" is a failure whose details
    /// hold x. page and meta are JSON variables (jsonb), product.metadata a jsonb column.
    /// Every SQL here was run on PostgreSQL 17, MySQL 8.4, SQLite 3.51 and DuckDB 1.4.5, 1.5.6
    /// and 2.0.0 against a nested document.
    /// </summary>
    public static TheoryData<string, string, string> JsonKeyForms() => new()
    {
        // page["select"] == "yes"
        { "PostgreSQL", "page[\"select\"] == \"yes\"", "page->>'select' = 'yes'" },
        { "MySQL", "page[\"select\"] == \"yes\"", "page->>'$.select' = 'yes'" },
        { "SQLite", "page[\"select\"] == \"yes\"", "json_extract(page, '$.select') = 'yes'" },
        { "DuckDB", "page[\"select\"] == \"yes\"", "page->>'select' = 'yes'" },
        { "BigQuery", "page[\"select\"] == \"yes\"", "JSON_VALUE(page, '$.select') = 'yes'" },
        { "Spark", "page[\"select\"] == \"yes\"", "get_json_object(page, '$.select') = 'yes'" },
        { "OpenSearch", "page[\"select\"] == \"yes\"", "ERR reserved" },
        // page.select == "yes"
        { "PostgreSQL", "page.select == \"yes\"", "page->>'select' = 'yes'" },
        { "MySQL", "page.select == \"yes\"", "page->>'$.select' = 'yes'" },
        { "SQLite", "page.select == \"yes\"", "json_extract(page, '$.select') = 'yes'" },
        { "DuckDB", "page.select == \"yes\"", "page->>'select' = 'yes'" },
        { "BigQuery", "page.select == \"yes\"", "JSON_VALUE(page, '$.select') = 'yes'" },
        { "Spark", "page.select == \"yes\"", "get_json_object(page, '$.select') = 'yes'" },
        { "OpenSearch", "page.select == \"yes\"", "ERR reserved" },
        // has(page.select)
        { "PostgreSQL", "has(page.select)", "page->'select' IS NOT NULL" },
        { "MySQL", "has(page.select)", "JSON_CONTAINS_PATH(page, 'one', '$.select')" },
        { "SQLite", "has(page.select)", "json_type(page, '$.select') IS NOT NULL" },
        { "DuckDB", "has(page.select)", "json_exists(page, '$.select')" },
        { "BigQuery", "has(page.select)", "JSON_QUERY(page, '$.select') IS NOT NULL" },
        { "Spark", "has(page.select)", "array_contains(json_object_keys(page), 'select')" },
        { "OpenSearch", "has(page.select)", "ERR not supported" },
        // has(page.a)
        { "PostgreSQL", "has(page.a)", "page->'a' IS NOT NULL" },
        { "MySQL", "has(page.a)", "JSON_CONTAINS_PATH(page, 'one', '$.a')" },
        { "SQLite", "has(page.a)", "json_type(page, '$.a') IS NOT NULL" },
        { "DuckDB", "has(page.a)", "json_exists(page, '$.a')" },
        { "BigQuery", "has(page.a)", "JSON_QUERY(page, '$.a') IS NOT NULL" },
        { "Spark", "has(page.a)", "array_contains(json_object_keys(page), 'a')" },
        { "OpenSearch", "has(page.a)", "ERR not supported" },
        // meta["select"]["user"] == "yes"
        { "PostgreSQL", "meta[\"select\"][\"user\"] == \"yes\"", "meta->'select'->>'user' = 'yes'" },
        { "MySQL", "meta[\"select\"][\"user\"] == \"yes\"", "meta->>'$.select.user' = 'yes'" },
        { "SQLite", "meta[\"select\"][\"user\"] == \"yes\"", "json_extract(meta, '$.select.user') = 'yes'" },
        { "DuckDB", "meta[\"select\"][\"user\"] == \"yes\"", "(meta->'select'->>'user') = 'yes'" },
        { "BigQuery", "meta[\"select\"][\"user\"] == \"yes\"", "JSON_VALUE(JSON_QUERY(meta, '$.select'), '$.user') = 'yes'" },
        { "Spark", "meta[\"select\"][\"user\"] == \"yes\"", "get_json_object(meta, '$.select.user') = 'yes'" },
        { "OpenSearch", "meta[\"select\"][\"user\"] == \"yes\"", "ERR reserved" },
        // meta.select["user"] == "yes"
        { "PostgreSQL", "meta.select[\"user\"] == \"yes\"", "meta->'select'->>'user' = 'yes'" },
        { "MySQL", "meta.select[\"user\"] == \"yes\"", "meta->>'$.select.user' = 'yes'" },
        { "SQLite", "meta.select[\"user\"] == \"yes\"", "json_extract(meta, '$.select.user') = 'yes'" },
        { "DuckDB", "meta.select[\"user\"] == \"yes\"", "(meta->'select'->>'user') = 'yes'" },
        { "BigQuery", "meta.select[\"user\"] == \"yes\"", "JSON_VALUE(JSON_QUERY(meta, '$.select'), '$.user') = 'yes'" },
        { "Spark", "meta.select[\"user\"] == \"yes\"", "get_json_object(meta, '$.select.user') = 'yes'" },
        { "OpenSearch", "meta.select[\"user\"] == \"yes\"", "ERR reserved" },
        // meta["select"].user == "yes"
        { "PostgreSQL", "meta[\"select\"].user == \"yes\"", "meta->'select'->>'user' = 'yes'" },
        { "MySQL", "meta[\"select\"].user == \"yes\"", "meta->>'$.select.user' = 'yes'" },
        { "SQLite", "meta[\"select\"].user == \"yes\"", "json_extract(meta, '$.select.user') = 'yes'" },
        { "DuckDB", "meta[\"select\"].user == \"yes\"", "(meta->'select'->>'user') = 'yes'" },
        { "BigQuery", "meta[\"select\"].user == \"yes\"", "JSON_VALUE(JSON_QUERY(meta, '$.select'), '$.user') = 'yes'" },
        { "Spark", "meta[\"select\"].user == \"yes\"", "get_json_object(meta, '$.select.user') = 'yes'" },
        { "OpenSearch", "meta[\"select\"].user == \"yes\"", "ERR reserved" },
        // has(meta["select"].user)
        { "PostgreSQL", "has(meta[\"select\"].user)", "jsonb_extract_path(meta, 'select', 'user') IS NOT NULL" },
        { "MySQL", "has(meta[\"select\"].user)", "JSON_CONTAINS_PATH(meta, 'one', '$.select.user')" },
        { "SQLite", "has(meta[\"select\"].user)", "json_type(meta, '$.select.user') IS NOT NULL" },
        { "DuckDB", "has(meta[\"select\"].user)", "json_exists(meta, '$.select.user')" },
        { "BigQuery", "has(meta[\"select\"].user)", "JSON_QUERY(meta, '$.select.user') IS NOT NULL" },
        { "Spark", "has(meta[\"select\"].user)", "map_contains_key(from_json(meta, 'STRUCT<`select`: MAP<STRING, STRING>>').`select`, 'user')" },
        { "OpenSearch", "has(meta[\"select\"].user)", "ERR not supported" },
        // has(meta.select.user)
        { "PostgreSQL", "has(meta.select.user)", "jsonb_extract_path(meta, 'select', 'user') IS NOT NULL" },
        { "MySQL", "has(meta.select.user)", "JSON_CONTAINS_PATH(meta, 'one', '$.select.user')" },
        { "SQLite", "has(meta.select.user)", "json_type(meta, '$.select.user') IS NOT NULL" },
        { "DuckDB", "has(meta.select.user)", "json_exists(meta, '$.select.user')" },
        { "BigQuery", "has(meta.select.user)", "JSON_QUERY(meta, '$.select.user') IS NOT NULL" },
        { "Spark", "has(meta.select.user)", "map_contains_key(from_json(meta, 'STRUCT<`select`: MAP<STRING, STRING>>').`select`, 'user')" },
        { "OpenSearch", "has(meta.select.user)", "ERR not supported" },
        // product.metadata["select"]["user"] == "yes"
        { "PostgreSQL", "product.metadata[\"select\"][\"user\"] == \"yes\"", "product.metadata->'select'->>'user' = 'yes'" },
        { "MySQL", "product.metadata[\"select\"][\"user\"] == \"yes\"", "product.metadata->>'$.select.user' = 'yes'" },
        { "SQLite", "product.metadata[\"select\"][\"user\"] == \"yes\"", "json_extract(product.metadata, '$.select.user') = 'yes'" },
        { "DuckDB", "product.metadata[\"select\"][\"user\"] == \"yes\"", "(product.metadata->'select'->>'user') = 'yes'" },
        { "BigQuery", "product.metadata[\"select\"][\"user\"] == \"yes\"", "JSON_VALUE(JSON_QUERY(product.metadata, '$.select'), '$.user') = 'yes'" },
        { "Spark", "product.metadata[\"select\"][\"user\"] == \"yes\"", "get_json_object(product.metadata, '$.select.user') = 'yes'" },
        { "OpenSearch", "product.metadata[\"select\"][\"user\"] == \"yes\"", "ERR reserved" },
        // product.metadata.user["select"] == "yes"
        { "PostgreSQL", "product.metadata.user[\"select\"] == \"yes\"", "product.metadata->'user'->>'select' = 'yes'" },
        { "MySQL", "product.metadata.user[\"select\"] == \"yes\"", "product.metadata->>'$.user.select' = 'yes'" },
        { "SQLite", "product.metadata.user[\"select\"] == \"yes\"", "json_extract(product.metadata, '$.user.select') = 'yes'" },
        { "DuckDB", "product.metadata.user[\"select\"] == \"yes\"", "(product.metadata->'user'->>'select') = 'yes'" },
        { "BigQuery", "product.metadata.user[\"select\"] == \"yes\"", "JSON_VALUE(JSON_QUERY(product.metadata, '$.user'), '$.select') = 'yes'" },
        { "Spark", "product.metadata.user[\"select\"] == \"yes\"", "get_json_object(product.metadata, '$.user.select') = 'yes'" },
        { "OpenSearch", "product.metadata.user[\"select\"] == \"yes\"", "ERR reserved" },
        // product.metadata["specs"].lateral == "no"
        { "PostgreSQL", "product.metadata[\"specs\"].lateral == \"no\"", "product.metadata->'specs'->>'lateral' = 'no'" },
        { "MySQL", "product.metadata[\"specs\"].lateral == \"no\"", "product.metadata->>'$.specs.lateral' = 'no'" },
        { "SQLite", "product.metadata[\"specs\"].lateral == \"no\"", "json_extract(product.metadata, '$.specs.lateral') = 'no'" },
        { "DuckDB", "product.metadata[\"specs\"].lateral == \"no\"", "(product.metadata->'specs'->>'lateral') = 'no'" },
        { "BigQuery", "product.metadata[\"specs\"].lateral == \"no\"", "JSON_VALUE(JSON_QUERY(product.metadata, '$.specs'), '$.lateral') = 'no'" },
        { "Spark", "product.metadata[\"specs\"].lateral == \"no\"", "get_json_object(product.metadata, '$.specs.lateral') = 'no'" },
        { "OpenSearch", "product.metadata[\"specs\"].lateral == \"no\"", "product.metadata.specs.lateral = 'no'" },
        // product.metadata["specs"]["lateral"] == "no"
        { "PostgreSQL", "product.metadata[\"specs\"][\"lateral\"] == \"no\"", "product.metadata->'specs'->>'lateral' = 'no'" },
        { "MySQL", "product.metadata[\"specs\"][\"lateral\"] == \"no\"", "product.metadata->>'$.specs.lateral' = 'no'" },
        { "SQLite", "product.metadata[\"specs\"][\"lateral\"] == \"no\"", "json_extract(product.metadata, '$.specs.lateral') = 'no'" },
        { "DuckDB", "product.metadata[\"specs\"][\"lateral\"] == \"no\"", "(product.metadata->'specs'->>'lateral') = 'no'" },
        { "BigQuery", "product.metadata[\"specs\"][\"lateral\"] == \"no\"", "JSON_VALUE(JSON_QUERY(product.metadata, '$.specs'), '$.lateral') = 'no'" },
        { "Spark", "product.metadata[\"specs\"][\"lateral\"] == \"no\"", "get_json_object(product.metadata, '$.specs.lateral') = 'no'" },
        { "OpenSearch", "product.metadata[\"specs\"][\"lateral\"] == \"no\"", "product.metadata.specs.lateral = 'no'" },
        // has(product.metadata.select.user)
        { "PostgreSQL", "has(product.metadata.select.user)", "jsonb_extract_path(product.metadata, 'select', 'user') IS NOT NULL" },
        { "MySQL", "has(product.metadata.select.user)", "JSON_CONTAINS_PATH(product.metadata, 'one', '$.select.user')" },
        { "SQLite", "has(product.metadata.select.user)", "json_type(product.metadata, '$.select.user') IS NOT NULL" },
        { "DuckDB", "has(product.metadata.select.user)", "json_exists(product.metadata, '$.select.user')" },
        { "BigQuery", "has(product.metadata.select.user)", "JSON_QUERY(product.metadata, '$.select.user') IS NOT NULL" },
        { "Spark", "has(product.metadata.select.user)", "map_contains_key(from_json(product.metadata, 'STRUCT<`select`: MAP<STRING, STRING>>').`select`, 'user')" },
        { "OpenSearch", "has(product.metadata.select.user)", "ERR not supported" },
        // has(product.metadata["specs"].lateral)
        { "PostgreSQL", "has(product.metadata[\"specs\"].lateral)", "jsonb_extract_path(product.metadata, 'specs', 'lateral') IS NOT NULL" },
        { "MySQL", "has(product.metadata[\"specs\"].lateral)", "JSON_CONTAINS_PATH(product.metadata, 'one', '$.specs.lateral')" },
        { "SQLite", "has(product.metadata[\"specs\"].lateral)", "json_type(product.metadata, '$.specs.lateral') IS NOT NULL" },
        { "DuckDB", "has(product.metadata[\"specs\"].lateral)", "json_exists(product.metadata, '$.specs.lateral')" },
        { "BigQuery", "has(product.metadata[\"specs\"].lateral)", "JSON_QUERY(product.metadata, '$.specs.lateral') IS NOT NULL" },
        { "Spark", "has(product.metadata[\"specs\"].lateral)", "map_contains_key(from_json(product.metadata, 'STRUCT<`specs`: MAP<STRING, STRING>>').`specs`, 'lateral')" },
        { "OpenSearch", "has(product.metadata[\"specs\"].lateral)", "ERR not supported" },
        // product.items.exists(i, i["select"] == "yes")
        { "PostgreSQL", "product.items.exists(i, i[\"select\"] == \"yes\")", "EXISTS (SELECT 1 FROM jsonb_array_elements(product.items) AS i(i) WHERE i->>'select' = 'yes')" },
        { "MySQL", "product.items.exists(i, i[\"select\"] == \"yes\")", "(SELECT COUNT(*) FROM JSON_TABLE(product.items, '$[*]' COLUMNS(`$value` JSON PATH '$')) AS i WHERE i.`$value`->>'$.select' = 'yes') > 0" },
        { "SQLite", "product.items.exists(i, i[\"select\"] == \"yes\")", "EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(product.items)) AS i WHERE json_extract(i.\"$value\", '$.select') = 'yes')" },
        { "DuckDB", "product.items.exists(i, i[\"select\"] == \"yes\")", "EXISTS (SELECT 1 FROM UNNEST(CAST(product.items AS JSON[])) AS _t(i) WHERE i->>'select' = 'yes')" },
        { "BigQuery", "product.items.exists(i, i[\"select\"] == \"yes\")", "EXISTS (SELECT 1 FROM UNNEST(JSON_QUERY_ARRAY(product.items)) AS i WHERE JSON_VALUE(i, '$.select') = 'yes')" },
        { "Spark", "product.items.exists(i, i[\"select\"] == \"yes\")", "exists(from_json(product.items, 'ARRAY<STRING>'), i -> get_json_object(i, '$.select') = 'yes')" },
        { "OpenSearch", "product.items.exists(i, i[\"select\"] == \"yes\")", "ERR reserved" }, // the field form, since suite v0.32.0
        // product.items.exists(i, i.select == "yes")
        { "PostgreSQL", "product.items.exists(i, i.select == \"yes\")", "EXISTS (SELECT 1 FROM jsonb_array_elements(product.items) AS i(i) WHERE i->>'select' = 'yes')" },
        { "MySQL", "product.items.exists(i, i.select == \"yes\")", "(SELECT COUNT(*) FROM JSON_TABLE(product.items, '$[*]' COLUMNS(`$value` JSON PATH '$')) AS i WHERE i.`$value`->>'$.select' = 'yes') > 0" },
        { "SQLite", "product.items.exists(i, i.select == \"yes\")", "EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(product.items)) AS i WHERE json_extract(i.\"$value\", '$.select') = 'yes')" },
        { "DuckDB", "product.items.exists(i, i.select == \"yes\")", "EXISTS (SELECT 1 FROM UNNEST(CAST(product.items AS JSON[])) AS _t(i) WHERE i->>'select' = 'yes')" },
        { "BigQuery", "product.items.exists(i, i.select == \"yes\")", "EXISTS (SELECT 1 FROM UNNEST(JSON_QUERY_ARRAY(product.items)) AS i WHERE JSON_VALUE(i, '$.select') = 'yes')" },
        { "Spark", "product.items.exists(i, i.select == \"yes\")", "exists(from_json(product.items, 'ARRAY<STRING>'), i -> get_json_object(i, '$.select') = 'yes')" },
        { "OpenSearch", "product.items.exists(i, i.select == \"yes\")", "ERR reserved" },
        // product.items.exists(i, has(i["sku"].select))
        { "PostgreSQL", "product.items.exists(i, has(i[\"sku\"].select))", "EXISTS (SELECT 1 FROM jsonb_array_elements(product.items) AS i(i) WHERE jsonb_extract_path(i, 'sku', 'select') IS NOT NULL)" },
        { "MySQL", "product.items.exists(i, has(i[\"sku\"].select))", "(SELECT COUNT(*) FROM JSON_TABLE(product.items, '$[*]' COLUMNS(`$value` JSON PATH '$')) AS i WHERE JSON_CONTAINS_PATH(i.`$value`, 'one', '$.sku.select')) > 0" },
        { "SQLite", "product.items.exists(i, has(i[\"sku\"].select))", "EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(product.items)) AS i WHERE CASE WHEN i.\"$type\" = 'object' THEN json_type(i.\"$value\", '$.sku.select') IS NOT NULL END)" },
        { "DuckDB", "product.items.exists(i, has(i[\"sku\"].select))", "EXISTS (SELECT 1 FROM UNNEST(CAST(product.items AS JSON[])) AS _t(i) WHERE json_exists(i, '$.sku.select'))" },
        { "BigQuery", "product.items.exists(i, has(i[\"sku\"].select))", "EXISTS (SELECT 1 FROM UNNEST(JSON_QUERY_ARRAY(product.items)) AS i WHERE JSON_QUERY(i, '$.sku.select') IS NOT NULL)" },
        { "Spark", "product.items.exists(i, has(i[\"sku\"].select))", "ERR cannot be told from an object" },
        { "OpenSearch", "product.items.exists(i, has(i[\"sku\"].select))", "ERR not supported" },
    };

    [Theory]
    [MemberData(nameof(JsonKeyForms))]
    public void AJsonKeyIsOneQuotedPath(string dialect, string cel, string expected)
    {
        if (expected.StartsWith("ERR ", StringComparison.Ordinal))
        {
            Action convert = () => ConvertIn(cel, dialect);
            convert.Should().Throw<ConversionException>()
                .Which.InternalDetails.Should().Contain(expected.Substring(4));
            return;
        }
        ConvertIn(cel, dialect).Should().Be(expected);
    }

    [Theory]
    [InlineData("page[\"select\"] == \"yes\"")]
    [InlineData("page.select == \"yes\"")]
    public void OpenSearchChecksAKeyAsAFieldName(string cel)
    {
        Action convert = () => ConvertOpenSearch(cel);
        convert.Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("reserved");
    }

    [Theory]
    [InlineData("page[\"not-a-name\"] == \"yes\"")]
    [InlineData("page[\"\"] == \"yes\"")]
    public void AKeyThatIsNotAPlainNameIsStillRefused(string cel)
    {
        // SPEC does not yet say what a port does with one; it stays refused as before.
        Action convert = () => Convert(cel, TestDialects.PostgreSql);
        convert.Should().Throw<ConversionException>();
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql, "page->>'{0}' = 'yes'")]
    [InlineData(TestDialects.MySql, "page->>'$.{0}' = 'yes'")]
    [InlineData(TestDialects.BigQuery, "JSON_VALUE(page, '$.{0}') = 'yes'")]
    public void AJsonKeyMeetsNoColumnNameLimit(string dialect, string form)
    {
        string key = "k" + new string('y', 399);
        string expected = string.Format(System.Globalization.CultureInfo.InvariantCulture, form, key);
        Convert("page." + key + " == \"yes\"", dialect).Should().Be(expected);
        Convert("page[\"" + key + "\"] == \"yes\"", dialect).Should().Be(expected);
    }

    private static Action ConvertColumn(int length, Cel2Sql.Dialects.IDialect dialect)
    {
        string column = "c" + new string('z', length - 1);
        CelAst ast = CelEnvironment.NewBuilder().AddVariable(column, CelVarType.Int).Build().Compile(column + " == 2");
        return () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect).WithMaxOutputLength(200000));
    }

    [Theory]
    [InlineData(TestDialects.Spark, 5000)]
    [InlineData(TestDialects.Sqlite, 5000)]
    [InlineData(TestDialects.DuckDb, 5000)]
    [InlineData(TestDialects.PostgreSql, 63)]
    [InlineData(TestDialects.MySql, 64)]
    [InlineData(TestDialects.BigQuery, 300)]
    public void AColumnWithinTheLimitConverts(string dialect, int length)
    {
        ConvertColumn(length, TestDialects.Get(dialect)).Should().NotThrow();
    }

    [Fact]
    public void OpenSearchLimitsAColumnTo50000Characters()
    {
        ConvertColumn(50000, new OpenSearchDialect()).Should().NotThrow();
        ConvertColumn(50001, new OpenSearchDialect()).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("exceeds");
    }

    [Fact]
    public void AColumnAliasMeetsTheLimitAfterAliasing()
    {
        // The SQL name of the column is checked, not the CEL name.
        CelAst ast = CelEnvironment.NewBuilder().AddVariable("nick", CelVarType.Int).Build().Compile("nick == 2");
        string column = "c" + new string('z', 64);
        Action convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(TestDialects.MySql))
            .WithColumnAliases(new Dictionary<string, string> { ["nick"] = column }));
        convert.Should().Throw<ConversionException>().Which.InternalDetails.Should().Contain("exceeds");
    }

    // --- A collapsed chain of keys counts toward the depth limit ------------------------------

    private static readonly CelEnvironment DynEnv = CelEnvironment.NewBuilder()
        .AddVariable("m", CelVarType.Dyn)
        .AddVariable("n", CelVarType.Map(CelVarType.String,
            CelVarType.Map(CelVarType.String, CelVarType.Map(CelVarType.String, CelVarType.String))))
        .Build();

    private static string Chain(int keys, bool index) =>
        "m" + string.Concat(Enumerable.Repeat(index ? "[\"a\"]" : ".a", keys)) + " == \"x\"";

    private static string ConvertDyn(string cel, int maxDepth = 100) =>
        Cel2SqlConverter.Convert(DynEnv.Compile(cel), o => o.WithJsonVariables("m", "n").WithMaxDepth(maxDepth));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TwoHundredChainedKeysExceedTheDepthLimit(bool index)
    {
        // Each key is a node of the syntax tree, though the path writes them in one go.
        Action convert = () => ConvertDyn(Chain(200, index));
        convert.Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("maximum recursion depth 100 exceeded");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChainJustUnderTheDepthLimitConverts(bool index)
    {
        // The comparison, 98 keys and the root: 100 nodes deep.
        ConvertDyn(Chain(98, index)).Should().StartWith("m->'a'->'a'").And.EndWith("->>'a' = 'x'");
        Action over = () => ConvertDyn(Chain(99, index));
        over.Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("maximum recursion depth 100 exceeded");
    }

    [Theory]
    [InlineData("n[\"a\"][\"b\"][\"c\"] == \"x\"")]
    [InlineData("n.a.b.c == \"x\"")]
    [InlineData("n.a[\"b\"].c == \"x\"")]
    public void ThreeKeysAreDeeperThanThree(string cel)
    {
        Action convert = () => ConvertDyn(cel, 3);
        convert.Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("maximum recursion depth 3 exceeded");
        // The comparison, three keys and the root.
        ConvertDyn(cel, 5).Should().Be("n->'a'->'b'->>'c' = 'x'");
    }

    [Theory]
    [InlineData("has(n[\"a\"][\"b\"].c)")]
    [InlineData("has(n.a.b.c)")]
    public void HasOfAChainCountsItsKeys(string cel)
    {
        // has() is the node of the last key: it, two keys and the root are four deep.
        Action convert = () => ConvertDyn(cel, 3);
        convert.Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("maximum recursion depth 3 exceeded");
        ConvertDyn(cel, 4).Should().Be("jsonb_extract_path(n, 'a', 'b', 'c') IS NOT NULL");
    }

    // --- The JSON null test reads json or jsonb from the root of the key path -----------------

    [Theory]
    [InlineData("product.attributes[\"specs\"].lateral != \"no\"",
        "CASE WHEN json_typeof(product.attributes->'specs'->'lateral') = 'null' THEN TRUE ELSE product.attributes->'specs'->>'lateral' != 'no' END")]
    [InlineData("product.attributes.specs.lateral != \"no\"",
        "CASE WHEN json_typeof(product.attributes->'specs'->'lateral') = 'null' THEN TRUE ELSE product.attributes->'specs'->>'lateral' != 'no' END")]
    [InlineData("product.metadata[\"specs\"].lateral != \"no\"",
        "CASE WHEN jsonb_typeof(product.metadata->'specs'->'lateral') = 'null' THEN TRUE ELSE product.metadata->'specs'->>'lateral' != 'no' END")]
    [InlineData("product.metadata.specs.lateral != \"no\"",
        "CASE WHEN jsonb_typeof(product.metadata->'specs'->'lateral') = 'null' THEN TRUE ELSE product.metadata->'specs'->>'lateral' != 'no' END")]
    [InlineData("product.attributes.labels[0] != \"x\"",
        "CASE WHEN json_typeof(product.attributes->'labels'->0) = 'null' THEN TRUE ELSE product.attributes->'labels'->>0 != 'x' END")]
    [InlineData("product.metadata.labels[0] != \"x\"",
        "CASE WHEN jsonb_typeof(CASE WHEN jsonb_typeof(product.metadata->'labels') = 'array' THEN product.metadata->'labels'->0 END) = 'null' THEN TRUE ELSE CASE WHEN jsonb_typeof(product.metadata->'labels') = 'array' THEN product.metadata->'labels'->>0 END != 'x' END")]
    public void TheNullTestOfAJsonColumnIsJsonTypeof(string cel, string expected)
    {
        // attributes is json, metadata jsonb: PostgreSQL has no jsonb_typeof(json).
        ConvertIn(cel, TestDialects.PostgreSql).Should().Be(expected);
    }

    // --- A long chain of keys is refused in linear time ----------------------------------------

    /// <summary>
    /// <paramref name="cel"/>, a comparison whose left operand is one key step
    /// (<c>x["a"] == "x"</c>), with that step repeated <paramref name="keys"/> times. Built on
    /// the compiled tree: Cel.NET takes about 30 s to parse a 10,000-key chain, which the
    /// converter does not need to see typed (the added nodes have no checked type).
    /// </summary>
    private static CelAst LongChain(CelAst compiled, int keys)
    {
        var root = ((Google.Api.Expr.V1Alpha1.Expr)compiled.Expr.Key).Clone();
        var step = root.CallExpr.Args[0];
        var chain = step.CallExpr.Args[0];
        long id = 1_000_000;
        for (int k = 0; k < keys; k++)
        {
            var next = step.Clone();
            next.Id = id++;
            next.CallExpr.Args[0] = chain;
            chain = next;
        }
        root.CallExpr.Args[0] = chain;
        return compiled.WithExpr(new CelExprNode(root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TenThousandChainedKeysFailWithTheDepthErrorQuickly(bool schema)
    {
        CelAst ast;
        Action<ConvertOptions> options;
        if (schema)
        {
            ast = ConformanceEnvironments.Build(Product, false).Compile("product.metadata[\"a\"] == \"x\"");
            options = ConformanceEnvironments.Options(Product, TestDialects.Get(TestDialects.PostgreSql));
        }
        else
        {
            ast = DynEnv.Compile("m[\"a\"] == \"x\"");
            options = o => o.WithJsonVariables("m");
        }
        CelAst chain = LongChain(ast, 10_000);
        string? details = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // The converter's recursive passes over the tree need more than a test thread's stack
        // for 10,000 levels (on a small stack they refuse it as too deep for the stack, also a
        // conversion error); with room for them, the key chain is what refuses it.
        var thread = new Thread(() =>
        {
            try { Cel2SqlConverter.Convert(chain, options); }
            catch (ConversionException e) { details = e.InternalDetails; }
        }, 256 * 1024 * 1024);
        thread.Start();
        thread.Join();
        sw.Stop();
        details.Should().Contain("maximum recursion depth 100 exceeded");
        // Linear work: milliseconds. Classifying the chain again at each key, as before, took
        // minutes. The bound is generous so that a slow machine does not fail it.
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }
}
