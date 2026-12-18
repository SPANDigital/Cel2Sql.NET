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
/// pattern from a column, and <c>split()</c>, which MySQL cannot do. Each check runs with inline
/// SQL and with bound parameters.
///
/// The table <c>form_probe</c> has five rows:
/// <list type="table">
/// <item>1: Alice, 30, pattern <c>^A</c>, title home, labels x and y, tags admin, list a.</item>
/// <item>2: alice, 17, pattern <c>^b</c>, no title, no labels, tags dev.</item>
/// <item>3: Carol, 45, pattern <c>ro</c>, title about, labels xx and "x y", list unique.</item>
/// <item>4: run test now, 33, no pattern, title test, no labels key, tags unique.</item>
/// <item>5: Bob, 45, no pattern, title Best, labels x.</item>
/// </list>
/// MySQL's string columns compare case-sensitively (<c>utf8mb4_0900_as_cs</c>), as the suite's
/// fixtures declare them.
/// </summary>
public abstract class OperatorFormsTestBase
{
    private static readonly CelEnvironment Env = BuildEnv();

    private static CelEnvironment BuildEnv()
    {
        CelVarType s = CelVarType.String;
        CelEnvironmentBuilder b = CelEnvironment.NewBuilder()
            .AddVariable("name", s)
            .AddVariable("age", CelVarType.Int)
            .AddVariable("pattern", s)
            .AddVariable("page", CelVarType.Map(s, s))
            .AddVariable("doc", CelVarType.Map(s, CelVarType.List(s)))
            .AddVariable("tags", CelVarType.List(s))
            .AddVariable("string_list", CelVarType.List(s));
        b.AddMemberFunction("split", "string_split_string", CelVarType.List(s), s, s);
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

    private void AssertSelects(string cel, params int[] expectedIds)
    {
        foreach (bool parameterized in new[] { false, true })
        {
            CelAst ast = Env.Compile(cel);
            var ids = new SortedSet<int>();
            string where;
            DbCommand cmd;
            if (parameterized)
            {
                ConvertResult result = Cel2SqlConverter.ConvertParameterized(ast, o => o
                    .WithDialect(_fixture.Dialect).WithJsonVariables("page", "doc"));
                where = result.Sql;
                cmd = _fixture.BuildParamCommand("SELECT id FROM form_probe WHERE " + where, result.Parameters);
            }
            else
            {
                where = Cel2SqlConverter.Convert(ast, o => o
                    .WithDialect(_fixture.Dialect).WithJsonVariables("page", "doc"));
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
        var convert = () => Cel2SqlConverter.Convert(ast, o => o.WithDialect(_fixture.Dialect));
        convert.Should().Throw<ConversionException>();
        var parameterized = () => Cel2SqlConverter.ConvertParameterized(ast, o => o.WithDialect(_fixture.Dialect));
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

    protected void AssertSplitSelects() => AssertSelects("name.split(\" \").size() == 3", 4);

    protected void AssertSplitUnsupported() => AssertUnsupported("name.split(\" \").size() == 3");

    protected void AssertRegexUnsupported()
    {
        AssertUnsupported("name.matches(\"(?i)^alice$\")");
        AssertUnsupported("name.matches(pattern)");
    }
}

public sealed class PostgresOperatorFormsTest : OperatorFormsTestBase, IClassFixture<PostgresFixture>
{
    public PostgresOperatorFormsTest(PostgresFixture fixture) : base(fixture,
        "CREATE TABLE form_probe (id INTEGER PRIMARY KEY, name TEXT, age BIGINT, pattern TEXT, page JSONB, doc JSONB, tags TEXT[], string_list TEXT[])",
        "INSERT INTO form_probe VALUES "
            + "(1, 'Alice', 30, '^A', '{\"title\":\"home\"}', '{\"labels\":[\"x\",\"y\"]}', ARRAY['admin'], ARRAY['a']), "
            + "(2, 'alice', 17, '^b', '{}', '{\"labels\":[]}', ARRAY['dev'], ARRAY[]::TEXT[]), "
            + "(3, 'Carol', 45, 'ro', '{\"title\":\"about\"}', '{\"labels\":[\"xx\",\"x y\"]}', ARRAY[]::TEXT[], ARRAY['unique']), "
            + "(4, 'run test now', 33, NULL, '{\"title\":\"test\"}', '{\"other\":[\"x\"]}', ARRAY['unique'], ARRAY[]::TEXT[]), "
            + "(5, 'Bob', 45, NULL, '{\"title\":\"Best\"}', '{\"labels\":[\"x\"]}', ARRAY[]::TEXT[], ARRAY[]::TEXT[])")
    { }

    [Fact] public void JsonAccess() => AssertJsonAccess();
    [Fact] public void JsonListMembership() => AssertJsonListMembership();
    [Fact] public void ListConcat() => AssertListConcat();
    [Fact] public void Regex() => AssertRegex();
    [Fact] public void Split() => AssertSplitSelects();
}

public sealed class MySqlOperatorFormsTest : OperatorFormsTestBase, IClassFixture<MySqlFixture>
{
    public MySqlOperatorFormsTest(MySqlFixture fixture) : base(fixture,
        "CREATE TABLE form_probe (id INTEGER PRIMARY KEY, name VARCHAR(64) COLLATE utf8mb4_0900_as_cs, age BIGINT, "
            + "pattern VARCHAR(64) COLLATE utf8mb4_0900_as_cs, page JSON, doc JSON, tags JSON, string_list JSON)",
        "INSERT INTO form_probe VALUES "
            + "(1, 'Alice', 30, '^A', '{\"title\":\"home\"}', '{\"labels\":[\"x\",\"y\"]}', '[\"admin\"]', '[\"a\"]'), "
            + "(2, 'alice', 17, '^b', '{}', '{\"labels\":[]}', '[\"dev\"]', '[]'), "
            + "(3, 'Carol', 45, 'ro', '{\"title\":\"about\"}', '{\"labels\":[\"xx\",\"x y\"]}', '[]', '[\"unique\"]'), "
            + "(4, 'run test now', 33, NULL, '{\"title\":\"test\"}', '{\"other\":[\"x\"]}', '[\"unique\"]', '[]'), "
            + "(5, 'Bob', 45, NULL, '{\"title\":\"Best\"}', '{\"labels\":[\"x\"]}', '[]', '[]')")
    { }

    [Fact] public void JsonAccess() => AssertJsonAccess();
    [Fact] public void JsonListMembership() => AssertJsonListMembership();
    /// <summary>JSON_MERGE_PRESERVE; || is a logical OR on MySQL.</summary>
    [Fact] public void ListConcat() => AssertListConcat();
    /// <summary>REGEXP_LIKE(x, p, 'i') for (?i): REGEXP alone follows the case-sensitive collation.</summary>
    [Fact] public void Regex() => AssertRegex();
    /// <summary>MySQL has no function that splits a string into an array.</summary>
    [Fact] public void Split() => AssertSplitUnsupported();
}

public sealed class SqliteOperatorFormsTest : OperatorFormsTestBase, IClassFixture<SqliteFixture>
{
    public SqliteOperatorFormsTest(SqliteFixture fixture) : base(fixture,
        "CREATE TABLE form_probe (id INTEGER PRIMARY KEY, name TEXT, age INTEGER, pattern TEXT, page TEXT, doc TEXT, tags TEXT, string_list TEXT)",
        "INSERT INTO form_probe VALUES "
            + "(1, 'Alice', 30, '^A', '{\"title\":\"home\"}', '{\"labels\":[\"x\",\"y\"]}', '[\"admin\"]', '[\"a\"]'), "
            + "(2, 'alice', 17, '^b', '{}', '{\"labels\":[]}', '[\"dev\"]', '[]'), "
            + "(3, 'Carol', 45, 'ro', '{\"title\":\"about\"}', '{\"labels\":[\"xx\",\"x y\"]}', '[]', '[\"unique\"]'), "
            + "(4, 'run test now', 33, NULL, '{\"title\":\"test\"}', '{\"other\":[\"x\"]}', '[\"unique\"]', '[]'), "
            + "(5, 'Bob', 45, NULL, '{\"title\":\"Best\"}', '{\"labels\":[\"x\"]}', '[]', '[]')")
    { }

    [Fact] public void JsonAccess() => AssertJsonAccess();
    [Fact] public void JsonListMembership() => AssertJsonListMembership();
    // List concatenation is not run: SQLite has no function that joins two JSON arrays, and the
    // suite does not assert a SQLite form (operators/list_concat_literals_membership).
    [Fact] public void Regex() => AssertRegexUnsupported();
    [Fact] public void Split() => AssertSplitUnsupported();
}

public sealed class DuckDbOperatorFormsTest : OperatorFormsTestBase, IClassFixture<DuckDbFixture>
{
    public DuckDbOperatorFormsTest(DuckDbFixture fixture) : base(fixture,
        "CREATE TABLE form_probe (id INTEGER PRIMARY KEY, name VARCHAR, age BIGINT, pattern VARCHAR, page JSON, doc JSON, tags VARCHAR[], string_list VARCHAR[])",
        "INSERT INTO form_probe VALUES "
            + "(1, 'Alice', 30, '^A', '{\"title\":\"home\"}', '{\"labels\":[\"x\",\"y\"]}', ['admin'], ['a']), "
            + "(2, 'alice', 17, '^b', '{}', '{\"labels\":[]}', ['dev'], []), "
            + "(3, 'Carol', 45, 'ro', '{\"title\":\"about\"}', '{\"labels\":[\"xx\",\"x y\"]}', [], ['unique']), "
            + "(4, 'run test now', 33, NULL, '{\"title\":\"test\"}', '{\"other\":[\"x\"]}', ['unique'], []), "
            + "(5, 'Bob', 45, NULL, '{\"title\":\"Best\"}', '{\"labels\":[\"x\"]}', [], [])")
    { }

    /// <summary>The access is parenthesised wherever something can stand to its left.</summary>
    [Fact] public void JsonAccess() => AssertJsonAccess();
    /// <summary>json_extract_string(value, '$'): the value column of json_each is JSON.</summary>
    [Fact] public void JsonListMembership() => AssertJsonListMembership();
    [Fact] public void ListConcat() => AssertListConcat();
    /// <summary>regexp_matches, which searches the string on every version, for a column pattern too.</summary>
    [Fact] public void Regex() => AssertRegex();
    [Fact] public void Split() => AssertSplitSelects();
}
