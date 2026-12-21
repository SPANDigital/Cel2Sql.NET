using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Xunit;
using Xunit.Abstractions;

namespace Cel2Sql.Tests.Conformance;

/// <summary>
/// Runs the shared cel2sql conformance suite (conformance/ at the repository root) against
/// this library: the text, parameter and error checks of every case on every dialect. The
/// rows checks, which need a database, are in Cel2Sql.IntegrationTests.
///
/// One test is one case on one dialect. xUnit 2 has no built-in way to skip a test while it
/// runs, so the theory is a <c>SkippableTheory</c> (package Xunit.SkippableFact) and reports:
/// <list type="bullet">
/// <item>Passed: every check matched.</item>
/// <item>Skipped, "expected failure (gaps.yaml): ...": the unit fails and gaps.yaml lists it.</item>
/// <item>Skipped, with the reason: the dialect is not implemented, a capability is missing,
/// or the suite does not assert the case on that dialect.</item>
/// <item>Failed: a failure gaps.yaml does not list, or a listed unit that passes (stale gap).</item>
/// </list>
/// <see cref="Summary"/> writes the counts per dialect to the test output.
/// </summary>
public class ConformanceTest
{
    private static readonly ConformanceRunner Runner = new(ConformanceSuite.Instance);

    private readonly ITestOutputHelper _output;

    public ConformanceTest(ITestOutputHelper output) => _output = output;

    public static IEnumerable<object[]> Units() =>
        from c in ConformanceSuite.Instance.Cases
        from d in ConformanceSuite.Dialects
        select new object[] { c.Id, d };

    [SkippableTheory]
    [MemberData(nameof(Units))]
    public void Unit(string caseId, string dialect)
    {
        SuiteCase c = Runner.Suite.CasesById[caseId];
        UnitResult result = Runner.Evaluate(c, dialect, rows: null);
        Verdict verdict = Runner.Judge(result, rowsExecuted: false);

        _output.WriteLine("cel: " + c.Cel);
        foreach (string line in result.Produced)
        {
            _output.WriteLine(line);
        }
        _output.WriteLine(verdict.Outcome + ": " + verdict.Message);

        if (verdict.Outcome == UnitOutcome.Failed)
        {
            Assert.Fail(verdict.Message);
        }
        Skip.If(verdict.Outcome != UnitOutcome.Passed, verdict.Message);
    }

    /// <summary>gaps.yaml names only cases and dialects that exist and are asserted.</summary>
    [Fact]
    public void GapsFileIsConsistent()
    {
        List<string> problems = Runner.GapFileProblems();
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// Writes the per-dialect counts. It runs the units again rather than collecting from
    /// <see cref="Unit"/>, because xUnit does not order the tests of a class.
    /// </summary>
    [Fact]
    public void Summary()
    {
        var tally = new ConformanceTally();
        foreach (SuiteCase c in Runner.Suite.Cases)
        {
            foreach (string d in ConformanceSuite.Dialects)
            {
                UnitResult result = Runner.Evaluate(c, d, rows: null);
                tally.Add(result, Runner.Judge(result, rowsExecuted: false));
            }
        }
        string summary = tally.Render(
            Runner.Suite, "text, parameter and error checks", ConformanceSuite.Dialects, rowsExecuted: false);
        _output.WriteLine(summary);
        ConformanceTally.PublishToJobSummary("Conformance suite: text, parameters, errors", summary);

        // The suite was read: an empty or misplaced copy must not look like a clean run.
        Assert.True(Runner.Suite.Cases.Count > 0, "the suite has no cases");
        Assert.True(tally.Count(UnitOutcome.Passed) > 0, "no unit passed");
    }

    public static IEnumerable<object[]> Capabilities() =>
        ConformanceCapabilities.All.Select(p => new object[] { p.Capability });

    /// <summary>
    /// Each capability is claimed exactly when its probe works, so the list the runner skips
    /// by stays true in both directions.
    /// </summary>
    [Theory]
    [MemberData(nameof(Capabilities))]
    public void CapabilityClaimIsTruthful(string capability)
    {
        ConformanceCapabilities.Probe probe = ConformanceCapabilities.All.Single(p => p.Capability == capability);
        var suiteProbe = new SuiteProbe(Runner.Suite);
        bool works = probe.Works(suiteProbe);
        _output.WriteLine($"{capability}: claimed={probe.Claimed} works={works}");
        _output.WriteLine("evidence: " + probe.Evidence);
        _output.WriteLine("probe: " + (suiteProbe.LastFailure ?? "ok"));
        Assert.True(works == probe.Claimed,
            $"capability {capability} is {(probe.Claimed ? "claimed" : "not claimed")} but its probe " +
            $"{(works ? "works" : "does not work")}: {suiteProbe.LastFailure}");
    }

    /// <summary>
    /// The functions an environment lists (bool(int), int(bool)) are declared as global
    /// overloads, so the expressions that call them compile, and the standard overloads of
    /// the same function names still do.
    /// </summary>
    [Fact]
    public void EnvironmentFunctionsAreDeclared()
    {
        SuiteEnvironment spec = Runner.Suite.Environments["default"];
        Assert.NotEmpty(spec.Functions);
        CelEnvironment env = ConformanceEnvironments.Build(spec, stringsExtension: false);
        foreach (string cel in new[] { "bool(0) == false", "int(true) == 1", "int(\"42\") == 42", "bool(\"true\")" })
        {
            Assert.NotNull(env.Compile(cel));
        }
    }

    /// <summary>
    /// The product environment (SPEC.md, "Row-typed variables"): each table under schemas is
    /// an object type, the object&lt;product&gt; variable is typed with it, and the same schema
    /// goes to WithSchemas with the JSON flags as the suite gives them.
    /// </summary>
    [Fact]
    public void RowTypedEnvironmentIsBuilt()
    {
        SuiteEnvironment spec = Runner.Suite.Environments["product"];
        CelEnvironment env = ConformanceEnvironments.Build(spec, stringsExtension: false);
        Assert.NotNull(env.Compile("product.price > 1.0 && product.metadata.brand == \"Acme\" && \"x\" in product.tags"));
        Assert.Throws<Errors.ConversionException>(() => env.Compile("product.no_such_column == 1"));
        Assert.Throws<Errors.ConversionException>(() => env.Compile("product.name == 1"));

        Schema.Schema schema = ConformanceEnvironments.Schemas(spec)["product"];
        Schema.FieldSchema tags = schema.FindField("tags")!;
        Assert.True(tags.Repeated && tags.IsJson && tags.IsJsonb && tags.Dimensions == 1 && tags.ElementType == "text");
        Schema.FieldSchema attributes = schema.FindField("attributes")!;
        Assert.True(attributes.IsJson && !attributes.IsJsonb && !attributes.Repeated);
        Assert.Equal("", schema.FindField("keywords")!.ElementType);
        Assert.False(schema.FindField("name")!.IsJson);
        Assert.Empty(ConformanceEnvironments.Schemas(Runner.Suite.Environments["default"]));
    }

    [Fact]
    public void MapTypeKnowsAnObjectTypeOfTheEnvironment() =>
        Assert.NotNull(ConformanceEnvironments.MapType("object<product>", new HashSet<string> { "product" }));

    [Theory]
    [InlineData("string")]
    [InlineData("null")]
    [InlineData("list<string>")]
    [InlineData("map<string,int>")]
    [InlineData("map<string, list<int>>")]
    public void MapTypeKnowsTheSuiteTypes(string name) =>
        Assert.NotNull(ConformanceEnvironments.MapType(name));

    [Theory]
    [InlineData("")]
    [InlineData("text")]
    [InlineData("list<text>")]
    [InlineData("map<string>")]
    [InlineData("list<string")]
    [InlineData("object<product>")]
    [InlineData("sql.decimal")]
    public void MapTypeFailsLoudlyOnAnUnknownType(string name) =>
        Assert.Throws<NotSupportedException>(() => ConformanceEnvironments.MapType(name));

    [Fact]
    public void ParseFunctionReadsASignature()
    {
        var (name, args, result) = ConformanceEnvironments.ParseFunction("bool(int) -> bool");
        Assert.Equal("bool", name);
        Assert.Single(args);
        Assert.NotNull(result);
        Assert.Throws<NotSupportedException>(() => ConformanceEnvironments.ParseFunction("bool(text) -> bool"));
        Assert.Throws<NotSupportedException>(() => ConformanceEnvironments.ParseFunction("bool int"));
    }

    [Fact]
    public void ParameterValuesAreComparedByTypeAndValue()
    {
        Assert.Equal(
            new[] { "int:18", "int:18", "double:18", "double:50000.5", "string:\"18\"", "bool:true", "bytes_hex:00ff", "null" },
            ConformanceRunner.DescribeGot(new object?[] { 18, 18UL, 18.0f, 50000.5, "18", true, new byte[] { 0, 255 }, null }));
        Assert.Equal(
            new[] { "int:18", "double:18", "string:\"x\\\\' \"", "bool:false", "bytes_hex:00ff" },
            ConformanceRunner.DescribeWant(new[]
            {
                new ParamValue { Int = 18 }, new ParamValue { Double = 18 }, new ParamValue { String = "x\\' " },
                new ParamValue { Bool = false }, new ParamValue { BytesHex = "00FF" },
            }));
    }
}
