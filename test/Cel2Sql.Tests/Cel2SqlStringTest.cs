using AwesomeAssertions;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// String function tests covering startsWith, endsWith, contains, and size
/// operations across all 5 SQL dialects. Mirrors Cel2SqlStringTest.java.
/// </summary>
public class Cel2SqlStringTest
{
    public static IEnumerable<object[]> StringCases()
    {
        // startsWith, endsWith, contains and size("test") on all 5 dialects are asserted by the
        // conformance suite (conformance/cases/strings.yaml).

        // size of a string, in characters: LENGTH everywhere except MySQL, where LENGTH counts
        // bytes and CHAR_LENGTH counts characters.
        foreach (var c in LengthCases("size_string_var", "name.size()", "name")) yield return c;
        foreach (var c in LengthCases("size_string_global", "size(name)", "name")) yield return c;
    }

    private static IEnumerable<object[]> LengthCases(string name, string cel, string operand)
    {
        foreach (var dialect in TestDialects.FiveSqlDialects)
        {
            string function = dialect == TestDialects.MySql ? "CHAR_LENGTH" : "LENGTH";
            yield return Case(name, cel, dialect, function + "(" + operand + ")");
        }
    }

    private static object[] Case(string name, string cel, string dialectName, string sql) =>
        new object[] { name, cel, dialectName, sql };

    [Theory]
    [MemberData(nameof(StringCases))]
    public void String(string name, string celExpr, string dialectName, string expectedSql)
    {
        var ast = CelTestEnv.Compile(celExpr);
        var sql = Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialectName)));
        sql.Should().Be(expectedSql, "{0}: CEL '{1}' [{2}]", name, celExpr, dialectName);
    }

    private static readonly Cel2Sql.Cel.CelEnvironment SplitEnv = BuildSplitEnv();

    private static Cel2Sql.Cel.CelEnvironment BuildSplitEnv()
    {
        var s = Cel2Sql.Cel.CelVarType.String;
        var b = Cel2Sql.Cel.CelEnvironment.NewBuilder().AddVariable("name", s);
        b.AddMemberFunction("split", "string_split_string", Cel2Sql.Cel.CelVarType.List(s), s, s);
        b.AddMemberFunction("split", "string_split_string_int", Cel2Sql.Cel.CelVarType.List(s), s, s, Cel2Sql.Cel.CelVarType.Int);
        return b.Build();
    }

    /// <summary>
    /// MySQL has no function that splits a string into an array, so split() is refused rather
    /// than written as JSON_ARRAY(str), which ignored the delimiter and was always one element.
    /// </summary>
    [Theory]
    [InlineData("name.split(\" \").size() == 3")]
    [InlineData("\"a,b,c\".split(\",\").size() == 3")]
    [InlineData("\"a\" in name.split(\",\")")]
    [InlineData("name.split(\" \", 2).size() == 2")]
    public void MySql_SplitIsUnsupported(string celExpr)
    {
        var ast = CelTestEnv.Compile(SplitEnv, celExpr);
        var dialect = TestDialects.Get(TestDialects.MySql);

        var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(dialect));
        convert.Should().Throw<Cel2Sql.Errors.ConversionException>()
            .Which.UserMessage.Should().Be("Unsupported operation");

        var parameterized = () => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(dialect));
        parameterized.Should().Throw<Cel2Sql.Errors.ConversionException>()
            .Which.UserMessage.Should().Be("Unsupported operation");
    }

    /// <summary>
    /// size() of a split() takes no COALESCE(..., 0), which made the length of a NULL string's
    /// split 0, where CEL fails on null.split(); on PostgreSQL it is CARDINALITY, as
    /// ARRAY_LENGTH(a, 1) is NULL for an empty array (conformance SPEC.md, "Splitting a
    /// string"). The size of a split with a limit takes the same form (conformance
    /// strings/split_limit_*). The size of a list column takes none either (Cel2SqlArrayTest).
    /// </summary>
    [Theory]
    [InlineData("size(name.split(\" \")) < 1", TestDialects.PostgreSql,
        "CARDINALITY(regexp_split_to_array(name, '***=' || ' ')) < 1")]
    [InlineData("size(name.split(\" \")) < 1", TestDialects.DuckDb,
        "array_length(STRING_SPLIT(name, ' ')) < 1")]
    [InlineData("size(name.split(\" \")) < 1", TestDialects.BigQuery,
        "ARRAY_LENGTH(SPLIT(name, ' ')) < 1")]
    [InlineData("size(name.split(\" \")) < 1", TestDialects.Spark,
        "array_size(split(name, ' ')) < 1")]
    public void SplitSizeTakesNoCoalesce(string cel, string dialect, string expected) =>
        Cel2SqlConverter.Convert(CelTestEnv.Compile(SplitEnv, cel), o => o.WithDialect(TestDialects.Get(dialect)))
            .Should().Be(expected);

    /// <summary>
    /// A split with a limit of 0 or 1 is a CASE, which an index puts in parentheses on every
    /// dialect, Spark included (conformance SPEC.md, "Splitting a string"; the suite indexes
    /// only a limit of 2).
    /// </summary>
    [Theory]
    [InlineData("name.split(\" \", 1)[0] == name", TestDialects.PostgreSql,
        "(CASE WHEN name IS NOT NULL THEN ARRAY[name] END)[1] = name")]
    [InlineData("name.split(\" \", 1)[0] == name", TestDialects.DuckDb,
        "(CASE WHEN name IS NOT NULL THEN [name] END)[1] = name")]
    [InlineData("name.split(\" \", 1)[0] == name", TestDialects.BigQuery,
        "(CASE WHEN name IS NOT NULL THEN [name] END)[SAFE_OFFSET(0)] = name")]
    [InlineData("name.split(\" \", 1)[0] == name", TestDialects.Spark,
        "get((CASE WHEN name IS NOT NULL THEN array(name) END), 0) = name")]
    [InlineData("\"a\" in name.split(\" \", 0)", TestDialects.Spark,
        "array_contains(CASE WHEN name IS NOT NULL THEN CAST(array() AS ARRAY<STRING>) END, 'a')")]
    public void SplitWithLimitOfAtMostOne(string cel, string dialect, string expected) =>
        Cel2SqlConverter.Convert(CelTestEnv.Compile(SplitEnv, cel), o => o.WithDialect(TestDialects.Get(dialect)))
            .Should().Be(expected);

    /// <summary>
    /// The limit of a split is never bound: it decides the form. On Spark, whose split takes it,
    /// it is a number in the SQL; the delimiter is bound (the suite does not assert Spark's
    /// parameters for strings/split_limit_rest).
    /// </summary>
    [Fact]
    public void SplitLimitIsNotBound()
    {
        ConvertResult r = Cel2SqlConverter.ConvertParameterized(
            CelTestEnv.Compile(SplitEnv, "name.split(\" \", 2)[1] == \"test now\""),
            o => o.WithDialect(TestDialects.Get(TestDialects.Spark)));
        r.Sql.Should().Be("get(split(name, ?, 2), 1) = ?");
        r.Parameters.Should().Equal(" ", "test now");
    }

    /// <summary>
    /// A limit that is not a literal is refused on every dialect (conformance
    /// strings/split_limit_expression asserts the four that split), with the user message of
    /// an unsupported expression where the dialect splits.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.DuckDb)]
    [InlineData(TestDialects.BigQuery)]
    [InlineData(TestDialects.Spark)]
    public void SplitLimitMustBeALiteral(string dialect)
    {
        var ast = CelTestEnv.Compile(SplitEnv, "name.split(\" \", size(name)).size() == 2");
        var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(dialect)));
        convert.Should().Throw<Cel2Sql.Errors.ConversionException>()
            .Which.UserMessage.Should().Be(Cel2Sql.Errors.ErrorMessages.UnsupportedExpression);
    }

    private static readonly Cel2Sql.Cel.CelEnvironment ExtEnv = BuildExtEnv();

    private static Cel2Sql.Cel.CelEnvironment BuildExtEnv()
    {
        var s = Cel2Sql.Cel.CelVarType.String;
        var i = Cel2Sql.Cel.CelVarType.Int;
        return Cel2Sql.Cel.CelEnvironment.NewBuilder()
            .AddVariable("name", s)
            .AddVariable("email", s)
            .AddVariable("age", i)
            .AddMemberFunction("charAt", "string_char_at_int", s, s, i)
            .AddMemberFunction("substring", "string_substring_int", s, s, i)
            .AddMemberFunction("substring", "string_substring_int_int", s, s, i, i)
            .AddMemberFunction("indexOf", "string_index_of_string_int", i, s, s, i)
            .AddMemberFunction("lastIndexOf", "string_last_index_of_string", i, s, s)
            .AddMemberFunction("lastIndexOf", "string_last_index_of_string_int", i, s, s, i)
            .AddMemberFunction("reverse", "string_reverse", s, s)
            .Build();
    }

    private static string ExtSql(string cel, string dialect) =>
        Cel2SqlConverter.Convert(ExtEnv.Compile(cel), o => o.WithDialect(TestDialects.Get(dialect)));

    /// <summary>
    /// indexOf() with an offset folds a literal offset into the SUBSTRING position in the
    /// parameterized conversion too, as substring() folds a literal start; the offset added
    /// back is bound (strings/index_of_offset_* in the suite check the inline text only).
    /// long.MaxValue, whose + 1 does not fit in a long, is not folded.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "name.indexOf(\"o\", 2) == 3",
        "CASE WHEN POSITION($1 IN SUBSTRING(name, 3)) > 0 THEN POSITION($2 IN SUBSTRING(name, 3)) + $3 - 1 ELSE -1 END = $4")]
    [InlineData(TestDialects.Sqlite, "name.indexOf(\"o\", 0) == 1",
        "CASE WHEN INSTR(SUBSTRING(name, 1), ?) > 0 THEN INSTR(SUBSTRING(name, 1), ?) + ? - 1 ELSE -1 END = ?")]
    [InlineData(TestDialects.BigQuery, "name.indexOf(\"o\", 2) == 3",
        "CASE WHEN STRPOS(SUBSTRING(name, 3), @p1) > 0 THEN STRPOS(SUBSTRING(name, 3), @p2) + @p3 - 1 ELSE -1 END = @p4")]
    [InlineData(TestDialects.MySql, "name.indexOf(\"o\", 9223372036854775807) == -1",
        "CASE WHEN POSITION(? IN SUBSTRING(name, ? + 1)) > 0 THEN POSITION(? IN SUBSTRING(name, ? + 1)) + ? - 1 ELSE -1 END = ?")]
    public void IndexOfFoldsALiteralOffset(string dialect, string cel, string expected)
    {
        ConvertResult result = Cel2SqlConverter.ConvertParameterized(ExtEnv.Compile(cel), o => o.WithDialect(TestDialects.Get(dialect)));
        result.Sql.Should().Be(expected);
    }

    [Fact]
    public void IndexOfDoesNotFoldTheLargestOffset() =>
        ExtSql("name.indexOf(\"o\", 9223372036854775807) == -1", TestDialects.DuckDb).Should().Be(
            "CASE WHEN POSITION('o' IN SUBSTRING(name, 9223372036854775807 + 1)) > 0 THEN POSITION('o' IN SUBSTRING(name, 9223372036854775807 + 1)) + 9223372036854775807 - 1 ELSE -1 END = -1");

    [Theory]
    [InlineData(TestDialects.BigQuery, "CASE WHEN STRPOS(REVERSE(name), REVERSE('o')) > 0 THEN LENGTH(name) - STRPOS(REVERSE(name), REVERSE('o')) - LENGTH('o') + 1 ELSE -1 END = 1")]
    [InlineData(TestDialects.DuckDb, "CASE WHEN POSITION(REVERSE('o') IN REVERSE(name)) > 0 THEN LENGTH(name) - POSITION(REVERSE('o') IN REVERSE(name)) - LENGTH('o') + 1 ELSE -1 END = 1")]
    public void LastIndexOfUsesTheDialectsPosition(string dialect, string expected) =>
        ExtSql("name.lastIndexOf(\"o\") == 1", dialect).Should().Be(expected);

    /// <summary>
    /// PostgreSQL's SUBSTRING takes integer and has no bigint overload; a bound parameter is a
    /// bigint (Npgsql sends a long as int8), so a start or length that is not an integer literal
    /// is cast to INTEGER. Integer literals are written as they were.
    /// </summary>
    [Theory]
    [InlineData("name.indexOf(\"o\", age - 43) == 3",
        "CASE WHEN POSITION($1 IN SUBSTRING(name, CAST(age - $2 AS INTEGER) + 1)) > 0 THEN POSITION($3 IN SUBSTRING(name, CAST(age - $4 AS INTEGER) + 1)) + age - $5 - 1 ELSE -1 END = $6")]
    [InlineData("name.lastIndexOf(\"o\", 2) == 1",
        "CASE WHEN LENGTH(name) > $1 AND POSITION(REVERSE($2) IN REVERSE(SUBSTRING(name, 1, CAST($3 AS INTEGER) + LENGTH($4)))) > 0 THEN LENGTH(SUBSTRING(name, 1, CAST($5 AS INTEGER) + LENGTH($6))) - POSITION(REVERSE($7) IN REVERSE(SUBSTRING(name, 1, CAST($8 AS INTEGER) + LENGTH($9)))) - LENGTH($10) + 1 ELSE -1 END = $11")]
    [InlineData("name.substring(1, size(name)) == \"ob\"",
        "SUBSTRING(name, 2, CAST(LENGTH(name) AS INTEGER) - 1) = $1")]
    [InlineData("name.substring(size(name) - 2, size(name)) == \"ob\"",
        "SUBSTRING(name, CAST(LENGTH(name) - $1 AS INTEGER) + 1, CAST(LENGTH(name) AS INTEGER) - CAST(LENGTH(name) - $2 AS INTEGER)) = $3")]
    [InlineData("name.substring(age - 44) == \"ob\"",
        "SUBSTRING(name, CAST(age - $1 AS INTEGER) + 1) = $2")]
    [InlineData("name.charAt(age - 44) == \"o\"",
        "SUBSTRING(name, CAST(age - $1 AS INTEGER) + 1, 1) = $2")]
    [InlineData("name.substring(1, 3) == \"ob\"", "SUBSTRING(name, 2, 2) = $1")]
    [InlineData("name.charAt(1) == \"o\"", "SUBSTRING(name, 2, 1) = $1")]
    public void PostgresCastsBoundSubstringArgumentsToInteger(string cel, string expected)
    {
        ConvertResult result = Cel2SqlConverter.ConvertParameterized(ExtEnv.Compile(cel), o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)));
        result.Sql.Should().Be(expected);
        result.Parameters.Where(p => p is not string).Should().AllBeOfType<long>();
    }

    [Theory]
    [InlineData("name.lastIndexOf(\"o\", 2) == 1",
        "CASE WHEN LENGTH(name) > 2 AND POSITION(REVERSE('o') IN REVERSE(SUBSTRING(name, 1, 2 + LENGTH('o')))) > 0 THEN LENGTH(SUBSTRING(name, 1, 2 + LENGTH('o'))) - POSITION(REVERSE('o') IN REVERSE(SUBSTRING(name, 1, 2 + LENGTH('o')))) - LENGTH('o') + 1 ELSE -1 END = 1")]
    [InlineData("name.lastIndexOf(\"o\", age % 7) == 3",
        "CASE WHEN LENGTH(name) > MOD(age, 7) AND POSITION(REVERSE('o') IN REVERSE(SUBSTRING(name, 1, CAST(MOD(age, 7) AS INTEGER) + LENGTH('o')))) > 0 THEN LENGTH(SUBSTRING(name, 1, CAST(MOD(age, 7) AS INTEGER) + LENGTH('o'))) - POSITION(REVERSE('o') IN REVERSE(SUBSTRING(name, 1, CAST(MOD(age, 7) AS INTEGER) + LENGTH('o')))) - LENGTH('o') + 1 ELSE -1 END = 3")]
    [InlineData("name.charAt(age) == \"o\"", "SUBSTRING(name, CAST(age AS INTEGER) + 1, 1) = 'o'")]
    public void PostgresInlineSubstringArguments(string cel, string expected) =>
        ExtSql(cel, TestDialects.PostgreSql).Should().Be(expected);

    /// <summary>The other dialects take a bigint start and length, and are written as before.</summary>
    [Theory]
    [InlineData(TestDialects.MySql, "CASE WHEN POSITION(? IN SUBSTRING(name, age - ? + 1)) > 0 THEN POSITION(? IN SUBSTRING(name, age - ? + 1)) + age - ? - 1 ELSE -1 END = ?")]
    [InlineData(TestDialects.DuckDb, "CASE WHEN POSITION($1 IN SUBSTRING(name, age - $2 + 1)) > 0 THEN POSITION($3 IN SUBSTRING(name, age - $4 + 1)) + age - $5 - 1 ELSE -1 END = $6")]
    public void OtherDialectsKeepBoundSubstringArguments(string dialect, string expected) =>
        Cel2SqlConverter.ConvertParameterized(ExtEnv.Compile("name.indexOf(\"o\", age - 43) == 3"), o => o.WithDialect(TestDialects.Get(dialect)))
            .Sql.Should().Be(expected);

    /// <summary>
    /// A substring() start that is not a literal is subtracted whole in the length, end - start:
    /// in parentheses, or on PostgreSQL inside its CAST (strings/substring_expression_start in the
    /// suite covers an expression with literals only). A literal start is subtracted as a
    /// number, in the parameterized conversion too.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.MySql, "name.substring(size(name) - 2, size(name)) == \"ob\"",
        "SUBSTRING(name, CHAR_LENGTH(name) - ? + 1, CHAR_LENGTH(name) - (CHAR_LENGTH(name) - ?)) = ?")]
    [InlineData(TestDialects.DuckDb, "name.substring(size(name) - 2, size(name)) == \"ob\"",
        "SUBSTRING(name, LENGTH(name) - $1 + 1, LENGTH(name) - (LENGTH(name) - $2)) = $3")]
    [InlineData(TestDialects.Sqlite, "name.substring(age, 5) == \"ob\"",
        "SUBSTRING(name, age + 1, ? - (age)) = ?")]
    [InlineData(TestDialects.BigQuery, "name.substring(1, size(name)) == \"ob\"",
        "SUBSTRING(name, 2, LENGTH(name) - 1) = @p1")]
    public void SubstringSubtractsANonLiteralStartWhole(string dialect, string cel, string expected) =>
        Cel2SqlConverter.ConvertParameterized(ExtEnv.Compile(cel), o => o.WithDialect(TestDialects.Get(dialect)))
            .Sql.Should().Be(expected);

    /// <summary>
    /// lastIndexOf() with an offset that is not a literal: the length test and the prefix take
    /// it as it is (strings/last_index_of_offset_* in the suite cover literal offsets only).
    /// </summary>
    [Theory]
    [InlineData(TestDialects.MySql,
        "CASE WHEN CHAR_LENGTH(name) > MOD(age, 7) AND POSITION(REVERSE('o') IN REVERSE(SUBSTRING(name, 1, MOD(age, 7) + CHAR_LENGTH('o')))) > 0 THEN CHAR_LENGTH(SUBSTRING(name, 1, MOD(age, 7) + CHAR_LENGTH('o'))) - POSITION(REVERSE('o') IN REVERSE(SUBSTRING(name, 1, MOD(age, 7) + CHAR_LENGTH('o')))) - CHAR_LENGTH('o') + 1 ELSE -1 END = 3")]
    [InlineData(TestDialects.BigQuery,
        "CASE WHEN LENGTH(name) > MOD(age, 7) AND STRPOS(REVERSE(SUBSTRING(name, 1, MOD(age, 7) + LENGTH('o'))), REVERSE('o')) > 0 THEN LENGTH(SUBSTRING(name, 1, MOD(age, 7) + LENGTH('o'))) - STRPOS(REVERSE(SUBSTRING(name, 1, MOD(age, 7) + LENGTH('o'))), REVERSE('o')) - LENGTH('o') + 1 ELSE -1 END = 3")]
    public void LastIndexOfWithAnExpressionOffset(string dialect, string expected) =>
        ExtSql("name.lastIndexOf(\"o\", age % 7) == 3", dialect).Should().Be(expected);

    /// <summary>
    /// A literal negative offset of indexOf() or lastIndexOf() is an error in CEL, so conversion
    /// fails on every dialect rather than emit SQL that selects rows
    /// (strings/last_index_of_negative_offset in the suite covers lastIndexOf on five dialects,
    /// and strings/index_of_negative_offset indexOf on all six).
    /// </summary>
    [Theory]
    [InlineData(TestDialects.Sqlite, "name.lastIndexOf(\"o\", -1) == -1")]
    public void NegativeLiteralOffsetIsRejected(string dialect, string cel)
    {
        var inline = () => ExtSql(cel, dialect);
        inline.Should().Throw<Cel2Sql.Errors.ConversionException>();
        var parameterized = () => Cel2SqlConverter.ConvertParameterized(ExtEnv.Compile(cel), o => o.WithDialect(TestDialects.Get(dialect)));
        parameterized.Should().Throw<Cel2Sql.Errors.ConversionException>();
    }

    /// <summary>SQLite has no REVERSE function, so lastIndexOf(), which needs it, is refused like reverse().</summary>
    [Theory]
    [InlineData("name.lastIndexOf(\"o\") == 1")]
    [InlineData("name.lastIndexOf(\"o\", 3) == 1")]
    [InlineData("name.reverse() == \"boB\"")]
    public void SqliteRefusesReverse(string cel)
    {
        var act = () => ExtSql(cel, TestDialects.Sqlite);
        act.Should().Throw<Cel2Sql.Errors.ConversionException>().Which.UserMessage.Should().Be("Unsupported operation");
    }

    /// <summary>
    /// endsWith() with a suffix that is not a literal is a LIKE with the suffix's wildcards
    /// escaped in SQL, as startsWith() is (comprehensions/exists_starts_with_element). It was
    /// RIGHT(), which SQLite does not have.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "name LIKE '%' || REPLACE(REPLACE(REPLACE(email, '\\', '\\\\'), '%', '\\%'), '_', '\\_') ESCAPE E'\\\\'")]
    [InlineData(TestDialects.MySql, "name LIKE CONCAT('%', REPLACE(REPLACE(REPLACE(email, '\\\\', '\\\\\\\\'), '%', '\\\\%'), '_', '\\\\_')) ESCAPE '\\\\'")]
    [InlineData(TestDialects.Sqlite, "name LIKE '%' || REPLACE(REPLACE(REPLACE(email, '\\', '\\\\'), '%', '\\%'), '_', '\\_') ESCAPE '\\'")]
    public void EndsWithANonLiteralSuffixEscapesItsWildcards(string dialect, string expected) =>
        ExtSql("name.endsWith(email)", dialect).Should().Be(expected);
}
