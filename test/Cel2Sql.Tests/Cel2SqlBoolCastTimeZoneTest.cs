using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Errors;
using Xunit;

namespace Cel2Sql.Tests;

/// <summary>
/// Conversions whose SQL depends on the checked type of the argument or on what the dialect
/// can express: <c>int(bool)</c>, <c>string(bool)</c>, the length of a string against the
/// size of a bytes value, and timestamp accessors that take a time zone. Also covers
/// <see cref="CelEnvironmentBuilder.AddFunction"/>, which <c>int(bool)</c> needs to compile.
/// </summary>
public class Cel2SqlBoolCastTimeZoneTest
{
    private static readonly CelEnvironment Env = CelEnvironment.NewBuilder()
        .AddVariable("name", CelVarType.String)
        .AddVariable("email", CelVarType.String)
        .AddVariable("age", CelVarType.Int)
        .AddVariable("adult", CelVarType.Bool)
        .AddVariable("height", CelVarType.Double)
        .AddVariable("data", CelVarType.Bytes)
        .AddVariable("created_at", CelVarType.Timestamp)
        .AddFunction("int", "bool_to_int", CelVarType.Int, CelVarType.Bool)
        .AddFunction("bool", "int_to_bool", CelVarType.Bool, CelVarType.Int)
        .Build();

    private static string Sql(string cel, string dialect) =>
        Cel2SqlConverter.Convert(Env.Compile(cel), o => o.WithDialect(TestDialects.Get(dialect)));

    // --- AddFunction -------------------------------------------------------------------

    [Fact]
    public void GlobalOverloadsDoNotCompileUntilDeclared()
    {
        CelEnvironment plain = CelEnvironment.NewBuilder().AddVariable("adult", CelVarType.Bool).Build();
        Assert.Throws<ConversionException>(() => plain.Compile("int(adult) == 1"));
        Env.Compile("int(adult) == 1").Should().NotBeNull();
        Env.Compile("bool(age)").Should().NotBeNull();
    }

    [Fact]
    public void DeclaredOverloadIsAddedBesideTheStandardOnes()
    {
        Sql("int(\"42\") == 42", TestDialects.PostgreSql).Should().Be("CAST('42' AS BIGINT) = 42");
        Sql("int(height)", TestDialects.PostgreSql).Should().Be("CAST(height AS BIGINT)");
        Sql("bool(\"true\")", TestDialects.PostgreSql).Should().Be("CAST('true' AS BOOLEAN)");
    }

    [Fact]
    public void DeclaredOverloadIsTypeChecked()
    {
        // int(bool) -> int: the result is an int, so comparing it with a string is rejected.
        Assert.Throws<ConversionException>(() => Env.Compile("int(adult) == \"1\""));
    }

    // --- int(bool) ---------------------------------------------------------------------

    [Theory]
    [InlineData(TestDialects.PostgreSql, "CAST(adult AS INTEGER) = 1")]
    [InlineData(TestDialects.MySql, "CAST(adult AS SIGNED) = 1")]
    [InlineData(TestDialects.Sqlite, "CAST(adult AS INTEGER) = 1")]
    [InlineData(TestDialects.DuckDb, "CAST(adult AS BIGINT) = 1")]
    [InlineData(TestDialects.BigQuery, "CAST(adult AS INT64) = 1")]
    [InlineData(TestDialects.Spark, "CAST(adult AS BIGINT) = 1")]
    public void IntOfBoolVariable(string dialect, string expected) =>
        Sql("int(adult) == 1", dialect).Should().Be(expected);

    [Fact]
    public void IntOfBoolExpressionOnPostgres()
    {
        // PostgreSQL has no cast from boolean to bigint; the checked type selects INTEGER.
        Sql("int(true) == 1", TestDialects.PostgreSql).Should().Be("CAST(TRUE AS INTEGER) = 1");
        Sql("int(age > 18) == 1", TestDialects.PostgreSql).Should().Be("CAST(age > 18 AS INTEGER) = 1");
        Sql("int(name.startsWith(\"a\"))", TestDialects.PostgreSql)
            .Should().StartWith("CAST(name LIKE").And.EndWith(" AS INTEGER)");
    }

    [Fact]
    public void IntOfOtherTypesOnPostgresIsUnchanged()
    {
        Sql("int(\"42\")", TestDialects.PostgreSql).Should().Be("CAST('42' AS BIGINT)");
        Sql("int(height)", TestDialects.PostgreSql).Should().Be("CAST(height AS BIGINT)");
        Sql("int(created_at)", TestDialects.PostgreSql).Should().Be("EXTRACT(EPOCH FROM created_at)::bigint");
    }

    // --- string(bool) ------------------------------------------------------------------

    [Theory]
    [InlineData(TestDialects.PostgreSql, "CAST(adult AS TEXT) = 'true'")]
    [InlineData(TestDialects.MySql, "CASE WHEN adult THEN 'true' WHEN NOT adult THEN 'false' END = 'true'")]
    [InlineData(TestDialects.Sqlite, "CASE WHEN adult THEN 'true' WHEN NOT adult THEN 'false' END = 'true'")]
    [InlineData(TestDialects.DuckDb, "CAST(adult AS VARCHAR) = 'true'")]
    [InlineData(TestDialects.BigQuery, "CAST(adult AS STRING) = 'true'")]
    [InlineData(TestDialects.Spark, "CAST(adult AS STRING) = 'true'")]
    public void StringOfBoolVariable(string dialect, string expected) =>
        Sql("string(adult) == \"true\"", dialect).Should().Be(expected);

    /// <summary>
    /// On the dialects without a boolean type, a boolean literal cannot be NULL and gets the
    /// short CASE with ELSE. Anything else can be NULL and gets a branch for false and no
    /// ELSE, so NULL stays NULL instead of becoming the string "false".
    /// </summary>
    [Theory]
    [InlineData(TestDialects.MySql)]
    [InlineData(TestDialects.Sqlite)]
    public void StringOfBoolKeepsNullExceptForALiteral(string dialect)
    {
        Sql("string(true)", dialect).Should().Be("CASE WHEN TRUE THEN 'true' ELSE 'false' END");
        Sql("string(false)", dialect).Should().Be("CASE WHEN FALSE THEN 'true' ELSE 'false' END");
        Sql("string(adult)", dialect).Should().Be("CASE WHEN adult THEN 'true' WHEN NOT adult THEN 'false' END");
        Sql("string(age > 18)", dialect)
            .Should().Be("CASE WHEN age > 18 THEN 'true' WHEN NOT age > 18 THEN 'false' END");
        Sql("string(adult || age > 18)", dialect).Should().Be(
            "CASE WHEN (adult OR age > 18) THEN 'true' WHEN NOT (adult OR age > 18) THEN 'false' END");
    }

    [Fact]
    public void StringOfBoolBindsItsParametersForBothBranches()
    {
        var result = Cel2SqlConverter.ConvertParameterized(
            Env.Compile("string(age > 18) == \"true\""), o => o.WithDialect(TestDialects.Get(TestDialects.MySql)));
        result.Sql.Should().Be("CASE WHEN age > ? THEN 'true' WHEN NOT age > ? THEN 'false' END = ?");
        result.Parameters.Should().Equal(18L, 18L, "true");
    }

    [Fact]
    public void StringOfOtherTypesIsStillACast()
    {
        Sql("string(age)", TestDialects.MySql).Should().Be("CAST(age AS CHAR)");
        Sql("string(age)", TestDialects.Sqlite).Should().Be("CAST(age AS TEXT)");
        Sql("string(height)", TestDialects.MySql).Should().Be("CAST(height AS CHAR)");
    }

    // --- size(string) and size(bytes) on MySQL -----------------------------------------

    [Fact]
    public void MySqlCountsCharactersForStringsAndBytesForBytes()
    {
        Sql("size(name) == 3", TestDialects.MySql).Should().Be("CHAR_LENGTH(name) = 3");
        Sql("size(name + email)", TestDialects.MySql).Should().Be("CHAR_LENGTH(CONCAT(name, email))");
        Sql("size(data) == 3", TestDialects.MySql).Should().Be("LENGTH(data) = 3");
        Sql("data.size()", TestDialects.MySql).Should().Be("LENGTH(data)");
    }

    // --- size(bytes) on every dialect --------------------------------------------------

    /// <summary>
    /// size() of bytes counts bytes. DuckDB has no LENGTH for a BLOB, so it is octet_length
    /// there, chosen by the checked type and not by the shape of the operand.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "LENGTH(data) = 4", "LENGTH(data)")]
    [InlineData(TestDialects.MySql, "LENGTH(data) = 4", "LENGTH(data)")]
    [InlineData(TestDialects.Sqlite, "LENGTH(data) = 4", "LENGTH(data)")]
    [InlineData(TestDialects.DuckDb, "octet_length(data) = 4", "octet_length(data)")]
    [InlineData(TestDialects.BigQuery, "LENGTH(data) = 4", "LENGTH(data)")]
    [InlineData(TestDialects.Spark, "LENGTH(data) = 4", "LENGTH(data)")]
    public void SizeOfABytesColumnCountsBytes(string dialect, string comparison, string member)
    {
        Sql("size(data) == 4", dialect).Should().Be(comparison);
        Sql("data.size()", dialect).Should().Be(member);
        Sql("size(bytes(name)) == 4", dialect).Should().StartWith(comparison.Substring(0, comparison.IndexOf('(') + 1));
    }

    /// <summary>
    /// A bytes literal inside size() has nothing else to give it a type, so it is written as
    /// a binary value by itself: on PostgreSQL and DuckDB an untyped '\x...' is text, and
    /// its length would count the characters of the escape. On DuckDB every byte is escaped,
    /// because a string cast to BLOB reads \xHH as one byte and any other character as itself.
    /// </summary>
    [Theory]
    [InlineData(TestDialects.PostgreSql, "LENGTH('\\xc3ab'::bytea) = 2")]
    [InlineData(TestDialects.MySql, "LENGTH(X'c3ab') = 2")]
    [InlineData(TestDialects.Sqlite, "LENGTH(X'c3ab') = 2")]
    [InlineData(TestDialects.DuckDb, "octet_length('\\xC3\\xAB'::BLOB) = 2")]
    [InlineData(TestDialects.BigQuery, "LENGTH(b\"\\303\\253\") = 2")]
    [InlineData(TestDialects.Spark, "LENGTH(X'C3AB') = 2")]
    public void ABytesLiteralInsideSizeIsTyped(string dialect, string expected) =>
        Sql("size(b\"\\xc3\\xab\") == 2", dialect).Should().Be(expected);

    [Theory]
    [InlineData(TestDialects.PostgreSql, "LENGTH('\\x27615c00'::bytea) = 4")]
    [InlineData(TestDialects.DuckDb, "octet_length('\\x27\\x61\\x5C\\x00'::BLOB) = 4")]
    public void ATypedBytesLiteralEscapesEveryByte(string dialect, string expected) =>
        // A quote, a letter, a backslash and a zero byte.
        Sql("size(b\"'a\\\\\\x00\") == 4", dialect).Should().Be(expected);

    [Fact]
    public void ABytesLiteralComparedWithABytesValueStaysUntyped()
    {
        // The other operand gives the literal its type (casts/cast_bytes_comparison).
        Sql("bytes(\"test\") == b\"test\"", TestDialects.PostgreSql)
            .Should().Be("CAST('test' AS BYTEA) = '\\x74657374'");
        Sql("data == b\"test\"", TestDialects.PostgreSql).Should().Be("data = '\\x74657374'");
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql, "LENGTH($1) = $2")]
    [InlineData(TestDialects.DuckDb, "octet_length($1) = $2")]
    [InlineData(TestDialects.MySql, "LENGTH(?) = ?")]
    public void AParameterizedBytesLiteralInsideSizeIsBound(string dialect, string expected)
    {
        ConvertResult result = Cel2SqlConverter.ConvertParameterized(
            Env.Compile("size(b\"\\xc3\\xab\") == 2"), o => o.WithDialect(TestDialects.Get(dialect)));
        result.Sql.Should().Be(expected);
        result.Parameters.Should().HaveCount(2);
        result.Parameters[0].Should().BeEquivalentTo(new byte[] { 0xC3, 0xAB });
        result.Parameters[1].Should().Be(2L);
    }

    [Fact]
    public void MySqlUsesCharLengthWhereverAStringLengthIsWritten()
    {
        Sql("name.endsWith(email)", TestDialects.MySql).Should().Be("RIGHT(name, CHAR_LENGTH(email)) = email");
        Sql("name.endsWith(email)", TestDialects.PostgreSql).Should().Be("RIGHT(name, LENGTH(email)) = email");
    }

    // --- timestamp accessors with a time zone ------------------------------------------

    public static IEnumerable<object[]> Accessors() =>
        new[]
        {
            "getFullYear", "getMonth", "getDate", "getDayOfMonth", "getDayOfYear",
            "getDayOfWeek", "getHours", "getMinutes", "getSeconds", "getMilliseconds",
        }.Select(a => new object[] { a });

    [Theory]
    [MemberData(nameof(Accessors))]
    public void MySqlConvertsTheZoneWithConvertTz(string accessor)
    {
        string sql = Sql($"created_at.{accessor}(\"Asia/Tokyo\")", TestDialects.MySql);
        sql.Should().Contain("CONVERT_TZ(created_at, '+00:00', 'Asia/Tokyo')");
        sql.Should().NotContain("AT TIME ZONE");
        Sql($"created_at.{accessor}()", TestDialects.MySql).Should().NotContain("CONVERT_TZ");
    }

    [Fact]
    public void MySqlGetHoursWithZone() =>
        Sql("created_at.getHours(\"Asia/Tokyo\") == 19", TestDialects.MySql)
            .Should().Be("EXTRACT(HOUR FROM CONVERT_TZ(created_at, '+00:00', 'Asia/Tokyo')) = 19");

    [Theory]
    [MemberData(nameof(Accessors))]
    public void SqliteRefusesAZone(string accessor)
    {
        var ast = Env.Compile($"created_at.{accessor}(\"Asia/Tokyo\")");
        var e = Assert.Throws<ConversionException>(
            () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(TestDialects.Get(TestDialects.Sqlite))));
        e.UserMessage.Should().Contain("Unsupported");
        Assert.Throws<ConversionException>(
            () => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(TestDialects.Get(TestDialects.Sqlite))));
        // Without a zone the accessor still converts.
        Sql($"created_at.{accessor}()", TestDialects.Sqlite).Should().Contain("strftime(");
    }

    [Theory]
    [InlineData(TestDialects.PostgreSql)]
    [InlineData(TestDialects.DuckDb)]
    [InlineData(TestDialects.BigQuery)]
    [InlineData(TestDialects.Spark)]
    public void OtherDialectsKeepAtTimeZone(string dialect) =>
        Sql("created_at.getHours(\"Asia/Tokyo\")", dialect)
            .Should().Be("EXTRACT(HOUR FROM created_at AT TIME ZONE 'Asia/Tokyo')");
}
