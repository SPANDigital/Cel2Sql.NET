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
    /// indexOf() with an offset and lastIndexOf() take the position from the dialect: SQLite
    /// has no POSITION(... IN ...) and BigQuery none either (strings/index_of in the suite
    /// covers indexOf() without an offset).
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "CASE WHEN POSITION('o' IN SUBSTRING(name, 2 + 1)) > 0 THEN POSITION('o' IN SUBSTRING(name, 2 + 1)) + 2 - 1 ELSE -1 END = 3")]
    [InlineData(TestDialects.Sqlite, "CASE WHEN INSTR(SUBSTRING(name, 2 + 1), 'o') > 0 THEN INSTR(SUBSTRING(name, 2 + 1), 'o') + 2 - 1 ELSE -1 END = 3")]
    [InlineData(TestDialects.BigQuery, "CASE WHEN STRPOS(SUBSTRING(name, 2 + 1), 'o') > 0 THEN STRPOS(SUBSTRING(name, 2 + 1), 'o') + 2 - 1 ELSE -1 END = 3")]
    public void IndexOfWithOffsetUsesTheDialectsPosition(string dialect, string expected) =>
        ExtSql("name.indexOf(\"o\", 2) == 3", dialect).Should().Be(expected);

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
    [InlineData("name.indexOf(\"o\", 2) == 3",
        "CASE WHEN POSITION($1 IN SUBSTRING(name, CAST($2 AS INTEGER) + 1)) > 0 THEN POSITION($3 IN SUBSTRING(name, CAST($4 AS INTEGER) + 1)) + $5 - 1 ELSE -1 END = $6")]
    [InlineData("name.lastIndexOf(\"o\", 2) == 1",
        "CASE WHEN POSITION(REVERSE($1) IN REVERSE(SUBSTRING(name, 1, CAST($2 AS INTEGER)))) > 0 THEN $3 - POSITION(REVERSE($4) IN REVERSE(SUBSTRING(name, 1, CAST($5 AS INTEGER)))) - LENGTH($6) + 1 ELSE -1 END = $7")]
    [InlineData("name.substring(1, size(name)) == \"ob\"",
        "SUBSTRING(name, 2, CAST(LENGTH(name) AS INTEGER) - CAST($1 AS INTEGER)) = $2")]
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
    [InlineData("name.indexOf(\"o\", 2) == 3",
        "CASE WHEN POSITION('o' IN SUBSTRING(name, 2 + 1)) > 0 THEN POSITION('o' IN SUBSTRING(name, 2 + 1)) + 2 - 1 ELSE -1 END = 3")]
    [InlineData("name.lastIndexOf(\"o\", 2) == 1",
        "CASE WHEN POSITION(REVERSE('o') IN REVERSE(SUBSTRING(name, 1, 2))) > 0 THEN 2 - POSITION(REVERSE('o') IN REVERSE(SUBSTRING(name, 1, 2))) - LENGTH('o') + 1 ELSE -1 END = 1")]
    [InlineData("name.charAt(age) == \"o\"", "SUBSTRING(name, CAST(age AS INTEGER) + 1, 1) = 'o'")]
    public void PostgresInlineSubstringArguments(string cel, string expected) =>
        ExtSql(cel, TestDialects.PostgreSql).Should().Be(expected);

    /// <summary>The other dialects take a bigint start and length, and are written as before.</summary>
    [Theory]
    [InlineData(TestDialects.MySql, "CASE WHEN POSITION(? IN SUBSTRING(name, ? + 1)) > 0 THEN POSITION(? IN SUBSTRING(name, ? + 1)) + ? - 1 ELSE -1 END = ?")]
    [InlineData(TestDialects.DuckDb, "CASE WHEN POSITION($1 IN SUBSTRING(name, $2 + 1)) > 0 THEN POSITION($3 IN SUBSTRING(name, $4 + 1)) + $5 - 1 ELSE -1 END = $6")]
    public void OtherDialectsKeepBoundSubstringArguments(string dialect, string expected) =>
        Cel2SqlConverter.ConvertParameterized(ExtEnv.Compile("name.indexOf(\"o\", 2) == 3"), o => o.WithDialect(TestDialects.Get(dialect)))
            .Sql.Should().Be(expected);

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
