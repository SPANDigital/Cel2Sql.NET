using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.22.0 rules that the suite's cases do not reach: JSON uints
/// in other places and large uint literals, nested and chained concatenations, Spark's guarded
/// filter(), duration totals inside arithmetic, NOT as an operand of other comparisons, lists of
/// lists on BigQuery, and the depth limit of the NULL test of a list.
/// </summary>
public class Cel2SqlConformanceV022FormsTest
{
    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddVariable("u", CelVarType.Map(CelVarType.String, CelVarType.Uint))
        .AddVariable("page", CelVarType.Map(CelVarType.String, CelVarType.String))
        .AddVariable("doc", CelVarType.Map(CelVarType.String, CelVarType.Map(CelVarType.String, CelVarType.List(CelVarType.String))))
        .AddVariable("ndoc", CelVarType.Map(CelVarType.String, CelVarType.List(CelVarType.Int)))
        .AddVariable("ldoc", CelVarType.Map(CelVarType.String, CelVarType.List(CelVarType.String)))
        .AddVariable("adult", CelVarType.Bool)
        .AddVariable("active", CelVarType.Bool)
        .AddVariable("age", CelVarType.Int)
        .AddVariable("created_at", CelVarType.Timestamp)
        .AddVariable("updated_at", CelVarType.Timestamp)
        .AddVariable("tags", CelVarType.List(CelVarType.String))
        .AddVariable("string_list", CelVarType.List(CelVarType.String))
        .AddMemberFunction("join", "list_join_string", CelVarType.String, CelVarType.List(CelVarType.String), CelVarType.String)
        .AddMemberFunction("split", "string_split_string_int", CelVarType.List(CelVarType.String),
            CelVarType.String, CelVarType.String, CelVarType.Int)
        .Build();

    private const string OpenSearch = "OpenSearch";

    private static Dialects.IDialect D(string dialect) =>
        dialect == OpenSearch ? new Dialects.OpenSearch.OpenSearchDialect() : TestDialects.Get(dialect);

    private static Action<ConvertOptions> Options(string dialect) =>
        o => o.WithDialect(D(dialect)).WithJsonVariables("u", "page", "doc", "ndoc", "ldoc");

    private static string Convert(string cel, string dialect) =>
        Cel2SqlConverter.Convert(Env.Compile(cel), Options(dialect));

    private static ConvertResult Bound(string cel, string dialect) =>
        Cel2SqlConverter.ConvertParameterized(Env.Compile(cel), Options(dialect));

    // --- JSON uints (SPEC.md, "JSON uints") -------------------------------------------------

    [Theory]
    [InlineData(TestDialects.MySql, "u.big in [1u, 2u]", "CAST(u->>'$.big' AS UNSIGNED) MEMBER OF(JSON_ARRAY(1, 2))")]
    [InlineData(TestDialects.PostgreSql, "10u / u.big == 1u", "DIV(10, NULLIF(CAST(u->>'big' AS NUMERIC), 0)) = 1")]
    [InlineData(TestDialects.DuckDb, "u.big / u.small == 1u", "CAST(u->>'big' AS UBIGINT) // NULLIF(CAST(u->>'small' AS UBIGINT), 0) = 1")]
    [InlineData(TestDialects.Spark, "u.big + 1u == 2u", "CAST(get_json_object(u, '$.big') AS DECIMAL(20, 0)) + 1 = 2")]
    [InlineData(TestDialects.PostgreSql, "u.big == 18446744073709551615u", "CAST(u->>'big' AS NUMERIC) = 18446744073709551615")]
    [InlineData(TestDialects.BigQuery, "u.big == 9223372036854775807u", "CAST(JSON_VALUE(u, '$.big') AS NUMERIC) = 9223372036854775807")]
    [InlineData(TestDialects.BigQuery, "u.big == 9223372036854775808u", "CAST(JSON_VALUE(u, '$.big') AS NUMERIC) = NUMERIC '9223372036854775808'")]
    public void JsonUintIsExactWhereverItIs(string dialect, string cel, string want) =>
        Convert(cel, dialect).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.Sqlite, "u.big == 1u")]
    [InlineData(OpenSearch, "u.big == 1u")]
    [InlineData(TestDialects.Spark, "u.big / 2u == 1u")]
    public void JsonUintIsRefusedWhereNoExactFormExists(string dialect, string cel)
    {
        Action convert = () => Convert(cel, dialect);
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    [Fact]
    public void UintAboveTheLargestLongIsBoundUnwrapped()
    {
        ConvertResult r = Bound("u.big == 18446744073709551615u", TestDialects.PostgreSql);
        r.Sql.Should().Be("CAST(u->>'big' AS NUMERIC) = $1");
        r.Parameters.Should().Equal(18446744073709551615UL);
        Bound("u.big == 7u", TestDialects.PostgreSql).Parameters.Should().Equal(7L);
    }

    // --- NULL lists in a concatenation (SPEC.md, "NULL lists in a concatenation") -----------

    [Theory]
    // A guarded concatenation tests every list once; the concatenations inside it are not
    // guarded again, and one of literals has no test.
    [InlineData(TestDialects.PostgreSql, "size(string_list + tags + [\"x\"]) == 1",
        "CARDINALITY(CASE WHEN string_list IS NOT NULL AND tags IS NOT NULL THEN string_list || tags || ARRAY['x'] END) = 1")]
    [InlineData(TestDialects.PostgreSql, "size([\"a\"] + [\"b\"]) == 2", "CARDINALITY(ARRAY['a'] || ARRAY['b']) = 2")]
    // An empty literal operand is left out on either side, [] + [] is [].
    [InlineData(TestDialects.PostgreSql, "size([] + string_list + []) == 0", "CARDINALITY(string_list) = 0")]
    [InlineData(TestDialects.Sqlite, "\"a\" in string_list + []", "'a' IN (SELECT value FROM json_each(string_list))")]
    // A chain L.filter(...).map(...) as an operand is tested by its source list.
    [InlineData(TestDialects.DuckDb, "\"z\" in string_list.filter(x, x != \"a\").map(x, x) + [\"z\"]",
        "'z' = ANY(CASE WHEN string_list IS NOT NULL THEN ARRAY(SELECT x FROM UNNEST(ARRAY(SELECT x FROM UNNEST(string_list) AS _t(x) WHERE x IS DISTINCT FROM 'a')) AS _t(x)) END || ['z'])")]
    // A map() of a literal list has no test, so it is not guarded; on MySQL it is still an empty array.
    [InlineData(TestDialects.MySql, "size([\"a\"].map(x, x) + tags) == 1",
        "JSON_LENGTH(JSON_MERGE_PRESERVE(COALESCE((SELECT JSON_ARRAYAGG(x.`$value`) FROM JSON_TABLE(JSON_ARRAY('a'), '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS x), JSON_ARRAY()), tags)) = 1")]
    // An empty concatenation does not hide a built-list operand: it is guarded as an operand.
    [InlineData(TestDialects.MySql, "size((string_list.filter(x, x != \"unique\") + []) + [\"z\"]) == 1",
        "JSON_LENGTH(JSON_MERGE_PRESERVE(CASE WHEN string_list IS NOT NULL THEN COALESCE((SELECT JSON_ARRAYAGG(x.`$value`) FROM JSON_TABLE(string_list, '$[*]' COLUMNS(`$value` TEXT PATH '$')) AS x WHERE NOT (x.`$value` <=> 'unique')), JSON_ARRAY()) END, JSON_ARRAY('z'))) = 1")]
    [InlineData(TestDialects.DuckDb, "size((string_list.filter(x, x != \"unique\") + []) + [\"z\"]) == 1",
        "array_length(CASE WHEN string_list IS NOT NULL THEN ARRAY(SELECT x FROM UNNEST(string_list) AS _t(x) WHERE x IS DISTINCT FROM 'unique') END || ['z']) = 1")]
    [InlineData(TestDialects.PostgreSql, "size((string_list.filter(x, x != \"unique\") + []) + [\"z\"]) == 1",
        "CARDINALITY(CASE WHEN string_list IS NOT NULL THEN ARRAY(SELECT x FROM UNNEST(string_list) AS x WHERE x IS DISTINCT FROM 'unique') || ARRAY['z'] END) = 1")]
    public void Concatenations(string dialect, string cel, string want) =>
        Convert(cel, dialect).Should().Be(want);

    [Fact]
    public void ConcatenationWrittenMoreThanOnceKeepsItsGuardInEveryCopy()
    {
        // A split with a limit writes its string four times, each a join of the concatenation.
        string sql = Convert("([\"x\"] + string_list).join(\",\").split(\" \", 2)[0] == \"x\"", TestDialects.PostgreSql);
        const string guarded = "CASE WHEN string_list IS NOT NULL THEN ARRAY['x'] || string_list END";
        int copies = (sql.Length - sql.Replace("ARRAY['x'] || string_list", "").Length) / "ARRAY['x'] || string_list".Length;
        copies.Should().BeGreaterThan(1);
        ((sql.Length - sql.Replace(guarded, "").Length) / guarded.Length).Should().Be(copies);
    }

    [Fact]
    public void NullTestOfANestedConditionalCountsTowardTheDepthLimit()
    {
        CelAst ast = Env.Compile(
            "size((adult ? tags : (active ? tags : (age > 1 ? tags : string_list))) + [\"x\"]) == 1");
        Action convert = () => Cel2SqlConverter.Convert(ast, o => o.WithMaxDepth(5));
        convert.Should().Throw<ConversionException>();
        Cel2SqlConverter.Convert(ast, o => o.WithMaxDepth(30)).Should().StartWith("CARDINALITY(CASE WHEN CASE adult WHEN TRUE");
    }

    [Theory]
    [InlineData("size([[\"a\"]]) == 1")]
    [InlineData("size(string_list.map(x, [x])) == 1")]
    public void BigQueryRefusesListsOfLists(string cel)
    {
        Action convert = () => Convert(cel, TestDialects.BigQuery);
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    // --- Spark filter() (SPEC.md, "Comprehensions on Spark") --------------------------------

    [Fact]
    public void SparkFilterWithoutAFailureTestIsNotGuarded() =>
        Convert("size(string_list.filter(x, x != \"a\")) == 0", TestDialects.Spark)
            .Should().Be("array_size(filter(string_list, x -> NOT (x <=> 'a'))) = 0");

    [Fact]
    public void SparkOnlyTheFilterWhosePredicateHasAFailureTestIsGuarded() =>
        // The outer filter's predicate has no test; the test inside its receiver does not count.
        Convert("size(string_list.filter(x, x != page.title).filter(y, true)) == 0", TestDialects.Spark)
            .Should().Be("array_size(filter(aggregate(string_list, CAST(array() AS ARRAY<STRING>), (__result__, x) -> CASE "
                + "CASE WHEN get_json_object(page, '$.title') IS NOT NULL THEN NOT (x <=> get_json_object(page, '$.title')) END "
                + "WHEN TRUE THEN concat(__result__, array(x)) WHEN FALSE THEN __result__ END), y -> TRUE)) = 0");

    [Fact]
    public void SparkFilterWithAFailureTestIsGuardedAndBindsAgain()
    {
        ConvertResult r = Bound("size(string_list.filter(x, x != page.title + \"!\")) == 0", TestDialects.Spark);
        // The single-pass aggregate (suite v0.23.0) writes the predicate once, so each value is bound once.
        r.Sql.Should().Be("array_size(aggregate(string_list, CAST(array() AS ARRAY<STRING>), (__result__, x) -> CASE "
            + "CASE WHEN concat(get_json_object(page, '$.title'), ?) IS NOT NULL THEN NOT (x <=> concat(get_json_object(page, "
            + "'$.title'), ?)) END WHEN TRUE THEN concat(__result__, array(x)) WHEN FALSE THEN __result__ END)) = ?");
        r.Parameters.Should().Equal("!", "!", 0L);
    }

    // --- Duration accessors (SPEC.md, "Duration accessors") ---------------------------------

    [Theory]
    [InlineData(TestDialects.Spark, "age - (updated_at - created_at).getMinutes() == 1",
        "age - (unix_micros(timestamp_micros(0) + (updated_at - created_at)) div 60000000) = 1")]
    [InlineData(TestDialects.PostgreSql, "age - duration(\"90m\").getMinutes() == 1",
        "age - TRUNC(EXTRACT(EPOCH FROM INTERVAL '90 MINUTE') / 60) = 1")]
    // In integer / and %, a total that is not an integer (DuckDB's DOUBLE, PostgreSQL's numeric)
    // is cast, so that // truncates; BigQuery's DIV and Spark's div are integers already.
    [InlineData(TestDialects.DuckDb, "duration(\"1500ms\").getMilliseconds() / 2 == 750",
        "(epoch_us(INTERVAL 1500 MILLISECOND) // 1000) // 2 = 750")]
    [InlineData(TestDialects.DuckDb, "duration(\"5s\").getSeconds() / 2 == 2",
        "(epoch_us(INTERVAL 5 SECOND) // 1000000) // 2 = 2")]
    [InlineData(TestDialects.DuckDb, "duration(\"5s\").getSeconds() % 2 == 1",
        "MOD(epoch_us(INTERVAL 5 SECOND) // 1000000, 2) = 1")]
    [InlineData(TestDialects.PostgreSql, "duration(\"5s\").getSeconds() / 2 == 2",
        "CAST(TRUNC(EXTRACT(EPOCH FROM INTERVAL '5 SECOND')) AS BIGINT) / 2 = 2")]
    [InlineData(TestDialects.BigQuery, "duration(\"5s\").getSeconds() / 2 == 2",
        "DIV(DIV(UNIX_MICROS(TIMESTAMP_MICROS(0) + INTERVAL 5 SECOND), 1000000), 2) = 2")]
    [InlineData(TestDialects.Spark, "duration(\"5s\").getSeconds() / 2 == 2",
        "(unix_micros(timestamp_micros(0) + INTERVAL 5 SECOND) div 1000000) div 2 = 2")]
    public void DurationTotalsInArithmetic(string dialect, string cel, string want) =>
        Convert(cel, dialect).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.Sqlite)]
    [InlineData(OpenSearch)]
    public void DurationAccessorIsRefusedWithoutIntervalValues(string dialect)
    {
        Action convert = () => Convert("(updated_at - created_at).getHours() == 1", dialect);
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    // --- Small fixes (SPEC.md, "Negation as an operand", "JSON lists") ----------------------

    [Theory]
    [InlineData(TestDialects.MySql, "(!adult) == (!active)", "(NOT adult) = (NOT active)")]
    [InlineData(TestDialects.Spark, "active != !adult", "active != (NOT adult)")]
    [InlineData(OpenSearch, "(!adult) == active", "(adult = false) = active")]
    public void NegationAsAComparisonOperand(string dialect, string cel, string want) =>
        Convert(cel, dialect).Should().Be(want);

    [Theory]
    [InlineData(TestDialects.PostgreSql, "CASE WHEN jsonb_typeof(doc->'a'->'labels') = 'array' THEN doc->'a'->'labels'->>2 END = 'x'")]
    [InlineData(TestDialects.MySql, "CASE WHEN JSON_TYPE(doc->'$.a.labels') = 'ARRAY' THEN doc->>'$.a.labels[2]' END = 'x'")]
    [InlineData(TestDialects.Sqlite, "json_extract(doc, '$.a.labels[2]') = 'x'")]
    [InlineData(TestDialects.DuckDb, "(doc->'a'->'labels'->>2) = 'x'")]
    [InlineData(TestDialects.BigQuery, "JSON_VALUE(doc, '$.a.labels[2]') = 'x'")]
    [InlineData(TestDialects.Spark, "get_json_object(doc, '$.a.labels[2]') = 'x'")]
    public void JsonListIndexOnALongerPath(string dialect, string want) =>
        Convert("doc.a.labels[2] == \"x\"", dialect).Should().Be(want);

    // An index into a JSON list is a JSON value like any other: a number in the numeric form, the
    // integer type in integer division, parenthesized on the right of || (PostgreSQL) and
    // wherever a JSON access is on DuckDB.
    [Theory]
    [InlineData(TestDialects.PostgreSql, "ndoc.nums[0] == 1", "(CASE WHEN jsonb_typeof(ndoc->'nums') = 'array' THEN ndoc->'nums'->>0 END)::numeric = 1")]
    [InlineData(TestDialects.PostgreSql, "ndoc.nums[0] / 2 == 1", "CAST(CASE WHEN jsonb_typeof(ndoc->'nums') = 'array' THEN ndoc->'nums'->>0 END AS BIGINT) / 2 = 1")]
    [InlineData(TestDialects.PostgreSql, "\"prefix\" + ldoc.labels[0] == \"px\"", "'prefix' || (CASE WHEN jsonb_typeof(ldoc->'labels') = 'array' THEN ldoc->'labels'->>0 END) = 'px'")]
    [InlineData(TestDialects.Sqlite, "ndoc.nums[0] == 1", "(json_extract(ndoc, '$.nums[0]')) + 0 = 1")]
    [InlineData(TestDialects.Sqlite, "ndoc.nums[0] / 2 == 1", "CAST(json_extract(ndoc, '$.nums[0]') AS INTEGER) / 2 = 1")]
    [InlineData(TestDialects.Sqlite, "\"prefix\" + ldoc.labels[0] == \"px\"", "'prefix' || json_extract(ldoc, '$.labels[0]') = 'px'")]
    [InlineData(TestDialects.MySql, "ndoc.nums[0] == 1", "(CASE WHEN JSON_TYPE(ndoc->'$.nums') = 'ARRAY' THEN ndoc->>'$.nums[0]' END) + 0 = 1")]
    [InlineData(TestDialects.DuckDb, "ndoc.nums[0] == 1", "(ndoc->'nums'->>0)::DOUBLE = 1")]
    [InlineData(TestDialects.DuckDb, "\"prefix\" + ldoc.labels[0] == \"px\"", "'prefix' || (ldoc->'labels'->>0) = 'px'")]
    public void JsonListIndexIsAJsonValue(string dialect, string cel, string want) =>
        Convert(cel, dialect).Should().Be(want);

    // A concatenation with an empty literal is its other operand before anything is decided
    // about it, so a NULL list there is guarded as it is alone.
    [Theory]
    [InlineData(TestDialects.Sqlite, "!(\"a\" in string_list + [])",
        "NOT (CASE WHEN string_list IS NOT NULL THEN 'a' IN (SELECT value FROM json_each(string_list)) END)")]
    [InlineData(TestDialects.Sqlite, "!(\"a\" in [] + string_list)",
        "NOT (CASE WHEN string_list IS NOT NULL THEN 'a' IN (SELECT value FROM json_each(string_list)) END)")]
    [InlineData(TestDialects.DuckDb, "!(\"a\" in string_list + [])",
        "NOT (CASE WHEN string_list IS NOT NULL THEN 'a' = ANY(string_list) END)")]
    [InlineData(TestDialects.Sqlite, "(string_list + []).all(x, x != \"a\")",
        "CASE WHEN string_list IS NOT NULL THEN NOT EXISTS (SELECT 1 FROM (SELECT value AS \"$value\", type AS \"$type\" FROM json_each(string_list)) AS x WHERE NOT (x.\"$value\" IS NOT 'a')) END")]
    [InlineData(TestDialects.PostgreSql, "!(string_list + []).exists(x, x == \"a\")",
        "NOT (CASE WHEN string_list IS NOT NULL THEN EXISTS (SELECT 1 FROM UNNEST(string_list) AS x WHERE x = 'a') END)")]
    public void EmptyConcatenationIsItsOtherOperandForGuards(string dialect, string cel, string want) =>
        Convert(cel, dialect).Should().Be(want);

    // A list held in JSON beside a native list is converted to the native list first (PostgreSQL
    // has no jsonb || text[]); MySQL keeps the JSON array. The NULL guard stays.
    [Theory]
    [InlineData("product", TestDialects.PostgreSql, "size(product.notes + [\"x\"]) == 1",
        "CARDINALITY(CASE WHEN product.notes IS NOT NULL THEN ARRAY(SELECT jsonb_array_elements_text(product.notes)) || ARRAY['x'] END) = 1")]
    [InlineData("product", TestDialects.DuckDb, "size(product.notes + [\"x\"]) == 1",
        "array_length(CAST(product.notes AS VARCHAR[]) || ['x']) = 1")]
    [InlineData("product", TestDialects.BigQuery, "size(product.notes + [\"x\"]) == 1",
        "ARRAY_LENGTH(JSON_VALUE_ARRAY(product.notes) || ['x']) = 1")]
    [InlineData("product", TestDialects.Spark, "size(product.notes + [\"x\"]) == 1",
        "array_size(from_json(product.notes, 'ARRAY<STRING>') || array('x')) = 1")]
    [InlineData("product", TestDialects.MySql, "size(product.notes + [\"x\"]) == 1",
        "JSON_LENGTH(JSON_MERGE_PRESERVE(product.notes, JSON_ARRAY('x'))) = 1")]
    [InlineData("product", TestDialects.PostgreSql, "\"x\" in product.notes + product.sizes",
        "'x' = ANY(CASE WHEN product.notes IS NOT NULL AND product.sizes IS NOT NULL THEN ARRAY(SELECT jsonb_array_elements_text(product.notes)) || product.sizes END)")]
    [InlineData("default", TestDialects.PostgreSql, "\"y\" in doc.labels + [\"z\"]",
        "'y' = ANY(CASE WHEN doc->'labels' IS NOT NULL THEN ARRAY(SELECT jsonb_array_elements_text(doc->'labels')) || ARRAY['z'] END)")]
    [InlineData("default", TestDialects.DuckDb, "\"y\" in doc.labels + [\"z\"]",
        "'y' = ANY((CAST(doc->'labels' AS VARCHAR[])) || ['z'])")]
    [InlineData("default", TestDialects.BigQuery, "\"y\" in doc.labels + [\"z\"]",
        "'y' IN UNNEST(JSON_VALUE_ARRAY(JSON_QUERY(doc, '$.labels')) || ['z'])")]
    [InlineData("default", TestDialects.Spark, "\"y\" in doc.labels + [\"z\"]",
        "array_contains(from_json(get_json_object(doc, '$.labels'), 'ARRAY<STRING>') || array('z'), 'y')")]
    [InlineData("default", TestDialects.MySql, "\"y\" in doc.labels + [\"z\"]",
        "JSON_OVERLAPS(JSON_ARRAY('y'), JSON_MERGE_PRESERVE(doc->'$.labels', JSON_ARRAY('z')))")]
    // Membership in a concatenation away from the top is guarded where the dialect's membership
    // is false for a NULL list (DuckDB takes a NULL list as empty in ||; BigQuery's UNNEST of NULL
    // has no rows); at the top, and where membership is NULL already, it is not.
    [InlineData("default", TestDialects.DuckDb, "!(\"y\" in string_list + [\"z\"])",
        "NOT (CASE WHEN string_list IS NOT NULL THEN 'y' = ANY(string_list || ['z']) END)")]
    [InlineData("default", TestDialects.DuckDb, "\"y\" in string_list + [\"z\"]", "'y' = ANY(string_list || ['z'])")]
    [InlineData("default", TestDialects.DuckDb, "!(\"y\" in doc.labels + [\"z\"])",
        "NOT (CASE WHEN (doc->'labels') IS NOT NULL THEN 'y' = ANY((CAST(doc->'labels' AS VARCHAR[])) || ['z']) END)")]
    [InlineData("product", TestDialects.DuckDb, "!(\"y\" in product.sizes + [\"z\"])",
        "NOT (CASE WHEN product.sizes IS NOT NULL THEN 'y' = ANY(product.sizes || ['z']) END)")]
    [InlineData("product", TestDialects.DuckDb, "!(\"y\" in product.notes + product.sizes)",
        "NOT (CASE WHEN product.notes IS NOT NULL AND product.sizes IS NOT NULL THEN 'y' = ANY(CAST(product.notes AS VARCHAR[]) || product.sizes) END)")]
    [InlineData("default", TestDialects.BigQuery, "!(\"y\" in doc.labels + [\"z\"])",
        "NOT (CASE WHEN JSON_QUERY(doc, '$.labels') IS NOT NULL THEN 'y' IN UNNEST(JSON_VALUE_ARRAY(JSON_QUERY(doc, '$.labels')) || ['z']) END)")]
    // A BigQuery list column is never NULL, so it has no test (suite v0.23.1).
    [InlineData("default", TestDialects.BigQuery, "!(\"y\" in string_list + [\"z\"])", "NOT ('y' IN UNNEST(string_list || ['z']))")]
    [InlineData("default", TestDialects.Spark, "!(\"y\" in string_list + [\"z\"])", "NOT (array_contains(string_list || array('z'), 'y'))")]
    [InlineData("default", TestDialects.PostgreSql, "!(\"y\" in string_list + [\"z\"])",
        "NOT ('y' = ANY(CASE WHEN string_list IS NOT NULL THEN string_list || ARRAY['z'] END))")]
    public void JsonListConcatenatedWithANativeListIsConvertedFirst(string env, string dialect, string cel, string want)
    {
        var spec = Cel2Sql.Conformance.ConformanceSuite.Instance.Environments[env];
        Cel2SqlConverter.Convert(Cel2Sql.Conformance.ConformanceEnvironments.Build(spec, false).Compile(cel),
                Cel2Sql.Conformance.ConformanceEnvironments.Options(spec, D(dialect)))
            .Should().Be(want);
    }

    [Fact]
    public void JsonListOfNumbersConcatenatedWithANativeListIsATypedArray()
    {
        // Suite v0.23.0 (SPEC.md, "JSON lists", JSON lists of numbers): a declared number list
        // is a native array of that type; before, it was refused.
        Convert("size(ndoc.nums + [1]) == 1", TestDialects.PostgreSql).Should().Be(
            "CARDINALITY(CASE WHEN ndoc->'nums' IS NOT NULL THEN CAST(ARRAY(SELECT jsonb_array_elements_text(ndoc->'nums')) "
            + "AS BIGINT[]) || ARRAY[1] END) = 1");
        Convert("size(ndoc.nums + [1]) == 1", TestDialects.MySql).Should().StartWith("JSON_LENGTH(JSON_MERGE_PRESERVE(");
    }

    [Fact]
    public void JsonListIndexIsRefusedOnOpenSearch()
    {
        Action convert = () => Convert("doc.a.labels[0] == \"x\"", OpenSearch);
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }
}
