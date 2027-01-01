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
        _d.ExistsAsFieldPredicate.Should().BeTrue();
        _d.WriteNestedField(_w, WriteTo("p.variants.sku"), WriteTo("p.variants"));
        _w.ToString().Should().Be("nested(p.variants.sku, p.variants)");

        // PartiQL EXISTS runs on the plugin's legacy engine only: never written.
        _w.Clear();
        AssertUnsupported(() => _d.WriteComprehensionExists(_w, WriteTo("p.variants AS v WHERE v.sku = 'A'")));
        AssertUnsupported(() => _d.WriteComprehensionNotExists(_w, WriteTo("p.variants AS v WHERE NOT (v.qty > 0)")));
        AssertUnsupported(() => _d.WriteUnnest(_w, WriteTo("p.variants")));
    }

    [Fact]
    public void BooleanComparisons()
    {
        _d.WriteBoolComparison(_w, WriteTo("adult"), true, false);
        _w.ToString().Should().Be("adult = true");
        _w.Clear();
        _d.WriteBoolComparison(_w, WriteTo("adult"), false, false);
        _w.ToString().Should().Be("adult = false");
        _w.Clear();
        _d.WriteBoolComparison(_w, WriteTo("adult"), true, true);
        _w.ToString().Should().Be("NOT adult = true");
        _w.Clear();
        _d.WriteBoolComparison(_w, WriteTo("adult"), false, true);
        _w.ToString().Should().Be("NOT adult = false");
        _d.PushesNegationDown.Should().BeTrue();
    }

    [Fact]
    public void StringForms()
    {
        _d.AffixMatchUsesLike.Should().BeFalse();
        _d.WriteStartsWith(_w, WriteTo("name"), WriteTo("'a'"), false);
        _w.ToString().Should().Be("LOCATE('a', name) = 1");
        _w.Clear();
        _d.WriteStartsWith(_w, WriteTo("name"), WriteTo("'a'"), true);
        _w.ToString().Should().Be("LOCATE('a', name) != 1");
        _w.Clear();
        _d.WriteEndsWith(_w, WriteTo("name"), WriteTo("'z'"), false);
        _w.ToString().Should().Be("LOCATE(REVERSE('z'), REVERSE(name)) = 1");
        _w.Clear();
        _d.WriteNegatedContains(_w, WriteTo("name"), WriteTo("'li'"));
        _w.ToString().Should().Be("LOCATE('li', name) <= 0");
        _w.Clear();
        _d.WriteSubstringIntArg(_w, WriteTo("3"), grouped: false);
        _w.ToString().Should().Be("3");
        _w.Clear();
        _d.WriteSubstringIntArg(_w, WriteTo("age - 30"), grouped: true);
        _w.ToString().Should().Be("CAST(age - 30 AS INT)");
        _d.CastsIndexOfOffsetSum.Should().BeTrue();
        _w.Clear();
        _d.WriteUnaryMinus(_w, WriteTo("age"));
        _w.ToString().Should().Be("0 - age");
        _d.IsCompoundUnaryMinus.Should().BeTrue();
        AssertUnsupported(() => _d.WriteStringLength(_w, WriteTo("name")));
    }

    [Fact]
    public void JsonAccessIsDotPath()
    {
        _d.WriteJsonFieldAccess(_w, WriteTo("p.metadata"), "brand", true);
        _w.ToString().Should().Be("p.metadata.brand");

        _w.Clear();
        _d.WriteJsonPathAccess(_w, WriteTo("p.metadata"), new[] { "specs", "color" }, true);
        _w.ToString().Should().Be("p.metadata.specs.color");

        // A JSON null is not indexed, so has() of a JSON key cannot be told from a missing key.
        _d.SupportsJsonKeyPresence.Should().BeFalse();
        AssertUnsupported(() => _d.WriteJsonExistence(_w, false, "brand", WriteTo("p.metadata")));
        AssertUnsupported(() => _d.WriteJsonExtractPath(_w, new[] { "specs", "color" }, WriteTo("p.metadata")));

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
        AssertUnsupported(() => _d.WriteJsonArrayLength(_w, true, Noop));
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
        _d.MaxIdentifierLength.Should().Be(50000);
        _d.RecommendIndex(new IndexPattern("name", PatternType.Comparison)).Should().BeNull();
        _d.SupportedPatterns().Should().BeEmpty();
    }

    [Fact]
    public void OtherDialectsKeepTheDefaults()
    {
        foreach (IDialect other in TestDialects.ByName.Values.Where(d => d is not OpenSearchDialect))
        {
            other.SupportsSubqueryExpressions.Should().BeTrue();
            _w.Clear();
            other.WriteBooleanFieldPredicate(_w, WriteTo("active"));
            _w.ToString().Should().Be("active");
            _w.Clear();
            other.WriteBoolComparison(_w, WriteTo("active"), false, true);
            _w.ToString().Should().Be("active IS NOT FALSE");
            other.PushesNegationDown.Should().BeFalse();
            other.AffixMatchUsesLike.Should().BeTrue();
            other.CastsIndexOfOffsetSum.Should().BeFalse();
            other.IsCompoundUnaryMinus.Should().BeFalse();
            other.SupportsJsonKeyPresence.Should().BeTrue();
            other.ExistsAsFieldPredicate.Should().BeFalse();
            _w.Clear();
            other.WriteUnaryMinus(_w, WriteTo("age"));
            _w.ToString().Should().Be("-age");
            AssertUnsupported(() => other.WriteNestedField(_w, Noop, Noop));
            AssertUnsupported(() => other.WriteStartsWith(_w, Noop, Noop, false));
            AssertUnsupported(() => other.WriteEndsWith(_w, Noop, Noop, false));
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

        // REGEXP matches the whole string: the pattern is wrapped to match any part of it.
        _d.WriteRegexMatch(_w, WriteTo("name"), "it's", false);
        _w.ToString().Should().Be("(name REGEXP '[\\\\s\\\\S]*(?:it''s)[\\\\s\\\\S]*') = 1");

        _w.Clear();
        _d.WriteNegatedRegexMatch(_w, WriteTo("name"), "a+", false);
        _w.ToString().Should().Be("(name REGEXP '[\\\\s\\\\S]*(?:a+)[\\\\s\\\\S]*') != 1");

        _w.Clear();
        _d.WriteRegexMatchDynamic(_w, WriteTo("name"), WriteTo("pattern"));
        _w.ToString().Should().Be("(name REGEXP CONCAT('[\\\\s\\\\S]*(?:', pattern, ')[\\\\s\\\\S]*')) = 1");

        _w.Clear();
        _d.WriteNegatedRegexMatchDynamic(_w, WriteTo("name"), WriteTo("pattern"));
        _w.ToString().Should().Be("(name REGEXP CONCAT('[\\\\s\\\\S]*(?:', pattern, ')[\\\\s\\\\S]*')) != 1");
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
    [InlineData("month")]
    [InlineData("timestamp")]
    [InlineData("_id")]
    public void ValidateFieldNameAccepts(string name)
    {
        var validate = () => _d.ValidateFieldName(name);
        validate.Should().NotThrow();
    }

    [Theory]
    [InlineData("select")]
    [InlineData("score")]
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
    public void ReservedKeywordsAreSpecs()
    {
        // SPEC.md, appendix "Reserved words", OpenSearch (suite v0.30.0).
        _d.ReservedKeywords.Should().HaveCount(163);
        _d.ReservedKeywords.Should().Contain(new[] { "select", "regexp", "missing", "nulls", "score", "query" });
        _d.ReservedKeywords.Should().NotContain(new[] { "nested", "host", "message", "month", "day", "timestamp" });
    }

    // ===== through the converter =====

    public static IEnumerable<object[]> Conversions()
    {
        yield return new object[] { "name == \"Alice\"", "name = 'Alice'" };
        yield return new object[] { "adult", "adult = true" };
        // Negation is pushed down to the leaves (conformance SPEC.md, "OpenSearch", "Negation").
        yield return new object[] { "!adult", "adult = false" };
        yield return new object[] { "adult != true", "NOT adult = true" };
        yield return new object[] { "!(adult == true)", "NOT adult = true" };
        yield return new object[] { "!(name == \"a\")", "NOT name = 'a'" };
        yield return new object[] { "!(age < 3 || age >= 9)", "age >= 3 AND age < 9" };
        yield return new object[] { "active && !(age > 3 && name == \"a\")", "active = true AND (age <= 3 OR NOT name = 'a')" };
        yield return new object[] { "!(age > 3 && name == \"a\") && active", "(age <= 3 OR NOT name = 'a') AND active = true" };
        yield return new object[] { "!(age > 3 && name == \"a\")", "age <= 3 OR NOT name = 'a'" };
        yield return new object[] { "!(adult || active)", "adult = false AND active = false" };
        yield return new object[] { "!!adult", "adult = true" };
        yield return new object[] { "active && !!(adult || age > 3)", "active = true AND (adult = true OR age > 3)" };
        yield return new object[] { "!(null_var == null)", "null_var IS NOT NULL" };
        yield return new object[] { "!(name in [\"a\", \"b\"])", "NOT name = 'a' AND NOT name = 'b'" };
        yield return new object[] { "!name.startsWith(\"a\")", "LOCATE('a', name) != 1" };
        yield return new object[] { "!name.endsWith(\"z\")", "LOCATE(REVERSE('z'), REVERSE(name)) != 1" };
        yield return new object[] { "!name.contains(\"li\")", "LOCATE('li', name) <= 0" };
        yield return new object[] { "!name.matches(\"a+\")", "(name REGEXP '[\\\\s\\\\S]*(?:a+)[\\\\s\\\\S]*') != 1" };
        // exists() as a predicate on the field (conformance SPEC.md, "OpenSearch", "Comprehensions").
        yield return new object[] { "tags.exists(t, t == \"a\")", "tags = 'a'" };
        yield return new object[] { "tags.exists(t, \"a\" < t)", "tags > 'a'" };
        yield return new object[] { "[\"a\", \"b\"].exists(t, name.startsWith(t))", "(LOCATE('a', name) = 1 OR LOCATE('b', name) = 1)" };
        yield return new object[] { "-age < 3", "0 - age < 3" };
        yield return new object[] { "3 - -age > 1", "3 - (0 - age) > 1" };
        yield return new object[] { "-age * 2 < 3", "(0 - age) * 2 < 3" };
        yield return new object[] { "age > 18 && active", "age > 18 AND active = true" };
        yield return new object[] { "adult ? 1 : 2", "CASE adult = true WHEN TRUE THEN 1 WHEN FALSE THEN 2 END" };
        // exists() over a list literal is a disjunction, which has a value in a script.
        yield return new object[] { "([17, 45].exists(a, a == age) ? 1 : 0) == 1", "(CASE (age IS NOT NULL AND 17 = age OR age IS NOT NULL AND 45 = age) WHEN TRUE THEN 1 WHEN FALSE THEN 0 END) = 1" };
        yield return new object[] { "adult == true", "adult = true" };
        yield return new object[] { "adult == false", "adult = false" };
        yield return new object[] { "name + \"_x\" == \"a_x\"", "CONCAT(name, '_x') = 'a_x'" };
        yield return new object[] { "name.contains(\"li\")", "LOCATE('li', name) > 0" };
        // LIKE ignores case: LOCATE, which takes the prefix as it is.
        yield return new object[] { "name.startsWith(\"a%\")", "LOCATE('a%', name) = 1" };
        yield return new object[] { "name.endsWith(\"z\")", "LOCATE(REVERSE('z'), REVERSE(name)) = 1" };
        yield return new object[] { "name.matches(\"^a.*z$\")", "(name REGEXP '[\\\\s\\\\S]*(?:^a.*z$)[\\\\s\\\\S]*') = 1" };
        yield return new object[] { "name in [\"a\", \"b\"]", "name IN ('a', 'b')" };
        yield return new object[] { "age % 2 == 0", "age % 2 = 0" };
        yield return new object[] { "created_at.getDayOfWeek() == 1", "DAYOFWEEK(created_at) - 1 = 1" };
        yield return new object[]
        {
            "created_at + duration(\"1h\") > timestamp(\"2024-01-01T00:00:00Z\")",
            "DATE_ADD(created_at, INTERVAL 1 HOUR) > CAST('2024-01-01T00:00:00Z' AS TIMESTAMP)",
        };
        yield return new object[] { "int(created_at) > 0", "CAST(UNIX_TIMESTAMP(created_at) AS LONG) > 0" };
        // A boolean literal that is a condition is 1 = 1 or 1 = 0, negated the other (conformance
        // SPEC.md, "OpenSearch", "Constant conditions"); so is a condition that is constant by the
        // rule of "Empty lists". A literal compared with a value is not a condition.
        yield return new object[] { "true", "1 = 1" };
        yield return new object[] { "false", "1 = 0" };
        yield return new object[] { "!false", "1 = 1" };
        yield return new object[] { "!!true", "1 = 1" };
        yield return new object[] { "adult || false", "adult = true OR 1 = 0" };
        yield return new object[] { "!(age > 3 && true)", "age <= 3 OR 1 = 0" };
        // A column compared (conformance SPEC.md, "NULL columns"): NOT x = v, and in a
        // conditional's condition x IS NOT NULL AND x = v; a boolean expression compared with a
        // literal ("Comparisons with true and false"). Two columns are refused (TwoColumnsRefused).
        yield return new object[] { "name != \"x\"", "NOT name = 'x'" };
        yield return new object[] { "(name == \"x\" ? 1 : 0) == 1",
            "(CASE name IS NOT NULL AND name = 'x' WHEN TRUE THEN 1 WHEN FALSE THEN 0 END) = 1" };
        yield return new object[] { "(age > 3) != true", "(age > 3) != true" };
        yield return new object[] { "!((age > 3) == false)", "(age > 3) != false" };
        yield return new object[] { "true ? age : 2", "CASE 1 = 1 WHEN TRUE THEN age WHEN FALSE THEN CAST(2 AS LONG) END" };
        yield return new object[] { "adult == false || age > 3", "adult = false OR age > 3" };
        yield return new object[] { "[].all(x, x == name)", "1 = 1" };
        yield return new object[] { "[].exists_one(x, x == name) || age > 3", "1 = 0 OR age > 3" };
        yield return new object[] { "!(age > 3 || name in [])", "age <= 3 AND 1 = 1" };
    }

    [Theory]
    [MemberData(nameof(Conversions))]
    public void Convert(string cel, string want) =>
        Cel2SqlConverter.Convert(CelTestEnv.Compile(cel), o => o.WithDialect(_d)).Should().Be(want);

    /// <summary>
    /// <c>==</c> and <c>!=</c> of two columns have no form wherever they are: <c>NOT name = email</c>
    /// selects a document with neither field and <c>name = email</c> misses it (conformance
    /// SPEC.md, "NULL columns", suite v0.26.0).
    /// </summary>
    [Theory]
    [InlineData("name != email")]
    [InlineData("name == email")]
    [InlineData("!(name == email)")]
    [InlineData("(name == email ? 1 : 0) == 1")]
    [InlineData("age > 3 && email == name")]
    public void TwoColumnsRefused(string cel)
    {
        AssertUnsupported(() => Cel2SqlConverter.Convert(CelTestEnv.Compile(cel), o => o.WithDialect(_d)));
        AssertUnsupported(() => Cel2SqlConverter.ConvertParameterized(CelTestEnv.Compile(cel), o => o.WithDialect(_d)));
    }

    [Fact]
    public void AnalyzeQueryRecommendsNothing()
    {
        AnalyzeResult r = Cel2SqlConverter.AnalyzeQuery(
            CelTestEnv.Compile("name == \"a\" && name.matches(\"^a\")"), o => o.WithDialect(_d));
        r.Sql.Should().Be("name = 'a' AND (name REGEXP '[\\\\s\\\\S]*(?:^a)[\\\\s\\\\S]*') = 1");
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
    [InlineData("tags.exists(t, t != \"a\")")]
    [InlineData("tags.exists(t, t == name)")]
    [InlineData("tags.exists(t, t.startsWith(\"a\"))")]
    [InlineData("tags.exists(t, t > \"a\" && t < \"c\")")]
    [InlineData("tags.exists(t, tags.exists(u, t == u))")]
    [InlineData("!tags.all(t, t == \"a\")")]
    // ! of exists() over a list of scalars: a NULL or missing list cannot be told from an empty
    // one (conformance SPEC.md, "NULL list columns").
    [InlineData("!tags.exists(t, t == \"a\")")]
    [InlineData("![\"a\", \"b\"].exists(t, name == t)")]
    [InlineData("!has(page.title)")]
    [InlineData("has(page.title)")]
    [InlineData("\"title\" in page")]
    [InlineData("size(name) > 3")]
    [InlineData("!(adult ? active : adult)")]
    [InlineData("!(name in tags)")]
    [InlineData("\"a\" in tags")]
    [InlineData("size(tags) > 0")]
    [InlineData("tags[0] == \"a\"")]
    // exists() over a field used as a value runs in a script, which sees one value of the field
    // (conformance SPEC.md, "Conditionals").
    [InlineData("(tags.exists(t, t == \"a\") ? 1 : 0) == 1")]
    [InlineData("tags.exists(t, t == \"a\") == true")]
    [InlineData("tags.exists(t, t == \"a\") != adult")]
    [InlineData("adult ? tags.exists(t, t == \"a\") : active")]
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

    /// <summary>SUBSTRING takes INTEGER positions; a CEL int is a LONG, so a bound that is not a literal is cast.</summary>
    [Theory]
    [InlineData("name.substring(age - 30) == \"x\"", "SUBSTRING(name, CAST(age - 30 AS INT) + 1) = 'x'")]
    [InlineData("name.substring(1, age) == \"x\"", "SUBSTRING(name, 2, CAST(age AS INT) - 1) = 'x'")]
    [InlineData("name.substring(age, 3) == \"x\"", "SUBSTRING(name, CAST(age AS INT) + 1, 3 - CAST(age AS INT)) = 'x'")]
    [InlineData("name.charAt(age) == \"x\"", "SUBSTRING(name, CAST(age AS INT) + 1, 1) = 'x'")]
    [InlineData("name.substring(1, 3) == \"x\"", "SUBSTRING(name, 2, 2) = 'x'")]
    [InlineData("name.indexOf(\"e\", age) > 1",
        "CASE WHEN POSITION('e' IN SUBSTRING(name, CAST(age AS INT) + 1)) > 0 "
        + "THEN POSITION('e' IN SUBSTRING(name, CAST(age AS INT) + 1)) + CAST(age AS INT) - 1 ELSE -1 END > 1")]
    public void SubstringBoundsAreIntegers(string cel, string want)
    {
        CelVarType s = CelVarType.String;
        CelVarType i = CelVarType.Int;
        CelEnvironment env = CelEnvironment.NewBuilder()
            .AddVariable("name", s)
            .AddVariable("age", i)
            .AddMemberFunction("charAt", "string_char_at_int", s, s, i)
            .AddMemberFunction("substring", "string_substring_int", s, s, i)
            .AddMemberFunction("substring", "string_substring_int_int", s, s, i, i)
            .AddMemberFunction("indexOf", "string_index_of_string_int", i, s, s, i)
            .Build();
        Cel2SqlConverter.Convert(CelTestEnv.Compile(env, cel), o => o.WithDialect(_d)).Should().Be(want);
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
