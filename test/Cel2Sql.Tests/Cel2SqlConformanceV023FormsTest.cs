using System.Text;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.23.0 rules that the suite's cases do not reach: the limits
/// on a small stack and with raised limits, the output limit in the parameterized conversion,
/// JSON uint arithmetic before <c>%</c>, a computed index into a list of strings on MySQL, and
/// the Spark filter aggregate over a list of ints.
/// </summary>
public class Cel2SqlConformanceV023FormsTest
{
    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddVariable("u", CelVarType.Map(CelVarType.String, CelVarType.Uint))
        .AddVariable("page", CelVarType.Map(CelVarType.String, CelVarType.String))
        .AddVariable("n", CelVarType.Map(CelVarType.String, CelVarType.Int))
        .AddVariable("age", CelVarType.Int)
        .AddVariable("name", CelVarType.String)
        .AddVariable("tags", CelVarType.List(CelVarType.String))
        .AddVariable("scores", CelVarType.List(CelVarType.Int))
        .Build();

    private static Action<ConvertOptions> Options(string dialect) =>
        o => o.WithDialect(TestDialects.Get(dialect)).WithJsonVariables("u", "page", "n");

    private static string Convert(string cel, string dialect) =>
        Cel2SqlConverter.Convert(Env.Compile(cel), Options(dialect));

    private static string Nested(int depth)
    {
        var sb = new StringBuilder();
        sb.Append('(', depth - 1).Append("age + 1");
        for (int i = 1; i < depth; i++) sb.Append(" + 1)");
        return sb.Append(" > 0").ToString();
    }

    /// <summary>Runs <paramref name="run"/> on a thread with a 256 KiB stack, and rethrows what it threw.</summary>
    private static void OnSmallStack(Action run)
    {
        Exception? thrown = null;
        var t = new Thread(() =>
        {
            try { run(); }
            catch (Exception e) { thrown = e; }
        }, 256 * 1024);
        t.Start();
        t.Join();
        if (thrown != null) throw thrown;
    }

    // --- Limits (SPEC.md, "Limits") ----------------------------------------------------------

    [Fact]
    public void DeepInputOnASmallStackFailsWithALimitAndNeverCrashes()
    {
        CelAst deep = Env.Compile(Nested(200));
        CelAst shallow = Env.Compile(Nested(40));
        string? sql = null;
        OnSmallStack(() => sql = Cel2SqlConverter.Convert(shallow, Options(TestDialects.PostgreSql)));
        sql.Should().StartWith("age + 1 + 1");
        Action over = () => OnSmallStack(() => Cel2SqlConverter.Convert(deep, Options(TestDialects.PostgreSql)));
        over.Should().Throw<ConversionException>();
    }

    [Fact]
    public void RaisedDepthLimitOnASmallStackFailsCleanly()
    {
        // With the depth limit raised out of the way, the stack check is what stops the
        // conversion, if anything does: it must succeed or fail with ConversionException.
        CelAst deep = Env.Compile(Nested(240));
        Action run = () => OnSmallStack(() =>
        {
            try
            {
                Cel2SqlConverter.Convert(deep, o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)).WithMaxDepth(100_000));
            }
            catch (ConversionException)
            {
            }
        });
        run.Should().NotThrow();
    }

    [Fact]
    public void OutputLimitCountsTheLastTermAndBoundStrings()
    {
        string cel = "name == \"" + new string('a', 60_000) + "\"";
        Action inline = () => Convert(cel, TestDialects.PostgreSql);
        inline.Should().Throw<ConversionException>();
        Action bound = () => Cel2SqlConverter.ConvertParameterized(Env.Compile(cel), Options(TestDialects.PostgreSql));
        bound.Should().Throw<ConversionException>();
        Cel2SqlConverter.ConvertParameterized(Env.Compile(cel), o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql))
            .WithMaxOutputLength(100_000)).Sql.Should().Be("name = $1");
    }

    // --- JSON uints through arithmetic (SPEC.md, "JSON uints") -------------------------------

    [Theory]
    [InlineData(TestDialects.PostgreSql, "(u.big - 1u) / 2u == 1u", "DIV(CAST(u->>'big' AS NUMERIC) - 1, 2) = 1")]
    [InlineData(TestDialects.MySql, "(u.big - 1u) / 2u == 1u", "(CAST(u->>'$.big' AS UNSIGNED) - 1) DIV 2 = 1")]
    public void JsonUintArithmeticKeepsItsExactDivision(string dialect, string cel, string want) =>
        Convert(cel, dialect).Should().Be(want);

    [Fact]
    public void JsonUintArithmeticDividedIsRefusedOnSpark()
    {
        Action convert = () => Convert("(u.big - 1u) / 2u == 1u", TestDialects.Spark);
        convert.Should().Throw<ConversionException>().Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);
    }

    // --- Indexes into lists on MySQL (SPEC.md, "Indexes into lists of strings on MySQL") ------

    [Theory]
    [InlineData("tags[size(tags) - 1] + name == \"x\"",
        "CONCAT(JSON_UNQUOTE(JSON_EXTRACT(tags, CONCAT('$[', JSON_LENGTH(tags) - 1, ']'))), name) = 'x'")]
    [InlineData("scores[0] + age == 1", "JSON_EXTRACT(scores, '$[0]') + age = 1")]
    public void MySqlStringElementsAreTextAndIntElementsJson(string cel, string want) =>
        Convert(cel, TestDialects.MySql).Should().Be(want);

    // --- Spark filter() (SPEC.md, "Comprehensions on Spark") ---------------------------------

    [Fact]
    public void SparkFilterAggregateIsTypedByTheElements() =>
        Convert("size(scores.filter(x, x != n.k)) == 0", TestDialects.Spark)
            .Should().StartWith("array_size(aggregate(scores, CAST(array() AS ARRAY<BIGINT>), (__result__, x) -> CASE ");
}
