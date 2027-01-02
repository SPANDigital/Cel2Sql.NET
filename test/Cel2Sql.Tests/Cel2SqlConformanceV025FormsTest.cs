using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Errors;
using Cel2Sql.Schema;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Forms of the conformance suite v0.25.0 rules that the suite's cases do not reach: the
/// variable names counted where the caller passes none (SPEC.md, "Environments", Variable
/// names), names compared without regard to case beyond the two pinned cases, and the output
/// length limit beside Spark's provisional <c>slice(L, 1, 0)</c> start (SPEC.md, "Limits",
/// Depth and length).
/// </summary>
public class Cel2SqlConformanceV025FormsTest
{
    private static CelAst Compile(string env, string cel) =>
        ConformanceEnvironments.Build(ConformanceSuite.Instance.Environments[env], false).Compile(cel);

    private static Action<ConvertOptions> Options(string env, string dialect) =>
        ConformanceEnvironments.Options(ConformanceSuite.Instance.Environments[env], TestDialects.Get(dialect));

    // A tree built from a Cel.NET Ast directly carries no declared variable names.
    private static CelAst CompileWithoutNames(string cel)
    {
        var env = global::Cel.Env.NewEnv(new[] { global::Cel.EnvOptions.Declarations(new[]
        {
            global::Cel.Checker.Decls.NewVar("m", global::Cel.Checker.Decls.NewMapType(
                global::Cel.Checker.Decls.String, global::Cel.Checker.Decls.Dyn)),
            global::Cel.Checker.Decls.NewVar("unused", global::Cel.Checker.Decls.Int),
        }) });
        return CelAst.FromCelNet(env.Compile(cel).Ast!);
    }

    private static readonly IReadOnlyDictionary<string, Cel2Sql.Schema.Schema> TableSchemas =
        new Dictionary<string, Cel2Sql.Schema.Schema>
        {
            ["product"] = new(new[] { new FieldSchema("name", "text"), new FieldSchema("age", "bigint") }),
        };

    private static string ConvertWithoutNames(string cel) =>
        Cel2SqlConverter.Convert(CompileWithoutNames(cel), o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql))
            .WithJsonVariables("m").WithSchemas(TableSchemas));

    // --- Variable names without the variables option (SPEC.md, "Environments") ---------------

    [Fact]
    public void WithoutNamesASchemaTheExpressionDoesNotReadIsNotTaken()
    {
        // product is a table of WithSchemas, which the expression does not read: not taken.
        ConvertWithoutNames("m.labels.exists(product, product == \"x\")")
            .Should().Contain("jsonb_array_elements_text(m->'labels') AS product(product) WHERE");
        // Nor is a JSON variable of WithJsonVariables that the expression does not read.
        Cel2SqlConverter.Convert(CompileWithoutNames("m.labels.exists(n, n == \"x\")"),
                o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)).WithJsonVariables("m", "n"))
            .Should().Contain("AS n(n) WHERE");
        // With WithVariables the names given count, read or not.
        Cel2SqlConverter.Convert(CompileWithoutNames("m.labels.exists(n, n == \"x\")"),
                o => o.WithDialect(TestDialects.Get(TestDialects.PostgreSql)).WithJsonVariables("m", "n").WithVariables("m", "N"))
            .Should().Contain("AS n(n) WHERE");
        // Nor is a field of a schema.
        ConvertWithoutNames("m.labels.exists(age, age == \"x\")")
            .Should().Contain("AS age(age) WHERE");
    }

    [Fact]
    public void WithoutNamesTheNamesTheExpressionUsesAreTaken()
    {
        // unused is read outside the comprehension, so the iteration variable names its column.
        ConvertWithoutNames("m.labels.exists(unused, unused == \"x\") || unused == 1")
            .Should().Contain("AS unused(unused) WHERE");
        // Compared without regard to ASCII case.
        ConvertWithoutNames("m.labels.exists(UNUSED, UNUSED == \"x\") || unused == 1")
            .Should().Contain("AS UNUSED(UNUSED) WHERE");
        // A JSON variable the caller declares does not count unless the expression reads it
        // elsewhere: m is read in the range, so M is taken.
        ConvertWithoutNames("m.labels.exists(M, M == \"x\")")
            .Should().Contain("AS M(M) WHERE");
        // An enclosing iteration variable counts. (Where the inner comprehension reads it too,
        // the inner one is renamed, V_1: suite v0.26.0, Cel2SqlConformanceV026FormsTest.)
        ConvertWithoutNames("m.outer.exists(v, m.labels.exists(V, V == \"x\"))")
            .Should().Contain("AS V(V) WHERE");
    }

    // --- Names compared without regard to case -----------------------------------------------

    [Fact]
    public void PostgresAliasComparesOnlyAsciiCase()
    {
        // A JSON variable named in another case is the same name to PostgreSQL.
        Cel2SqlConverter.Convert(Compile("default", "labels.exists(DOC, DOC == \"x\")"), Options("default", TestDialects.PostgreSql))
            .Should().Contain("AS DOC(DOC)");
        // A name that differs by more than case keeps the bare alias.
        Cel2SqlConverter.Convert(Compile("default", "labels.exists(docs, docs == \"x\")"), Options("default", TestDialects.PostgreSql))
            .Should().Contain("AS docs(docs) WHERE");
    }

    [Fact]
    public void AccumulatorSkipsAnIterationVariableOfItsFormInAnyCase() =>
        Cel2SqlConverter.Convert(Compile("product", "size(product.tags.filter(__Result__, __Result__ != product.__result__[0])) == 1"),
                Options("product", TestDialects.Spark))
            .Should().Contain("(__result_1__, __Result__) -> CASE ");

    [Fact]
    public void AsciiCaseFoldsOnlyAsciiLetters()
    {
        AsciiCase.Equal("__RESULT__", "__result__").Should().BeTrue();
        AsciiCase.Equal("AGE", "age").Should().BeTrue();
        AsciiCase.Equal("x1", "X1").Should().BeTrue();
        AsciiCase.Equal("x", "y").Should().BeFalse();
        // The Kelvin sign folds to k under Unicode rules, not under ASCII ones.
        AsciiCase.Equal("\u212A", "k").Should().BeFalse();
        AsciiCase.IgnoreCase.GetHashCode("AbC").Should().Be(AsciiCase.IgnoreCase.GetHashCode("aBc"));
    }

    // --- The output length limit and Spark's slice(L, 1, 0) start (SPEC.md, "Limits") -------

    [Fact]
    public void SliceCopyOfAFilterThatStaysAFilterDoesNotCountTowardTheLength()
    {
        // The copy of L is written while the predicate is, and dropped when the filter stays a
        // filter(); the limit is on the SQL written, so a limit of exactly its length converts.
        const string cel = "size(labels.filter(x, x == \"a\")) == 1";
        const string want = "array_size(filter(from_json(labels, 'ARRAY<STRING>'), x -> x = 'a')) = 1";
        CelAst ast = Compile("default", cel);
        Cel2SqlConverter.Convert(ast, Options("default", TestDialects.Spark)).Should().Be(want);
        Cel2SqlConverter.Convert(ast, o => { Options("default", TestDialects.Spark)(o); o.WithMaxOutputLength(want.Length); })
            .Should().Be(want);
        Action over = () => Cel2SqlConverter.Convert(ast, o => { Options("default", TestDialects.Spark)(o); o.WithMaxOutputLength(want.Length - 1); });
        over.Should().Throw<ConversionException>();

        // In the parameterized conversion the bound "a" (1 character) counts as well.
        const string wantParams = "array_size(filter(from_json(labels, 'ARRAY<STRING>'), x -> x = ?)) = ?";
        Cel2SqlConverter.ConvertParameterized(ast, o => { Options("default", TestDialects.Spark)(o); o.WithMaxOutputLength(wantParams.Length + 1); })
            .Sql.Should().Be(wantParams);
    }

    [Fact]
    public void SliceCopyDoesNotCountWhileItIsWritten()
    {
        // The root of L is visited, and the length checked, after "slice(from_json(get_json_object("
        // of the copy is written, which is longer than what the final SQL has after L: a limit of
        // exactly the final length must convert, so the copy may not count while it is written.
        CelAst ast = Compile("product", "size(product.metadata.labels.filter(x, x == \"a\")) == 1");
        string want = Cel2SqlConverter.Convert(ast, Options("product", TestDialects.Spark));
        want.Should().Be("array_size(filter(from_json(get_json_object(product.metadata, '$.labels'), 'ARRAY<STRING>'), x -> x = 'a')) = 1");
        Cel2SqlConverter.Convert(ast, o => { Options("product", TestDialects.Spark)(o); o.WithMaxOutputLength(want.Length); })
            .Should().Be(want);
        Action over = () => Cel2SqlConverter.Convert(ast, o => { Options("product", TestDialects.Spark)(o); o.WithMaxOutputLength(want.Length - 1); });
        over.Should().Throw<ConversionException>();

        // A kept copy counts: the finished aggregate is checked.
        CelAst kept = Compile("product", "size(product.metadata.labels.filter(x, x != product.name + \"!\")) == 1");
        string sql = Cel2SqlConverter.Convert(kept, Options("product", TestDialects.Spark));
        sql.Should().Contain("slice(from_json(get_json_object(product.metadata, '$.labels'), 'ARRAY<STRING>'), 1, 0)");
        Cel2SqlConverter.Convert(kept, o => { Options("product", TestDialects.Spark)(o); o.WithMaxOutputLength(sql.Length); })
            .Should().Be(sql);
        Action keptOver = () => Cel2SqlConverter.Convert(kept, o => { Options("product", TestDialects.Spark)(o); o.WithMaxOutputLength(sql.Length - 1); });
        keptOver.Should().Throw<ConversionException>();
    }

    [Fact]
    public void SliceCopyOfAnAggregateCountsTowardTheLength()
    {
        // The predicate may fail, so the filter becomes the aggregate and keeps the copy, which
        // is then part of the SQL and counts.
        CelAst ast = Compile("default", "size(labels.filter(x, x != page.title)) == 1");
        string sql = Cel2SqlConverter.Convert(ast, Options("default", TestDialects.Spark));
        sql.Should().Contain("slice(from_json(labels, 'ARRAY<STRING>'), 1, 0)");
        Cel2SqlConverter.Convert(ast, o => { Options("default", TestDialects.Spark)(o); o.WithMaxOutputLength(sql.Length); })
            .Should().Be(sql);
        Action over = () => Cel2SqlConverter.Convert(ast, o => { Options("default", TestDialects.Spark)(o); o.WithMaxOutputLength(sql.Length - 1); });
        over.Should().Throw<ConversionException>();
    }
}
