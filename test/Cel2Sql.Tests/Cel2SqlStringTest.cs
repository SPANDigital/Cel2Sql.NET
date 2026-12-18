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
}
