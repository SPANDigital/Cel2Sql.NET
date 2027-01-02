using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Errors;
using Cel2Sql.Schema;
using Xunit;
using SchemaType = Cel2Sql.Schema.Schema;

namespace Cel2Sql.Tests;

/// <summary>
/// Object types: a variable typed as a row of a table
/// (<see cref="CelEnvironmentBuilder.AddObjectType(string, IEnumerable{KeyValuePair{string, CelVarType}})"/>,
/// <see cref="CelVarType.Object"/>), and access into the JSON columns of such a row, described by
/// a <see cref="SchemaType"/>: in <c>product.metadata.brand</c> the column is
/// <c>product.metadata</c> and <c>brand</c> is the first key. Mirrors cel2sql4j's
/// <c>Cel2SqlJsonColumnTest</c>; the forms in the conformance suite (json/json_*, environment
/// <c>product</c>) are asserted there, on every dialect.
/// </summary>
public class Cel2SqlObjectTypeTest
{
    private static readonly IReadOnlyDictionary<string, SchemaType> Schemas = new Dictionary<string, SchemaType>
    {
        ["product"] = new(new[]
        {
            new FieldSchema("name", "text"),
            new FieldSchema("price", "double precision"),
            new FieldSchema("metadata", "jsonb", isJson: true, isJsonb: true),
            new FieldSchema("attributes", "json", isJson: true),
            new FieldSchema("tags", "jsonb", repeated: true, dimensions: 1, isJson: true, isJsonb: true, elementType: "text"),
            new FieldSchema("labels", "json", repeated: true, dimensions: 1, isJson: true, elementType: "text"),
            new FieldSchema("items", "jsonb", repeated: true, dimensions: 1, isJson: true, isJsonb: true, elementType: "jsonb"),
            new FieldSchema("parts", "json", repeated: true, dimensions: 1, isJson: true, elementType: "json"),
        }),
    };

    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddObjectType("product",
            ("name", CelVarType.String),
            ("price", CelVarType.Double),
            ("metadata", CelVarType.Dyn),
            ("attributes", CelVarType.Dyn),
            ("tags", CelVarType.List(CelVarType.String)),
            ("labels", CelVarType.List(CelVarType.String)),
            ("items", CelVarType.List(CelVarType.Dyn)),
            ("parts", CelVarType.List(CelVarType.Dyn)))
        .AddVariable("product", CelVarType.Object("product"))
        .Build();

    private static string Convert(string cel, string dialect) =>
        Cel2SqlConverter.Convert(Env.Compile(cel),
            o => o.WithDialect(TestDialects.Get(dialect)).WithSchemas(Schemas));

    private static object[] Case(string cel, string dialect, string expected) => new object[] { cel, dialect, expected };

    // --- The API -------------------------------------------------------------------------

    [Fact]
    public void AColumnIsTypedFromTheDeclaration()
    {
        Convert("product.price > 1.5", TestDialects.PostgreSql).Should().Be("product.price > 1.5");
        Convert("product.name == \"Widget\"", TestDialects.MySql).Should().Be("product.name = 'Widget'");
        Convert("product.tags.size() > 1", TestDialects.PostgreSql)
            .Should().Be("jsonb_array_length(product.tags) > 1");
    }

    [Fact]
    public void TheReadmeExample()
    {
        Convert("product.price > 1.5 && product.metadata.specs.color == \"red\" && product.items.exists(i, has(i.sku.code))",
                TestDialects.PostgreSql)
            .Should().Be("product.price > 1.5 AND product.metadata->'specs'->>'color' = 'red' AND EXISTS (SELECT 1 FROM "
                + "jsonb_array_elements(product.items) AS i(i) WHERE jsonb_extract_path(i, 'sku', 'code') IS NOT NULL)");
    }

    [Theory]
    [InlineData("product.no_such_column == 1")]
    [InlineData("product.price == \"cheap\"")]
    [InlineData("product.name > 1")]
    [InlineData("product.tags[0] == 1")]
    public void AnIllTypedOrUnknownColumnIsRejectedAtCompileTime(string cel)
    {
        Action compile = () => Env.Compile(cel);
        compile.Should().Throw<ConversionException>();
    }

    [Fact]
    public void TheVariableHasTheObjectTypeAndAColumnItsOwnType()
    {
        CelAst ast = Env.Compile("product.price > 1.5");
        CelExprNode select = ast.Expr.Call().Args[0];
        ast.GetType(select.Id)!.Kind.Should().Be(CelTypeKind.Double);
        ast.GetType(select.Select().Operand.Id)!.Kind.Should().Be(CelTypeKind.Struct);
    }

    [Fact]
    public void AnObjectTypeMayHaveAFieldOfAnotherObjectType()
    {
        CelEnvironment env = CelEnvironment.NewBuilder()
            .AddObjectType("dimensions", ("width", CelVarType.Double), ("height", CelVarType.Double))
            .AddObjectType("box", new Dictionary<string, CelVarType>
            {
                ["label"] = CelVarType.String,
                ["size"] = CelVarType.Object("dimensions"),
            })
            .AddVariable("box", CelVarType.Object("box"))
            .Build();

        Cel2SqlConverter.Convert(env.Compile("box.size.width > 2.0 && box.label == \"a\""))
            .Should().Be("box.size.width > 2.0 AND box.label = 'a'");
        Action unknown = () => env.Compile("box.size.depth > 2.0");
        unknown.Should().Throw<ConversionException>();
    }

    [Fact]
    public void AnUndeclaredObjectTypeIsRejectedWhenTheEnvironmentIsBuilt()
    {
        Action variable = () => CelEnvironment.NewBuilder().AddVariable("product", CelVarType.Object("product")).Build();
        variable.Should().Throw<InvalidOperationException>().WithMessage("*\"product\"*AddObjectType*");

        Action field = () => CelEnvironment.NewBuilder()
            .AddObjectType("box", ("size", CelVarType.List(CelVarType.Object("dimensions"))))
            .Build();
        field.Should().Throw<InvalidOperationException>().WithMessage("*\"dimensions\"*");

        Action function = () => CelEnvironment.NewBuilder()
            .AddFunction("volume", "volume_box", CelVarType.Double, CelVarType.Object("box"))
            .Build();
        function.Should().Throw<InvalidOperationException>().WithMessage("*\"box\"*");
    }

    [Fact]
    public void AProtobufMessageTypeNeedsNoDeclaration()
    {
        // The default registry knows the well-known protobuf messages.
        CelEnvironment env = CelEnvironment.NewBuilder()
            .AddVariable("s", CelVarType.Object("google.protobuf.Struct"))
            .Build();
        env.Compile("s.a == \"x\"").Should().NotBeNull();
    }

    [Fact]
    public void BadDeclarationsAreRejected()
    {
        Action blankType = () => CelVarType.Object(" ");
        blankType.Should().Throw<ArgumentException>();

        Action blankName = () => CelEnvironment.NewBuilder().AddObjectType("", ("a", CelVarType.Int));
        blankName.Should().Throw<ArgumentException>();

        Action twice = () => CelEnvironment.NewBuilder()
            .AddObjectType("t", ("a", CelVarType.Int))
            .AddObjectType("t", ("b", CelVarType.Int));
        twice.Should().Throw<ArgumentException>().WithMessage("*already declared*");

        Action repeatedField = () => CelEnvironment.NewBuilder().AddObjectType("t", ("a", CelVarType.Int), ("a", CelVarType.String));
        repeatedField.Should().Throw<ArgumentException>().WithMessage("*twice*");

        Action blankField = () => CelEnvironment.NewBuilder().AddObjectType("t", (" ", CelVarType.Int));
        blankField.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AnEnvironmentWithoutObjectTypesIsUnchanged()
    {
        CelEnvironment env = CelEnvironment.NewBuilder().AddVariable("age", CelVarType.Int).Build();
        Cel2SqlConverter.Convert(env.Compile("age > 1")).Should().Be("age > 1");
        Action unknown = () => env.Compile("product.price > 1.0");
        unknown.Should().Throw<ConversionException>();
    }

    // --- JSON columns of a row-typed variable --------------------------------------------

    public static IEnumerable<object[]> JsonColumns()
    {
        const string deeper = "product.metadata.a.b.c == \"x\"";
        const string size = "size(product.tags) > 1";
        const string json = "product.attributes.size == \"L\"";
        // Only the last step is a text extraction. MySQL allows -> only after a column, so the
        // path is one; DuckDB 2.0 needs the chain in parentheses.
        yield return Case(deeper, TestDialects.PostgreSql, "product.metadata->'a'->'b'->>'c' = 'x'");
        yield return Case(deeper, TestDialects.MySql, "product.metadata->>'$.a.b.c' = 'x'");
        yield return Case(deeper, TestDialects.DuckDb, "(product.metadata->'a'->'b'->>'c') = 'x'");
        yield return Case(deeper, TestDialects.BigQuery,
            "JSON_VALUE(JSON_QUERY(JSON_QUERY(product.metadata, '$.a'), '$.b'), '$.c') = 'x'");
        yield return Case(size, TestDialects.PostgreSql, "jsonb_array_length(product.tags) > 1");
        yield return Case(size, TestDialects.MySql, "JSON_LENGTH(product.tags) > 1");
        yield return Case(size, TestDialects.Sqlite, "json_array_length(product.tags) > 1");
        yield return Case(size, TestDialects.DuckDb, "json_array_length(product.tags) > 1");
        // A JSON (not JSONB) column.
        yield return Case(json, TestDialects.PostgreSql, "product.attributes->>'size' = 'L'");
        yield return Case(json, TestDialects.MySql, "product.attributes->>'$.size' = 'L'");
        // A nested JSON array is reached as JSON, not as text, before its elements are taken.
        yield return Case("\"x\" in product.metadata.list", TestDialects.PostgreSql,
            "CASE jsonb_typeof(product.metadata->'list') WHEN 'array' THEN 'x' = ANY(ARRAY(SELECT jsonb_array_elements_text(product.metadata->'list'))) WHEN 'object' THEN product.metadata->'list'->'x' IS NOT NULL END");
    }

    [Theory]
    [MemberData(nameof(JsonColumns))]
    public void JsonColumnOfARowTypedVariable(string cel, string dialect, string expected) =>
        Convert(cel, dialect).Should().Be(expected);

    public static IEnumerable<object[]> JsonArrayComprehensions()
    {
        // A list held in JSON is unnested as JSON elements given as text.
        const string json = "product.labels.exists(l, l == \"a\")";
        const string filter = "size(product.tags.filter(t, t != \"x\")) > 0";
        yield return Case(json, TestDialects.PostgreSql,
            "EXISTS (SELECT 1 FROM json_array_elements_text(product.labels) AS l(l) WHERE l = 'a')");
        yield return Case(filter, TestDialects.PostgreSql,
            "CASE WHEN product.tags IS NOT NULL THEN COALESCE(ARRAY_LENGTH(ARRAY(SELECT t FROM jsonb_array_elements_text(product.tags) AS t(t) WHERE t IS DISTINCT FROM 'x'), 1), 0) END > 0");
        yield return Case(filter, TestDialects.DuckDb,
            "CASE WHEN product.tags IS NOT NULL THEN COALESCE(array_length(ARRAY(SELECT t FROM UNNEST(CAST(product.tags AS VARCHAR[])) AS _t(t) WHERE t IS DISTINCT FROM 'x')), 0) END > 0");
        yield return Case(filter, TestDialects.MySql,
            "CASE WHEN product.tags IS NOT NULL THEN COALESCE(JSON_LENGTH((SELECT JSON_ARRAYAGG(t.`$value`) FROM JSON_TABLE(product.tags, '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS t WHERE NOT (t.`$value` <=> 'x'))), 0) END > 0");
        yield return Case(filter, TestDialects.BigQuery,
            "CASE WHEN product.tags IS NOT NULL THEN ARRAY_LENGTH(ARRAY(SELECT t FROM UNNEST(JSON_VALUE_ARRAY(product.tags)) AS t WHERE t IS DISTINCT FROM 'x')) END > 0");
        yield return Case(filter, TestDialects.Spark,
            "array_size(filter(from_json(product.tags, 'ARRAY<STRING>'), t -> NOT (t <=> 'x'))) > 0");
    }

    [Theory]
    [MemberData(nameof(JsonArrayComprehensions))]
    public void ComprehensionOverAJsonArray(string cel, string dialect, string expected) =>
        Convert(cel, dialect).Should().Be(expected);

    public static IEnumerable<object[]> JsonLists()
    {
        // Elements that are JSON objects, whose fields the comprehension reads, are JSON values.
        const string field = "product.items.exists(i, i.sku.code == \"A1\")";
        const string hasOne = "product.items.exists(i, has(i.sku))";
        const string hasOneJson = "product.parts.exists(p, has(p.sku))";
        const string allNested = "product.parts.all(p, has(p.sku.code))";
        const string shadowed = "product.items.exists(i, has(i.sku) && [\"a\"].exists(i, i == \"a\"))";
        const string dynNested = "product.attributes.specs.finishes.exists(f, f == \"matte\")";
        const string dynOne = "product.metadata.labels.exists_one(l, l == \"new\")";
        yield return Case(field, TestDialects.PostgreSql,
            "EXISTS (SELECT 1 FROM jsonb_array_elements(product.items) AS i(i) WHERE i->'sku'->>'code' = 'A1')");
        yield return Case(field, TestDialects.MySql,
            "(SELECT COUNT(*) FROM JSON_TABLE(product.items, '$[*]' COLUMNS(`$value` JSON PATH '$')) AS i WHERE i.`$value`->>'$.sku.code' = 'A1') > 0");
        yield return Case(field, TestDialects.Sqlite,
            "EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(product.items)) AS i WHERE json_extract(i.\"$value\", '$.sku.code') = 'A1')");
        yield return Case(field, TestDialects.DuckDb,
            "EXISTS (SELECT 1 FROM UNNEST(CAST(product.items AS JSON[])) AS _t(i) WHERE (i->'sku'->>'code') = 'A1')");
        yield return Case(hasOne, TestDialects.PostgreSql,
            "EXISTS (SELECT 1 FROM jsonb_array_elements(product.items) AS i(i) WHERE i->'sku' IS NOT NULL)");
        yield return Case(hasOneJson, TestDialects.PostgreSql,
            "EXISTS (SELECT 1 FROM json_array_elements(product.parts) AS p(p) WHERE p->'sku' IS NOT NULL)");
        yield return Case(hasOne, TestDialects.MySql,
            "(SELECT COUNT(*) FROM JSON_TABLE(product.items, '$[*]' COLUMNS(`$value` JSON PATH '$')) AS i WHERE JSON_CONTAINS_PATH(i.`$value`, 'one', '$.sku')) > 0");
        // all() whose predicate reads a field of the element is FALSE NOT IN (SELECT p ...)
        // (conformance SPEC.md, "Missing keys and JSON null"), guarded as the repeated JSON field
        // may be NULL (suite v0.22.1, "NULL list columns").
        yield return Case(allNested, TestDialects.PostgreSql,
            "CASE WHEN product.parts IS NOT NULL THEN FALSE NOT IN (SELECT CASE WHEN json_typeof(p->'sku') = 'object' THEN p->'sku'->'code' IS NOT NULL END FROM json_array_elements(product.parts) AS p(p)) END");
        yield return Case(allNested, TestDialects.DuckDb,
            "CASE WHEN product.parts IS NOT NULL THEN FALSE NOT IN (SELECT CASE WHEN json_type(p->'sku') = 'OBJECT' THEN json_exists(p, '$.sku.code') END FROM UNNEST(CAST(product.parts AS JSON[])) AS _t(p)) END");
        // An inner comprehension's variable of the same name hides the JSON element.
        yield return Case(shadowed, TestDialects.PostgreSql,
            "EXISTS (SELECT 1 FROM jsonb_array_elements(product.items) AS i(i) WHERE i->'sku' IS NOT NULL AND EXISTS (SELECT 1 FROM UNNEST(ARRAY['a']) AS i WHERE i = 'a'))");
        // A dyn list inside a JSON column: elements compared as they are stay text.
        yield return Case(dynNested, TestDialects.PostgreSql,
            "EXISTS (SELECT 1 FROM json_array_elements_text(product.attributes->'specs'->'finishes') AS f(f) WHERE f = 'matte')");
        yield return Case(dynNested, TestDialects.MySql,
            "(SELECT COUNT(*) FROM JSON_TABLE(product.attributes->>'$.specs.finishes', '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS f WHERE f.`$value` = 'matte') > 0");
        yield return Case(dynNested, TestDialects.DuckDb,
            "EXISTS (SELECT 1 FROM UNNEST(CAST((product.attributes->'specs'->'finishes') AS VARCHAR[])) AS _t(f) WHERE f = 'matte')");
        yield return Case(dynNested, TestDialects.BigQuery,
            "EXISTS (SELECT 1 FROM UNNEST(JSON_VALUE_ARRAY(JSON_QUERY(JSON_QUERY(product.attributes, '$.specs'), '$.finishes'))) AS f WHERE f = 'matte')");
        yield return Case(dynNested, TestDialects.Spark,
            "exists(from_json(get_json_object(product.attributes, '$.specs.finishes'), 'ARRAY<STRING>'), f -> f = 'matte')");
        yield return Case(dynOne, TestDialects.PostgreSql,
            "(SELECT COUNT(*) FROM jsonb_array_elements_text(product.metadata->'labels') AS l(l) WHERE l = 'new') = 1");
        // has() on a path: jsonb_extract_path on jsonb, a chain of -> on json.
        yield return Case("has(product.attributes.specs.color)", TestDialects.PostgreSql,
            "product.attributes->'specs'->'color' IS NOT NULL");
        yield return Case("has(product.metadata.specs.color)", TestDialects.PostgreSql,
            "jsonb_extract_path(product.metadata, 'specs', 'color') IS NOT NULL");
    }

    [Theory]
    [MemberData(nameof(JsonLists))]
    public void JsonListsOfARowTypedVariable(string cel, string dialect, string expected) =>
        Convert(cel, dialect).Should().Be(expected);

    public static IEnumerable<object[]> DuckDbComprehensionWhere()
    {
        // On DuckDB the WHERE of a comprehension's subquery is a whole condition (conformance
        // SPEC.md, "JSON access on DuckDB"): a single-step access that begins it is bare, as at the
        // top level, and a comparison that is an operand of AND is not the whole condition.
        const string src = "UNNEST(CAST(product.items AS JSON[])) AS _t(i)";
        yield return new object[] { "product.items.exists(i, i.color == \"red\")",
            "EXISTS (SELECT 1 FROM " + src + " WHERE i->>'color' = 'red')" };
        // exists_one() over a list of objects reads its predicate as a value, twice: a JSON null
        // test whose comparison is parenthesized (conformance SPEC.md, "Missing keys and JSON null").
        const string color = "CASE WHEN json_type(i->'color') = 'NULL' THEN FALSE ELSE (i->>'color') = 'red' END";
        yield return new object[] { "product.items.exists_one(i, i.color == \"red\")",
            "(SELECT CASE WHEN COUNT(*) = COUNT(" + color + ") THEN COUNT(CASE WHEN " + color + " THEN 1 END) = 1 END FROM " + src + ")" };
        // all() reads its predicate in a select list, FALSE NOT IN (SELECT p ...), where the
        // comparison is the ELSE of the JSON null test and parenthesized.
        yield return new object[] { "product.items.all(i, i.color == \"red\")",
            "CASE WHEN product.items IS NOT NULL THEN FALSE NOT IN (SELECT CASE WHEN json_type(i->'color') = 'NULL' THEN FALSE ELSE (i->>'color') = 'red' END FROM " + src + ") END" };
        yield return new object[] { "size(product.items.filter(i, i.color == \"red\")) > 0",
            "CASE WHEN product.items IS NOT NULL THEN COALESCE(array_length(ARRAY(SELECT i FROM " + src + " WHERE i->>'color' = 'red')), 0) END > 0" };
        yield return new object[] { "product.items.exists(i, i.color == \"red\" && i.size == \"M\")",
            "EXISTS (SELECT 1 FROM " + src + " WHERE (i->>'color') = 'red' AND (i->>'size') = 'M')" };
        yield return new object[] { "product.items.exists(i, \"red\" == i.color)",
            "EXISTS (SELECT 1 FROM " + src + " WHERE 'red' = (i->>'color'))" };
        // The condition outside the subquery is unchanged.
        yield return new object[] { "product.name == \"a\" && product.items.exists(i, i.color == \"red\")",
            "product.name = 'a' AND EXISTS (SELECT 1 FROM " + src + " WHERE i->>'color' = 'red')" };
    }

    [Theory]
    [MemberData(nameof(DuckDbComprehensionWhere))]
    public void DuckDbComprehensionWhereIsAWholeCondition(string cel, string expected) =>
        Convert(cel, TestDialects.DuckDb).Should().Be(expected);

    // --- Nested access into a WithJsonVariables variable ---------------------------------

    private static readonly CelEnvironment ContextEnv = CelEnvironment.NewBuilder()
        .AddVariable("context", CelVarType.Map(CelVarType.String, CelVarType.Dyn))
        .Build();

    public static IEnumerable<object[]> JsonVariables()
    {
        const string one = "context.host == \"web-1\"";
        const string two = "context.server.host == \"web-1\"";
        yield return Case(one, TestDialects.PostgreSql, "context->>'host' = 'web-1'");
        yield return Case(one, TestDialects.MySql, "context->>'$.host' = 'web-1'");
        yield return Case(one, TestDialects.DuckDb, "context->>'host' = 'web-1'");
        yield return Case(two, TestDialects.PostgreSql, "context->'server'->>'host' = 'web-1'");
        yield return Case(two, TestDialects.MySql, "context->>'$.server.host' = 'web-1'");
        yield return Case(two, TestDialects.Sqlite, "json_extract(context, '$.server.host') = 'web-1'");
        yield return Case(two, TestDialects.DuckDb, "(context->'server'->>'host') = 'web-1'");
        yield return Case(two, TestDialects.BigQuery, "JSON_VALUE(JSON_QUERY(context, '$.server'), '$.host') = 'web-1'");
    }

    [Theory]
    [MemberData(nameof(JsonVariables))]
    public void NestedAccessIntoAJsonVariable(string cel, string dialect, string expected) =>
        Cel2SqlConverter.Convert(ContextEnv.Compile(cel),
            o => o.WithDialect(TestDialects.Get(dialect)).WithJsonVariables("context")).Should().Be(expected);
}
