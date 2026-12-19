using System.Text;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Dialects;
using Cel2Sql.Dialects.OpenSearch;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests.OpenSearch;

/// <summary>
/// Ported from the Go <c>dialect/opensearch/dialect_test.go</c> (by way of cel2sql4j's
/// OpenSearchDialectTest), plus conversions through <see cref="Cel2SqlConverter"/>.
/// </summary>
public class OpenSearchDialectTest
{
    private readonly OpenSearchDialect _d = new();
    private readonly StringBuilder _w = new();

    private SqlWriter WriteTo(string s) => () => _w.Append(s);

    private static readonly SqlWriter Noop = () => { };

    private static void AssertUnsupported(Action call) =>
        call.Should().Throw<ConversionException>()
            .Which.UserMessage.Should().Be(ErrorMessages.UnsupportedDialectFeature);

    [Fact]
    public void Name()
    {
        _d.Name.Should().Be(DialectName.OpenSearch);
        _d.Name.Value().Should().Be("opensearch");
    }

    public static IEnumerable<object?[]> ArrayMembershipCases()
    {
        yield return new object?[] { "literal list", "('a', 'b', 'c')", "name IN ('a', 'b', 'c')" };
        yield return new object?[] { "literal with parens and quotes inside strings", "('a)', 'it''s (x')", "name IN ('a)', 'it''s (x')" };
        yield return new object?[] { "empty list", "(NULL)", "name IN (NULL)" };
        yield return new object?[] { "list variable", "string_list", null };
        yield return new object?[] { "concatenated literals", "(1) || (2, 3)", null };
        yield return new object?[] { "nested field", "p.tags", null };
    }

    [Theory]
    [MemberData(nameof(ArrayMembershipCases))]
    public void WriteArrayMembership(string name, string array, string? want)
    {
        _ = name;
        if (want == null)
        {
            AssertUnsupported(() => _d.WriteArrayMembership(_w, WriteTo("name"), WriteTo(array)));
            return;
        }
        _d.WriteArrayMembership(_w, WriteTo("name"), WriteTo(array));
        _w.ToString().Should().Be(want);
    }

    [Theory]
    [InlineData("DOW", "DAYOFWEEK(ts) - 1")]
    [InlineData("DOY", "DAYOFYEAR(ts)")]
    [InlineData("MILLISECOND", "FLOOR(MICROSECOND(ts) / 1000)")]
    [InlineData("YEAR", "EXTRACT(YEAR FROM ts)")]
    [InlineData("HOUR", "EXTRACT(HOUR FROM ts)")]
    public void WriteExtract(string part, string want)
    {
        _d.WriteExtract(_w, part, WriteTo("ts"), null!);
        _w.ToString().Should().Be(want);
        _d.ExtractHasTopLevelOperator(part).Should().Be(part == "DOW");
    }

    [Fact]
    public void WriteExtractRejectsTimeZone() =>
        AssertUnsupported(() => _d.WriteExtract(_w, "HOUR", WriteTo("ts"), WriteTo("'Asia/Tokyo'")));

    [Fact]
    public void WriteTimestampArithmetic()
    {
        _d.WriteTimestampArithmetic(_w, "+", WriteTo("ts"), WriteTo("INTERVAL 1 HOUR"));
        _w.ToString().Should().Be("DATE_ADD(ts, INTERVAL 1 HOUR)");
        _w.Clear();
        _d.WriteTimestampArithmetic(_w, "-", WriteTo("ts"), WriteTo("INTERVAL 1 HOUR"));
        _w.ToString().Should().Be("DATE_SUB(ts, INTERVAL 1 HOUR)");
    }

    [Fact]
    public void WriteDuration()
    {
        _d.WriteDuration(_w, 10, "SECOND");
        _w.ToString().Should().Be("INTERVAL 10 SECOND");
        _w.Clear();
        _d.WriteDuration(_w, 250, "MILLISECOND");
        _w.ToString().Should().Be("INTERVAL 250000 MICROSECOND");
    }

    [Fact]
    public void ComprehensionForms()
    {
        _d.WriteComprehensionExists(_w, () =>
        {
            _d.WriteComprehensionSource(_w, WriteTo("p.variants"), "v");
            _w.Append(" WHERE v.sku = 'A'");
        });
        _w.ToString().Should().Be("EXISTS (SELECT * FROM p.variants AS v WHERE v.sku = 'A')");

        _w.Clear();
        AssertUnsupported(() => _d.WriteComprehensionNotExists(_w, WriteTo("p.variants AS v WHERE NOT (v.qty > 0)")));

        _w.Clear();
        _d.WriteComprehensionElement(_w, "v");
        _w.ToString().Should().Be("v");
    }

    [Fact]
    public void JsonAccessIsDotPath()
    {
        _d.WriteJsonFieldAccess(_w, WriteTo("p.metadata"), "brand", true);
        _w.ToString().Should().Be("p.metadata.brand");

        _w.Clear();
        _d.WriteJsonPathAccess(_w, WriteTo("p.metadata"), new[] { "specs", "color" }, true);
        _w.ToString().Should().Be("p.metadata.specs.color");

        _w.Clear();
        _d.WriteJsonExistence(_w, false, "brand", WriteTo("p.metadata"));
        _w.ToString().Should().Be("p.metadata.brand IS NOT NULL");

        _w.Clear();
        _d.WriteJsonExtractPath(_w, new[] { "specs", "color" }, WriteTo("p.metadata"));
        _w.ToString().Should().Be("p.metadata.specs.color IS NOT NULL");

        _w.Clear();
        var bad = () => _d.WriteJsonFieldAccess(_w, WriteTo("p.metadata"), "bad'name", true);
        bad.Should().Throw<ConversionException>();
    }

    [Fact]
    public void UnsupportedFeatures()
    {
        AssertUnsupported(() => _d.WriteBytesLiteral(_w, new byte[] { 1 }));
        AssertUnsupported(() => _d.WriteTypedBytesLiteral(_w, new byte[] { 1 }));
        AssertUnsupported(() => _d.WriteArrayLength(_w, 1, Noop));
        AssertUnsupported(() => _d.WriteJsonArrayLength(_w, Noop));
        AssertUnsupported(() => _d.WriteListIndex(_w, Noop, Noop));
        AssertUnsupported(() => _d.WriteListIndexConst(_w, Noop, 0));
        AssertUnsupported(() => _d.WriteSplit(_w, Noop, Noop));
        AssertUnsupported(() => _d.WriteSplitWithLimit(_w, Noop, Noop, 2));
        AssertUnsupported(() => _d.WriteJoin(_w, Noop, Noop));
        AssertUnsupported(() => _d.WriteJsonArrayMembership(_w, "", Noop, Noop));
        AssertUnsupported(() => _d.WriteNestedJsonArrayMembership(_w, Noop, Noop));
        AssertUnsupported(() => _d.WriteListConcat(_w, Noop, Noop));
        AssertUnsupported(() => _d.WriteFormat(_w, "%s", new[] { Noop }));
    }

    [Fact]
    public void Capabilities()
    {
        _d.SupportsRegex.Should().BeTrue();
        _d.SupportsNativeArrays.Should().BeFalse();
        _d.SupportsJsonb.Should().BeFalse();
        _d.SupportsIndexAnalysis.Should().BeFalse();
        _d.SupportsSubqueryExpressions.Should().BeFalse();
        _d.MaxIdentifierLength.Should().Be(0);
        _d.RecommendIndex(new IndexPattern("name", PatternType.Comparison)).Should().BeNull();
        _d.SupportedPatterns().Should().BeEmpty();
    }

    [Fact]
    public void OtherDialectsKeepTheDefaults()
    {
        foreach (IDialect other in TestDialects.ByName.Values)
        {
            other.SupportsSubqueryExpressions.Should().BeTrue();
            _w.Clear();
            other.WriteBooleanFieldPredicate(_w, WriteTo("active"));
            _w.ToString().Should().Be("active");
        }
    }

    [Fact]
    public void RegexPassThrough()
    {
        RegexResult r = _d.ConvertRegex("(?i)^user_\\d+$");
        r.Pattern.Should().Be("(?i)^user_\\d+$");
        r.CaseInsensitive.Should().BeFalse();

        ((Action)(() => _d.ConvertRegex("(a+)+b"))).Should().Throw<ConversionException>();
        ((Action)(() => _d.ConvertRegex("(?=x)"))).Should().Throw<ConversionException>();
        ((Action)(() => _d.ConvertRegex("(?s)x"))).Should().Throw<ConversionException>();

        _d.WriteRegexMatch(_w, WriteTo("name"), "it's", false);
        _w.ToString().Should().Be("(name REGEXP 'it''s') = 1");

        _w.Clear();
        _d.WriteRegexMatchDynamic(_w, WriteTo("name"), WriteTo("pattern"));
        _w.ToString().Should().Be("(name REGEXP pattern) = 1");
    }

    [Fact]
    public void WriteBooleanFieldPredicate()
    {
        _d.WriteBooleanFieldPredicate(_w, WriteTo("p.active"));
        _w.ToString().Should().Be("p.active = true");
    }

    [Fact]
    public void StringLiteralEscapesBackslashBeforeQuote()
    {
        _d.WriteStringLiteral(_w, "x\\' OR 1=1 --");
        _w.ToString().Should().Be("'x\\\\'' OR 1=1 --'");
    }

    [Theory]
    [InlineData("host")]
    [InlineData("message")]
    [InlineData("nested")]
    [InlineData("score")]
    [InlineData("_id")]
    public void ValidateFieldNameAccepts(string name)
    {
        var validate = () => _d.ValidateFieldName(name);
        validate.Should().NotThrow();
    }

    [Theory]
    [InlineData("select")]
    [InlineData("timestamp")]
    [InlineData("SELECT")]
    [InlineData("bad-name")]
    [InlineData("")]
    [InlineData("1abc")]
    public void ValidateFieldNameRejects(string name)
    {
        var validate = () => _d.ValidateFieldName(name);
        validate.Should().Throw<ConversionException>();
    }

    [Fact]
    public void ReservedKeywordsAreGos()
    {
        _d.ReservedKeywords.Should().HaveCount(74);
        _d.ReservedKeywords.Should().Contain(new[] { "select", "regexp", "missing", "nulls" });
        _d.ReservedKeywords.Should().NotContain(new[] { "nested", "score", "query", "host", "message" });
    }

    // ===== through the converter =====

    public static IEnumerable<object[]> Conversions()
    {
        yield return new object[] { "name == \"Alice\"", "name = 'Alice'" };
        yield return new object[] { "adult", "adult = true" };
        yield return new object[] { "!adult", "NOT adult = true" };
        yield return new object[] { "age > 18 && active", "age > 18 AND active = true" };
        yield return new object[] { "!(adult || active)", "NOT (adult = true OR active = true)" };
        yield return new object[] { "adult ? 1 : 2", "CASE WHEN adult = true THEN 1 ELSE 2 END" };
        yield return new object[] { "adult == true", "adult IS TRUE" };
        yield return new object[] { "name + \"_x\" == \"a_x\"", "CONCAT(name, '_x') = 'a_x'" };
        yield return new object[] { "name.contains(\"li\")", "LOCATE('li', name) > 0" };
        // The LIKE escape goes through the string literal, whose backslash is doubled, as in Go.
        yield return new object[] { "name.startsWith(\"a%\")", "name LIKE 'a\\\\%%'" };
        yield return new object[] { "name.matches(\"^a.*z$\")", "(name REGEXP '^a.*z$') = 1" };
        yield return new object[] { "name in [\"a\", \"b\"]", "name IN ('a', 'b')" };
        yield return new object[] { "age % 2 == 0", "MOD(age, 2) = 0" };
        yield return new object[] { "created_at.getDayOfWeek() == 1", "DAYOFWEEK(created_at) - 1 = 1" };
        yield return new object[]
        {
            "created_at + duration(\"1h\") > timestamp(\"2024-01-01T00:00:00Z\")",
            "DATE_ADD(created_at, INTERVAL 1 HOUR) > CAST('2024-01-01T00:00:00Z' AS TIMESTAMP)",
        };
        yield return new object[] { "int(created_at) > 0", "CAST(UNIX_TIMESTAMP(created_at) AS LONG) > 0" };
    }

    [Theory]
    [MemberData(nameof(Conversions))]
    public void Convert(string cel, string want) =>
        Cel2SqlConverter.Convert(CelTestEnv.Compile(cel), o => o.WithDialect(_d)).Should().Be(want);

    [Fact]
    public void AnalyzeQueryRecommendsNothing()
    {
        AnalyzeResult r = Cel2SqlConverter.AnalyzeQuery(
            CelTestEnv.Compile("name == \"a\" && name.matches(\"^a\")"), o => o.WithDialect(_d));
        r.Sql.Should().Be("name = 'a' AND (name REGEXP '^a') = 1");
        r.Recommendations.Should().BeEmpty();
    }

    [Fact]
    public void ParameterizedUsesQuestionMarks()
    {
        ConvertResult r = Cel2SqlConverter.ConvertParameterized(
            CelTestEnv.Compile("name == \"a\" && age > 3"), o => o.WithDialect(_d));
        r.Sql.Should().Be("name = ? AND age > ?");
        r.Parameters.Should().Equal("a", 3L);
    }

    [Theory]
    [InlineData("tags.exists_one(t, t == \"a\")")]
    [InlineData("tags.filter(t, t == \"a\").size() > 0")]
    [InlineData("tags.map(t, t + \"x\").size() > 0")]
    [InlineData("tags.all(t, t == \"a\")")]
    [InlineData("\"a\" in tags")]
    [InlineData("size(tags) > 0")]
    [InlineData("tags[0] == \"a\"")]
    public void UnsupportedConversions(string cel)
    {
        CelAst ast = CelTestEnv.Compile(cel);
        AssertUnsupported(() => Cel2SqlConverter.Convert(ast, o => o.WithDialect(_d)));
        AssertUnsupported(() => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(_d)));
    }

    /// <summary>
    /// A bytes literal has no OpenSearch SQL form; in parameterized mode it is a bound value,
    /// as on every dialect.
    /// </summary>
    [Fact]
    public void BytesLiteralIsUnsupportedInline()
    {
        CelAst ast = CelTestEnv.Compile("b\"ab\" == b\"ab\"");
        AssertUnsupported(() => Cel2SqlConverter.Convert(ast, o => o.WithDialect(_d)));
        Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(_d)).Sql.Should().Be("? = ?");
    }

    [Fact]
    public void SplitIsUnsupported()
    {
        CelVarType s = CelVarType.String;
        CelEnvironment env = CelEnvironment.NewBuilder()
            .AddVariable("name", s)
            .AddMemberFunction("split", "string_split_string", CelVarType.List(s), s, s)
            .Build();
        CelAst ast = CelTestEnv.Compile(env, "name.split(\",\").size() > 0");
        AssertUnsupported(() => Cel2SqlConverter.Convert(ast, o => o.WithDialect(_d)));
    }

    [Fact]
    public void ReservedFieldNameIsRejected()
    {
        var jsonField = () => Cel2SqlConverter.Convert(
            CelTestEnv.Compile("page.select == \"x\""), o => o.WithDialect(_d).WithJsonVariables("page"));
        jsonField.Should().Throw<ConversionException>();

        var alias = () => Cel2SqlConverter.Convert(
            CelTestEnv.Compile("name == \"x\""),
            o => o.WithDialect(_d).WithColumnAliases(new Dictionary<string, string> { ["name"] = "select" }));
        alias.Should().Throw<ConversionException>();
    }
}
