using System.Data.Common;
using AwesomeAssertions;
using Cel2Sql.Cel;
using Cel2Sql.Errors;
using Cel2Sql.IntegrationTests.Fixtures;
using Xunit;

namespace Cel2Sql.IntegrationTests;

/// <summary>
/// Runs, on a real engine, the forms the conformance suite v0.4.0 found wrong: a JSON access
/// where something stands to its left (DuckDB before 2.0 reads <c>a AND j-&gt;&gt;'k' = 'v'</c>
/// with <c>a AND j</c> as the left operand), membership in a JSON list (DuckDB's
/// <c>json_each</c> value is JSON), list concatenation (MySQL's <c>||</c> is a logical OR), a
/// case-insensitive regex (MySQL's <c>REGEXP</c> follows the column's collation), a regex
/// pattern from a column, and <c>split()</c>, which MySQL cannot do; and the forms v0.5.0 found
/// wrong where the suite has no case of their own: JSON numbers under <c>*</c>, <c>%</c> and unary
/// minus, <c>endsWith()</c> with a suffix that is not a literal, <c>indexOf()</c> with an offset
/// and <c>lastIndexOf()</c>, and <c>all()</c> over the result of <c>filter()</c>; and the forms
/// v0.6.0 found wrong, with offsets and starts that are not literals, which its cases do not
/// have: <c>lastIndexOf()</c> with an offset and <c>substring()</c> with an expression for a
/// start; and the form v0.8.0 found wrong outside a comprehension, which its cases do not
/// have: a dyn JSON value in arithmetic with a number; and the class v0.9.0 found wrong, double
/// literals that are whole numbers, with magnitudes its cases do not have; and the classes
/// v0.12.1 found wrong, in forms its cases do not have: the empty list literal under
/// <c>all()</c>, <c>exists_one()</c> and inside a comprehension, and a JSON value in a list,
/// negated, by an index as well as a field. Each check runs with inline SQL and with bound
/// parameters.
///
/// The table <c>form_probe</c> has five rows:
/// <list type="table">
/// <item>1: Alice, 30, pattern <c>^A</c>, title home, labels x and y, tags admin, list a, suffix ice, counts a 2.</item>
/// <item>2: alice, 17, pattern <c>^b</c>, no title, no labels, tags dev, suffix <c>%e</c>, counts a -3.</item>
/// <item>3: Carol, 45, pattern <c>ro</c>, title about, labels xx and "x y", list unique, suffix ro, counts a 5.</item>
/// <item>4: run test now, 33, no pattern, title test, no labels key, tags unique, suffix now, no counts.</item>
/// <item>5: Bob, 45, no pattern, title Best, labels x, no suffix, counts a 0.</item>
/// </list>
/// MySQL's string columns compare case-sensitively (<c>utf8mb4_0900_as_cs</c>), as the suite's
/// fixtures declare them.
/// </summary>
public abstract class OperatorFormsTestBase
{
    private static readonly CelEnvironment Env = BuildEnv(CelVarType.Int);

    /// <summary>The environment with counts a map&lt;string,dyn&gt;: its values are dyn JSON values.</summary>
    private static readonly CelEnvironment DynEnv = BuildEnv(CelVarType.Dyn);

    private static CelEnvironment BuildEnv(CelVarType countsValue)
    {
        CelVarType s = CelVarType.String;
        CelEnvironmentBuilder b = CelEnvironment.NewBuilder()
            .AddVariable("name", s)
            .AddVariable("age", CelVarType.Int)
            .AddVariable("pattern", s)
            .AddVariable("page", CelVarType.Map(s, s))
            .AddVariable("doc", CelVarType.Map(s, CelVarType.List(s)))
            .AddVariable("tags", CelVarType.List(s))
            .AddVariable("string_list", CelVarType.List(s))
            .AddVariable("suffix", s)
            .AddVariable("counts", CelVarType.Map(s, countsValue));
        b.AddMemberFunction("split", "string_split_string", CelVarType.List(s), s, s);
        b.AddMemberFunction("split", "string_split_string_int", CelVarType.List(s), s, s, CelVarType.Int);
        b.AddMemberFunction("indexOf", "string_index_of_string_int", CelVarType.Int, s, s, CelVarType.Int);
        b.AddMemberFunction("lastIndexOf", "string_last_index_of_string", CelVarType.Int, s, s);
        b.AddMemberFunction("lastIndexOf", "string_last_index_of_string_int", CelVarType.Int, s, s, CelVarType.Int);
        b.AddMemberFunction("charAt", "string_char_at_int", s, s, CelVarType.Int);
        b.AddMemberFunction("substring", "string_substring_int_int", s, s, CelVarType.Int, CelVarType.Int);
        return b.Build();
    }

    private readonly IDialectFixture _fixture;

    protected OperatorFormsTestBase(IDialectFixture fixture, params string[] setup)
    {
        _fixture = fixture;
        Execute("DROP TABLE IF EXISTS form_probe");
        foreach (string sql in setup)
        {
            Execute(sql);
        }
    }

    private void Execute(string sql)
    {
        using DbCommand cmd = _fixture.Connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void AssertSelects(string cel, params int[] expectedIds) =>
        AssertSelectsIn(new[] { false, true }, cel, expectedIds);

    private void AssertSelectsIn(bool[] modes, string cel, params int[] expectedIds) =>
        AssertSelectsIn(Env, modes, cel, expectedIds);

    private void AssertSelectsIn(CelEnvironment env, bool[] modes, string cel, params int[] expectedIds)
    {
        foreach (bool parameterized in modes)
        {
            CelAst ast = env.Compile(cel);
            var ids = new SortedSet<int>();
            string where;
            DbCommand cmd;
            if (parameterized)
            {
                ConvertResult result = Cel2SqlConverter.ConvertParameterized(ast, o => o
                    .WithDialect(_fixture.Dialect).WithJsonVariables("page", "doc", "counts"));
                where = result.Sql;
                cmd = _fixture.BuildParamCommand("SELECT id FROM form_probe WHERE " + where, result.Parameters);
            }
            else
            {
                where = Cel2SqlConverter.Convert(ast, o => o
                    .WithDialect(_fixture.Dialect).WithJsonVariables("page", "doc", "counts"));
                cmd = _fixture.Connection.CreateCommand();
                cmd.CommandText = "SELECT id FROM form_probe WHERE " + where;
            }
            using (cmd)
            using (DbDataReader reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    ids.Add(Convert.ToInt32(reader.GetValue(0)));
                }
            }
            ids.Should().BeEquivalentTo(expectedIds, $"CEL '{cel}' -> SQL '{where}' (parameterized: {parameterized})");
        }
    }

    private void AssertUnsupported(string cel)
    {
        CelAst ast = Env.Compile(cel);
        var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(_fixture.Dialect).WithJsonVariables("page", "doc", "counts"));
        convert.Should().Throw<ConversionException>();
        var parameterized = () => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(_fixture.Dialect).WithJsonVariables("page", "doc", "counts"));
        parameterized.Should().Throw<ConversionException>();
    }

    /// <summary>A JSON access with something to its left, on either side of a comparison.</summary>
    protected void AssertJsonAccess()
    {
        AssertSelects("page.title == \"test\"", 4);
        AssertSelects("age > 30 && page.title == \"test\"", 4);
        AssertSelects("page.title == \"test\" || page.title == \"about\"", 3, 4);
        AssertSelects("\"test\" == page.title", 4);
        AssertSelects("!(page.title == \"test\")", 1, 3, 5);
        AssertSelects("age > 30 && (page.title == \"test\" || page.title == \"Best\")", 4, 5);
        AssertSelects("age > 30 && page.title in [\"test\", \"about\"]", 3, 4);
        AssertSelects("age > 30 && page.title.startsWith(\"te\")", 4);
    }

    /// <summary>Membership in a JSON list compares the elements as text.</summary>
    protected void AssertJsonListMembership()
    {
        AssertSelects("\"x\" in doc.labels", 1, 5);
        AssertSelects("age > 30 && \"x\" in doc.labels", 5);
    }

    /// <summary>Two lists joined, then searched or counted.</summary>
    protected void AssertListConcat()
    {
        AssertSelects("\"unique\" in tags + string_list", 3, 4);
        AssertSelects("age in [17] + [45]", 2, 3, 5);
        AssertSelects("size(tags + string_list) == 2", 1);
    }

    /// <summary>(?i) ignores case whatever the collation; a pattern can come from a column.</summary>
    protected void AssertRegex()
    {
        AssertSelects("name.matches(\"(?i)^alice$\")", 1, 2);
        AssertSelects("name.matches(\"^alice$\")", 2);
        AssertSelects("name.matches(pattern)", 1, 3);
        AssertSelects("age > 20 && name.matches(pattern)", 1, 3);
    }

    /// <summary>
    /// A JSON number (a value of a map&lt;string,int&gt;) is a number wherever it appears; its
    /// <c>(x) + 0</c> form on MySQL and SQLite is parenthesised under <c>*</c>, <c>%</c> and unary minus.
    /// </summary>
    protected void AssertJsonNumbers()
    {
        AssertSelects("counts.a * 2 == 4", 1);
        AssertSelects("-counts.a == 3", 2);
        AssertSelects("counts.a % 2 == 1", 3);
        AssertSelects("counts[\"a\"] + 1 == 6", 3);
        AssertSelects("age > counts.a * 10", 1, 2, 5);
    }

    /// <summary>
    /// A JSON value whose CEL type is dyn (a value of a map&lt;string,dyn&gt;) is a number as an
    /// operand of arithmetic with a number, and as the operand of unary minus: it is written in
    /// the numeric form, parenthesised under <c>*</c> and <c>/</c>. Uncast, it is text, and
    /// PostgreSQL reads <c>counts-&gt;&gt;'a' * 1.5</c> as <c>counts-&gt;&gt;('a' * 1.5)</c>.
    /// </summary>
    protected void AssertDynJsonArithmetic()
    {
        bool[] both = { false, true };
        AssertSelectsIn(DynEnv, both, "counts.a * 1.5 > 3.5", 3);
        AssertSelectsIn(DynEnv, both, "counts.a / 0.5 < -5.5", 2);
        AssertSelectsIn(DynEnv, both, "counts.a + 0.5 == 2.5", 1);
        AssertSelectsIn(DynEnv, both, "-counts.a > 2.5", 2);
        AssertSelectsIn(DynEnv, both, "30.5 > counts.a * 10.0", 1, 2, 5);
    }

    /// <summary>
    /// A double literal that is a whole number keeps its decimal point (conformance SPEC.md,
    /// "Double literals"), large ones too, and one with an exponent is read as a number. Written
    /// <c>/ 4</c>, SQLite divides the integer 5 of row 3 by 4 and gets 1, which is not more than 1.
    /// </summary>
    protected void AssertWholeNumberDoubles()
    {
        bool[] both = { false, true };
        AssertSelectsIn(DynEnv, both, "counts.a / 4.0 > 1.0", 3);
        AssertSelectsIn(DynEnv, both, "counts.a * 10000000000.0 > 25000000000.0", 3);
        AssertSelectsIn(DynEnv, both, "counts.a * 1e17 > 2.5e17", 3);
    }

    /// <summary>A suffix that is not a literal: its wildcards are escaped (row 2's %e is not a pattern).</summary>
    protected void AssertEndsWithColumn() => AssertSelects("name.endsWith(suffix)", 1, 4);

    /// <summary>indexOf() with an offset, through the dialect's position function.</summary>
    protected void AssertIndexOfOffset() => AssertSelects("name.indexOf(\"o\", 2) == 3", 3);

    /// <summary>
    /// A start or length of SUBSTRING that is a bound parameter (a bigint), a BIGINT column, or
    /// an expression over them: PostgreSQL has SUBSTRING(text, integer) only, so these are cast
    /// to INTEGER there.
    /// </summary>
    protected void AssertSubstringIntArgs()
    {
        AssertSelects("name.lastIndexOf(\"o\", 2) == 1", 5);
        AssertSelects("name.substring(1, size(name)) == \"ob\"", 5);
        AssertSelects("name.charAt(age - 44) == \"o\"", 5);
        AssertSelects("name.indexOf(\"o\", age - 43) == 3", 3);
    }

    protected void AssertLastIndexOf() => AssertSelects("name.lastIndexOf(\"o\") == 1", 5);

    /// <summary>
    /// lastIndexOf() with an offset finds the last match that starts at or before it, searching
    /// SUBSTRING(name, 1, offset + LENGTH(sub)) behind LENGTH(name) &gt; offset; age % 7 is 3 for
    /// Carol and Bob (and alice), so Carol's o at 3 is found and Bob's offset is past his name.
    /// </summary>
    protected void AssertLastIndexOfOffset()
    {
        AssertSelects("name.lastIndexOf(\"o\", 3) == 3", 3);
        AssertSelects("name.lastIndexOf(\"ol\", 3) == 3", 3);
        AssertSelects("name.lastIndexOf(\"o\", 2) == 1", 5);
        AssertSelects("name.lastIndexOf(\"o\", age % 7) == 3", 3);
        AssertSelects("name.lastIndexOf(\"o\", size(name) - 2) == 10", 4);
        AssertUnsupported("name.lastIndexOf(\"o\", -1) == -1");
        AssertUnsupported("name.indexOf(\"o\", -1) == -1");
    }

    /// <summary>A substring() start that is an expression is subtracted whole in the length.</summary>
    protected void AssertSubstringExpressionStart()
    {
        AssertSelects("name.substring(size(name) - 2, size(name)) == \"ob\"", 5);
        AssertSelects("name.substring(age % 7, size(name)) == \"ol\"", 3);
    }

    protected void AssertLastIndexOfUnsupported() => AssertUnsupported("name.lastIndexOf(\"o\") == 1");

    /// <summary>
    /// all() over the result of filter(): on MySQL a derived table, because a subquery in the
    /// argument of JSON_TABLE does not see the row's columns.
    /// </summary>
    protected void AssertComprehensionOverFilter() =>
        AssertSelects("string_list.filter(x, x != \"bad\").all(y, y == \"a\")", 1, 2, 4, 5);

    /// <summary>
    /// Membership in, and the boolean comprehensions over, the empty list literal are the
    /// constant that is their value (conformance SPEC.md, "Empty lists").
    /// </summary>
    protected void AssertEmptyLists()
    {
        AssertSelects("name in [] || age == 17", 2);
        AssertSelects("!(name in [])", 1, 2, 3, 4, 5);
        AssertSelects("[].all(x, x == name) && age == 45", 3, 5);
        AssertSelects("[].exists_one(x, x == name) || age == 30", 1);
        AssertSelects("tags.exists(t, t in [] || t == \"dev\")", 2);
    }

    /// <summary>
    /// A JSON value in a list is NULL where the document lacks the key, and so is its negation:
    /// row 2 has no title (conformance SPEC.md, "A JSON value in a list"; MEMBER OF on MySQL).
    /// </summary>
    protected void AssertJsonValueMembership()
    {
        AssertSelects("page.title in [\"home\", \"test\"]", 1, 4);
        AssertSelects("!(page.title in [\"home\", \"about\"])", 4, 5);
        AssertSelects("!(page[\"title\"] in [\"home\"])", 3, 4, 5);
    }

    /// <summary>
    /// The length of a split is NULL for a NULL string, as CEL fails on null.split(): it was
    /// COALESCE(..., 0), which selected rows 4 and 5, whose pattern is NULL, for a size below 1
    /// (conformance suite v0.14.1, SPEC.md, "Splitting a string"). The suite has no NULL string
    /// and no split with a limit.
    /// </summary>
    protected void AssertSplitSelects()
    {
        AssertSelects("name.split(\" \").size() == 3", 4);
        AssertSelects("name.split(\" \").size() == 1", 1, 2, 3, 5);
        AssertSelects("name.split(\" \", 2).size() == 2", 4);
        AssertSelects("pattern.split(\" \").size() < 1");
        AssertSelects("pattern.split(\" \", 2).size() < 1");
    }

    protected void AssertRegexUnsupported()
    {
        AssertUnsupported("name.matches(\"(?i)^alice$\")");
        AssertUnsupported("name.matches(pattern)");
    }
}

public sealed class PostgresOperatorFormsTest : OperatorFormsTestBase, IClassFixture<PostgresFixture>
{
    public PostgresOperatorFormsTest(PostgresFixture fixture) : base(fixture,
        "CREATE TABLE form_probe (id INTEGER PRIMARY KEY, name TEXT, age BIGINT, pattern TEXT, page JSONB, doc JSONB, tags TEXT[], string_list TEXT[], suffix TEXT, counts JSONB)",
        "INSERT INTO form_probe VALUES "
            + "(1, 'Alice', 30, '^A', '{\"title\":\"home\"}', '{\"labels\":[\"x\",\"y\"]}', ARRAY['admin'], ARRAY['a'], 'ice', '{\"a\":2}'), "
            + "(2, 'alice', 17, '^b', '{}', '{\"labels\":[]}', ARRAY['dev'], ARRAY[]::TEXT[], '%e', '{\"a\":-3}'), "
            + "(3, 'Carol', 45, 'ro', '{\"title\":\"about\"}', '{\"labels\":[\"xx\",\"x y\"]}', ARRAY[]::TEXT[], ARRAY['unique'], 'ro', '{\"a\":5}'), "
            + "(4, 'run test now', 33, NULL, '{\"title\":\"test\"}', '{\"other\":[\"x\"]}', ARRAY['unique'], ARRAY[]::TEXT[], 'now', '{}'), "
            + "(5, 'Bob', 45, NULL, '{\"title\":\"Best\"}', '{\"labels\":[\"x\"]}', ARRAY[]::TEXT[], ARRAY[]::TEXT[], NULL, '{\"a\":0}')")
    { }

    [Fact] public void JsonAccess() => AssertJsonAccess();
    [Fact] public void JsonListMembership() => AssertJsonListMembership();
    [Fact] public void ListConcat() => AssertListConcat();
    [Fact] public void Regex() => AssertRegex();
    [Fact] public void Split() => AssertSplitSelects();
    [Fact] public void JsonNumbers() => AssertJsonNumbers();
    [Fact] public void DynJsonArithmetic() => AssertDynJsonArithmetic();
    [Fact] public void WholeNumberDoubles() => AssertWholeNumberDoubles();
    [Fact] public void EndsWithColumn() => AssertEndsWithColumn();
    [Fact] public void IndexOfOffset() => AssertIndexOfOffset();
    [Fact] public void ComprehensionOverFilter() => AssertComprehensionOverFilter();
    [Fact] public void LastIndexOf() => AssertLastIndexOf();
    /// <summary>CAST(x AS INTEGER) for a start or length that is not an integer literal.</summary>
    [Fact] public void SubstringIntArgs() => AssertSubstringIntArgs();
    [Fact] public void LastIndexOfOffset() => AssertLastIndexOfOffset();
    [Fact] public void SubstringExpressionStart() => AssertSubstringExpressionStart();
    [Fact] public void EmptyLists() => AssertEmptyLists();
    [Fact] public void JsonValueMembership() => AssertJsonValueMembership();
}

public sealed class MySqlOperatorFormsTest : OperatorFormsTestBase, IClassFixture<MySqlFixture>
{
    public MySqlOperatorFormsTest(MySqlFixture fixture) : base(fixture,
        "CREATE TABLE form_probe (id INTEGER PRIMARY KEY, name VARCHAR(64) COLLATE utf8mb4_0900_as_cs, age BIGINT, "
            + "pattern VARCHAR(64) COLLATE utf8mb4_0900_as_cs, page JSON, doc JSON, tags JSON, string_list JSON, suffix VARCHAR(64) COLLATE utf8mb4_0900_as_cs, counts JSON)",
        "INSERT INTO form_probe VALUES "
            + "(1, 'Alice', 30, '^A', '{\"title\":\"home\"}', '{\"labels\":[\"x\",\"y\"]}', '[\"admin\"]', '[\"a\"]', 'ice', '{\"a\":2}'), "
            + "(2, 'alice', 17, '^b', '{}', '{\"labels\":[]}', '[\"dev\"]', '[]', '%e', '{\"a\":-3}'), "
            + "(3, 'Carol', 45, 'ro', '{\"title\":\"about\"}', '{\"labels\":[\"xx\",\"x y\"]}', '[]', '[\"unique\"]', 'ro', '{\"a\":5}'), "
            + "(4, 'run test now', 33, NULL, '{\"title\":\"test\"}', '{\"other\":[\"x\"]}', '[\"unique\"]', '[]', 'now', '{}'), "
            + "(5, 'Bob', 45, NULL, '{\"title\":\"Best\"}', '{\"labels\":[\"x\"]}', '[]', '[]', NULL, '{\"a\":0}')")
    { }

    [Fact] public void JsonAccess() => AssertJsonAccess();
    [Fact] public void JsonListMembership() => AssertJsonListMembership();
    /// <summary>JSON_MERGE_PRESERVE; || is a logical OR on MySQL.</summary>
    [Fact] public void ListConcat() => AssertListConcat();
    /// <summary>REGEXP_LIKE(x, p, 'i') for (?i): REGEXP alone follows the case-sensitive collation.</summary>
    [Fact] public void Regex() => AssertRegex();
    [Fact] public void JsonNumbers() => AssertJsonNumbers();
    [Fact] public void DynJsonArithmetic() => AssertDynJsonArithmetic();
    [Fact] public void WholeNumberDoubles() => AssertWholeNumberDoubles();
    [Fact] public void EndsWithColumn() => AssertEndsWithColumn();
    [Fact] public void IndexOfOffset() => AssertIndexOfOffset();
    [Fact] public void ComprehensionOverFilter() => AssertComprehensionOverFilter();
    [Fact] public void LastIndexOf() => AssertLastIndexOf();
    [Fact] public void LastIndexOfOffset() => AssertLastIndexOfOffset();
    [Fact] public void SubstringExpressionStart() => AssertSubstringExpressionStart();
    [Fact] public void EmptyLists() => AssertEmptyLists();
    [Fact] public void JsonValueMembership() => AssertJsonValueMembership();
}

public sealed class SqliteOperatorFormsTest : OperatorFormsTestBase, IClassFixture<SqliteFixture>
{
    public SqliteOperatorFormsTest(SqliteFixture fixture) : base(fixture,
        "CREATE TABLE form_probe (id INTEGER PRIMARY KEY, name TEXT, age INTEGER, pattern TEXT, page TEXT, doc TEXT, tags TEXT, string_list TEXT, suffix TEXT, counts TEXT)",
        "INSERT INTO form_probe VALUES "
            + "(1, 'Alice', 30, '^A', '{\"title\":\"home\"}', '{\"labels\":[\"x\",\"y\"]}', '[\"admin\"]', '[\"a\"]', 'ice', '{\"a\":2}'), "
            + "(2, 'alice', 17, '^b', '{}', '{\"labels\":[]}', '[\"dev\"]', '[]', '%e', '{\"a\":-3}'), "
            + "(3, 'Carol', 45, 'ro', '{\"title\":\"about\"}', '{\"labels\":[\"xx\",\"x y\"]}', '[]', '[\"unique\"]', 'ro', '{\"a\":5}'), "
            + "(4, 'run test now', 33, NULL, '{\"title\":\"test\"}', '{\"other\":[\"x\"]}', '[\"unique\"]', '[]', 'now', '{}'), "
            + "(5, 'Bob', 45, NULL, '{\"title\":\"Best\"}', '{\"labels\":[\"x\"]}', '[]', '[]', NULL, '{\"a\":0}')")
    { }

    [Fact] public void JsonAccess() => AssertJsonAccess();
    [Fact] public void JsonListMembership() => AssertJsonListMembership();
    // List concatenation is not run: SQLite has no function that joins two JSON arrays, and the
    // suite does not assert a SQLite form (operators/list_concat_literals_membership).
    [Fact] public void Regex() => AssertRegexUnsupported();
    // MySQL and SQLite refuse split() in both conversions: strings/split_size in the conformance
    // suite. The suite has no bound-parameter rows check for it, so PostgreSQL and DuckDB keep Split.
    [Fact] public void JsonNumbers() => AssertJsonNumbers();
    [Fact] public void DynJsonArithmetic() => AssertDynJsonArithmetic();
    [Fact] public void WholeNumberDoubles() => AssertWholeNumberDoubles();
    [Fact] public void EndsWithColumn() => AssertEndsWithColumn();
    [Fact] public void IndexOfOffset() => AssertIndexOfOffset();
    [Fact] public void ComprehensionOverFilter() => AssertComprehensionOverFilter();
    /// <summary>INSTR for the position; lastIndexOf() needs REVERSE, which SQLite does not have.</summary>
    [Fact] public void LastIndexOfUnsupported() => AssertLastIndexOfUnsupported();
    [Fact] public void SubstringExpressionStart() => AssertSubstringExpressionStart();
    [Fact] public void EmptyLists() => AssertEmptyLists();
    [Fact] public void JsonValueMembership() => AssertJsonValueMembership();
}

public sealed class DuckDbOperatorFormsTest : OperatorFormsTestBase, IClassFixture<DuckDbFixture>
{
    public DuckDbOperatorFormsTest(DuckDbFixture fixture) : base(fixture,
        "CREATE TABLE form_probe (id INTEGER PRIMARY KEY, name VARCHAR, age BIGINT, pattern VARCHAR, page JSON, doc JSON, tags VARCHAR[], string_list VARCHAR[], suffix VARCHAR, counts JSON)",
        "INSERT INTO form_probe VALUES "
            + "(1, 'Alice', 30, '^A', '{\"title\":\"home\"}', '{\"labels\":[\"x\",\"y\"]}', ['admin'], ['a'], 'ice', '{\"a\":2}'), "
            + "(2, 'alice', 17, '^b', '{}', '{\"labels\":[]}', ['dev'], [], '%e', '{\"a\":-3}'), "
            + "(3, 'Carol', 45, 'ro', '{\"title\":\"about\"}', '{\"labels\":[\"xx\",\"x y\"]}', [], ['unique'], 'ro', '{\"a\":5}'), "
            + "(4, 'run test now', 33, NULL, '{\"title\":\"test\"}', '{\"other\":[\"x\"]}', ['unique'], [], 'now', '{}'), "
            + "(5, 'Bob', 45, NULL, '{\"title\":\"Best\"}', '{\"labels\":[\"x\"]}', [], [], NULL, '{\"a\":0}')")
    { }

    /// <summary>The access is parenthesised wherever something can stand to its left.</summary>
    [Fact] public void JsonAccess() => AssertJsonAccess();
    /// <summary>json_extract_string(value, '$'): the value column of json_each is JSON.</summary>
    [Fact] public void JsonListMembership() => AssertJsonListMembership();
    [Fact] public void ListConcat() => AssertListConcat();
    /// <summary>regexp_matches, which searches the string on every version, for a column pattern too.</summary>
    [Fact] public void Regex() => AssertRegex();
    [Fact] public void Split() => AssertSplitSelects();
    [Fact] public void JsonNumbers() => AssertJsonNumbers();
    [Fact] public void DynJsonArithmetic() => AssertDynJsonArithmetic();
    [Fact] public void WholeNumberDoubles() => AssertWholeNumberDoubles();
    [Fact] public void EndsWithColumn() => AssertEndsWithColumn();
    [Fact] public void IndexOfOffset() => AssertIndexOfOffset();
    [Fact] public void ComprehensionOverFilter() => AssertComprehensionOverFilter();
    [Fact] public void LastIndexOf() => AssertLastIndexOf();
    [Fact] public void LastIndexOfOffset() => AssertLastIndexOfOffset();
    [Fact] public void SubstringExpressionStart() => AssertSubstringExpressionStart();
    [Fact] public void EmptyLists() => AssertEmptyLists();
    [Fact] public void JsonValueMembership() => AssertJsonValueMembership();
}
