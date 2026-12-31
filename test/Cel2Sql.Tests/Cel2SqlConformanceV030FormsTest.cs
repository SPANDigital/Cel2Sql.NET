using System.Text.RegularExpressions;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Conformance;
using Cel2Sql.Dialects;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// The conformance suite v0.30.0 rules, and forms of them that the suite's cases do not reach:
/// each dialect's reserved words are SPEC.md's lists (appendix "Reserved words"), and a
/// comprehension over an empty literal list has its iteration variable checked before it is
/// folded to a constant (SPEC.md, "Empty lists", Names come first).
/// </summary>
public class Cel2SqlConformanceV030FormsTest
{
    private const string OpenSearch = "OpenSearch";

    private static SuiteEnvironment Env => ConformanceSuite.Instance.Environments["default"];

    private static IDialect Dialect(string name) =>
        name == OpenSearch ? new OpenSearchDialect() : TestDialects.Get(name);

    private static string Convert(string cel, string dialect, IReadOnlyDictionary<string, string>? aliases = null)
    {
        CelAst ast = ConformanceEnvironments.Build(Env, false).Compile(cel);
        Action<ConvertOptions> options = ConformanceEnvironments.Options(Env, Dialect(dialect));
        return aliases == null
            ? Cel2SqlConverter.Convert(ast, options)
            : Cel2SqlConverter.Convert(ast, options, o => o.WithColumnAliases(aliases));
    }

    private static Action Converting(string cel, string dialect, IReadOnlyDictionary<string, string>? aliases = null) =>
        () => Convert(cel, dialect, aliases);

    private static string Name(int length) => "x" + new string('a', length - 1);

    // SPEC.md's section of each dialect, and the dialect's name in these tests.
    private static readonly (string Section, string Dialect)[] Sections =
    {
        ("PostgreSQL", TestDialects.PostgreSql),
        ("MySQL", TestDialects.MySql),
        ("SQLite", TestDialects.Sqlite),
        ("DuckDB", TestDialects.DuckDb),
        ("BigQuery", TestDialects.BigQuery),
        ("Spark", TestDialects.Spark),
        ("OpenSearch", OpenSearch),
    };

    public static TheoryData<string, string> Lists()
    {
        var data = new TheoryData<string, string>();
        foreach ((string section, string dialect) in Sections)
        {
            data.Add(section, dialect);
        }
        return data;
    }

    /// <summary>
    /// The list under <c>### <paramref name="section"/></c> of SPEC.md's appendix "Reserved
    /// words", from the copy of SPEC.md that scripts/sync-conformance.sh keeps in conformance/.
    /// </summary>
    private static (string[] Words, int Stated) SpecList(string section)
    {
        string spec = File.ReadAllText(Path.Combine(ConformanceSuite.DefaultDirectory, "SPEC.md"));
        int appendix = spec.IndexOf("\n## Reserved words\n", StringComparison.Ordinal);
        appendix.Should().BeGreaterThan(0, "SPEC.md has the appendix \"Reserved words\"");
        Match m = Regex.Match(spec[appendix..],
            "\n### " + Regex.Escape(section) + "\n(.*?)```text\n(.*?)```", RegexOptions.Singleline);
        m.Success.Should().BeTrue("the appendix has a section for " + section);
        int stated = int.Parse(Regex.Match(m.Groups[1].Value, @"(\d+) words\.").Groups[1].Value);
        return (m.Groups[2].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), stated);
    }

    // --- The lists -----------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Lists))]
    public void EachDialectsListIsSpecs(string section, string dialect)
    {
        (string[] words, int stated) = SpecList(section);
        words.Should().HaveCount(stated);
        Dialect(dialect).ReservedKeywords.Should().BeEquivalentTo(words);
    }

    [Theory]
    [MemberData(nameof(Lists))]
    public void EveryListedWordIsRefusedAsAFieldInAnyCase(string section, string dialect)
    {
        IDialect d = Dialect(dialect);
        foreach (string word in SpecList(section).Words)
        {
            foreach (string name in new[] { word, word.ToUpperInvariant() })
            {
                Action validate = () => d.ValidateFieldName(name);
                validate.Should().Throw<ConversionException>(name + " on " + dialect)
                    .Which.InternalDetails.Should().Contain("reserved");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Lists))]
    public void AWordOnOnlyAnotherDialectsListIsAccepted(string section, string dialect)
    {
        // A port must not refuse a word because it is on another dialect's list.
        var own = new HashSet<string>(SpecList(section).Words, StringComparer.Ordinal);
        IDialect d = Dialect(dialect);
        foreach ((string other, _) in Sections)
        {
            foreach (string word in SpecList(other).Words.Where(w => !own.Contains(w)))
            {
                Action validate = () => d.ValidateFieldName(word);
                validate.Should().NotThrow(word + " on " + dialect);
            }
        }
    }

    [Theory]
    [InlineData(TestDialects.Sqlite, "key")]
    [InlineData(TestDialects.Sqlite, "replace")]
    [InlineData(TestDialects.Sqlite, "plan")]
    [InlineData(TestDialects.PostgreSql, "update")]
    [InlineData(TestDialects.DuckDb, "current_date")]
    [InlineData(TestDialects.Spark, "year")]
    [InlineData(OpenSearch, "day")]
    public void AWordOffTheListIsAcceptedAsALoopVariable(string dialect, string word)
    {
        Convert($"string_list.exists({word}, {word} == \"b\")", dialect).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(OpenSearch, "score")]
    [InlineData(TestDialects.PostgreSql, "lateral")]
    [InlineData(TestDialects.Spark, "user")]
    public void TheListAppliesToTheColumnAnAliasNames(string dialect, string word)
    {
        // The field name is the SQL name, after column aliases; the CEL name is never written.
        var aliases = new Dictionary<string, string> { ["name"] = word };
        Converting("name == \"a\"", dialect, aliases).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("reserved");
        Convert("name == \"a\"", dialect, new Dictionary<string, string> { ["name"] = "hour" })
            .Should().Contain("hour");
    }

    // --- Names come first ------------------------------------------------------------------------

    [Theory]
    [InlineData("[].exists(user, true)")]
    [InlineData("[].all(user, false)")]
    [InlineData("[].exists_one(user, true)")]
    [InlineData("size([].map(user, user + \"!\")) == 0")]
    [InlineData("size([].filter(user, true)) == 0")]
    [InlineData("\"a\" in [].map(user, user + \"!\")")]
    [InlineData("[].filter(user, true).exists(y, y == \"a\")")]
    [InlineData("[].map(x, x).map(user, user).exists(y, true)")]
    [InlineData("!([] + []).exists(user, true)")]
    public void AReservedLoopVariableOverAnEmptyListIsRefused(string cel)
    {
        foreach (string dialect in new[] { TestDialects.PostgreSql, TestDialects.Spark })
        {
            Converting(cel, dialect).Should().Throw<ConversionException>(cel + " on " + dialect)
                .Which.InternalDetails.Should().Contain("reserved");
        }
        Converting(cel.Replace("user", "score"), OpenSearch).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("reserved");
    }

    [Theory]
    [InlineData("[].exists({0}, true)")]
    [InlineData("[].all({0}, true)")]
    [InlineData("size([].filter({0}, true)) == 0")]
    public void ALoopVariablePastTheAliasLimitOverAnEmptyListIsRefused(string template)
    {
        Converting(string.Format(template, Name(64)), TestDialects.PostgreSql).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("exceeds");
        Converting(string.Format(template, Name(257)), TestDialects.MySql).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("exceeds");
        Converting(string.Format(template, Name(301)), TestDialects.BigQuery).Should().Throw<ConversionException>()
            .Which.InternalDetails.Should().Contain("exceeds");
        Convert(string.Format(template, Name(63)), TestDialects.PostgreSql).Should().NotContain(Name(63));
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql, "[].exists(x, true)", "FALSE")]
    [InlineData(TestDialects.PostgreSql, "[].all(x, false)", "TRUE")]
    [InlineData(TestDialects.PostgreSql, "[].exists_one(x, true)", "FALSE")]
    [InlineData(TestDialects.PostgreSql, "size([].map(x, x + \"!\")) == 0", "0 = 0")]
    [InlineData(TestDialects.Spark, "[].exists(month, true)", "FALSE")]
    [InlineData(OpenSearch, "[].all(user, false)", "1 = 1")]
    [InlineData(OpenSearch, "[].exists(month, true)", "1 = 0")]
    public void APlainNameOverAnEmptyListStillFolds(string dialect, string cel, string sql)
    {
        Convert(cel, dialect).Should().Be(sql);
    }
}
