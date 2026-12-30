using System.Text.RegularExpressions;
using Cel2Sql.Cel;
using Cel2Sql.Dialects;
using Cel2Sql.Schema;
using SchemaType = Cel2Sql.Schema.Schema;

namespace Cel2Sql.Conformance;

/// <summary>
/// Builds the CEL environments of environments.yaml through this library's own
/// <see cref="CelEnvironment"/> builder, so that the suite exercises the API a user has.
/// </summary>
public static class ConformanceEnvironments
{
    private static readonly Regex FunctionSignature = new(
        @"^\s*(?<name>[A-Za-z_][A-Za-z0-9_.]*)\s*\((?<args>.*)\)\s*->\s*(?<result>.+?)\s*$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Builds one environment. <paramref name="stringsExtension"/> adds the declarations of
    /// the CEL strings extension, for a case that requires <c>strings-ext</c> or <c>format</c>.
    /// Throws <see cref="NotSupportedException"/> for a type this library cannot declare.
    /// </summary>
    public static CelEnvironment Build(SuiteEnvironment spec, bool stringsExtension)
    {
        CelEnvironmentBuilder builder = CelEnvironment.NewBuilder();
        // SPEC.md, "Row-typed variables": each table under schemas is an object type whose
        // fields are its columns, so that an object<name> variable can be declared.
        foreach ((string table, List<Dictionary<string, string>> columns) in spec.Schemas)
        {
            builder.AddObjectType(table, columns.Select(col =>
            {
                string column = Column(col, "name", table);
                CelVarType type = ColumnType(table, column, Column(col, "type", table));
                return new KeyValuePair<string, CelVarType>(column, Flag(col, "repeated") ? CelVarType.List(type) : type);
            }));
        }
        IReadOnlySet<string> objects = spec.Schemas.Keys.ToHashSet(StringComparer.Ordinal);
        // SPEC.md, "The sql-datetime environment": the SQL date and time types, their
        // constants, functions, operators and accessors, which the library declares as the Go
        // library's sqltypes and NewTimestampEnv do.
        if (spec.Requires.Contains("sql-date-types"))
        {
            builder.AddSqlDateTypes();
        }
        foreach ((string name, string typeName) in spec.Variables.OrderBy(v => v.Key, StringComparer.Ordinal))
        {
            builder.AddVariable(name, MapType(typeName, objects));
        }
        foreach (string signature in spec.Functions)
        {
            // SPEC.md: each listed function is declared as a global overload with that
            // signature. The call is translated, never evaluated, so it needs no implementation.
            (string name, CelVarType[] args, CelVarType result) = ParseFunction(signature, objects);
            string overloadId = "conformance_" + Regex.Replace(signature, "[^A-Za-z0-9]+", "_").Trim('_');
            builder.AddFunction(name, overloadId, result, args);
        }
        if (stringsExtension)
        {
            DeclareStringsExtension(builder);
        }
        return builder.Build();
    }

    /// <summary>
    /// The variables of an environment that are JSON columns: every <c>map&lt;K,V&gt;</c>
    /// variable and every <c>dyn</c> variable (suite v0.23.0). SPEC.md makes naming them to the
    /// port's JSON-variables option (<c>ConvertOptions.WithJsonVariables</c>) part of building
    /// the environment, because the CEL type alone does not say that a map or a <c>dyn</c> value
    /// is stored as one JSON column.
    /// </summary>
    public static string[] JsonVariables(SuiteEnvironment spec) =>
        spec.Variables
            .Where(v => v.Value.Trim().StartsWith("map<", StringComparison.Ordinal)
                || v.Value.Trim() == "dyn")
            .Select(v => v.Key)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// The environment's schemas, for <c>ConvertOptions.WithSchemas</c>, keyed by table name,
    /// which is also the name of the <c>object&lt;table&gt;</c> variable. SPEC.md, "Row-typed
    /// variables": <c>json</c> and <c>jsonb</c> are passed as they are, and a repeated column
    /// has one dimension and the <c>element_type</c> the suite gives, or none.
    /// </summary>
    public static IReadOnlyDictionary<string, SchemaType> Schemas(SuiteEnvironment spec) =>
        spec.Schemas.ToDictionary(
            t => t.Key,
            t => new SchemaType(t.Value.Select(col =>
            {
                bool repeated = Flag(col, "repeated");
                return new FieldSchema(
                    Column(col, "name", t.Key),
                    Column(col, "type", t.Key),
                    repeated,
                    repeated ? 1 : 0,
                    isJson: Flag(col, "json"),
                    isJsonb: Flag(col, "jsonb"),
                    elementType: col.GetValueOrDefault("element_type"));
            }).ToList()),
            StringComparer.Ordinal);

    /// <summary>
    /// The options a case is converted with: the dialect, and what building the environment
    /// adds (SPEC.md): its <c>map&lt;K,V&gt;</c> variables named to <c>WithJsonVariables</c>
    /// its schemas passed to <c>WithSchemas</c>, and its <c>column_aliases</c> passed to
    /// <c>WithColumnAliases</c> (suite v0.28.0). Every other option is the default.
    /// </summary>
    public static Action<ConvertOptions> Options(SuiteEnvironment spec, IDialect? dialect)
    {
        string[] json = JsonVariables(spec);
        string[] variables = spec.Variables.Keys.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        IReadOnlyDictionary<string, SchemaType> schemas = Schemas(spec);
        var aliases = new Dictionary<string, string>(spec.ColumnAliases, StringComparer.Ordinal);
        return o =>
        {
            if (dialect != null)
            {
                o.WithDialect(dialect);
            }
            o.WithJsonVariables(json);
            // SPEC.md, "JSON lists" (suite v0.24.0): every declared variable counts for the
            // PostgreSQL column name of a JSON source, whether the condition reads it or not.
            o.WithVariables(variables);
            if (schemas.Count > 0)
            {
                o.WithSchemas(schemas);
            }
            if (aliases.Count > 0)
            {
                o.WithColumnAliases(aliases);
            }
        };
    }

    /// <summary>
    /// The CEL type of a schema column, by the table of SPEC.md ("Row-typed variables"): the
    /// text family is <c>string</c> and <c>bigint</c> is <c>int</c> (suite v0.24.0). Any
    /// other column type throws, so that a suite that adds one is noticed.
    /// </summary>
    public static CelVarType ColumnType(string table, string column, string sqlType) => Normalized(sqlType) switch
    {
        "string" or "text" or "varchar" or "char" or "character" or "character varying" or "bpchar"
            or "tinytext" or "mediumtext" or "longtext" or "keyword" => CelVarType.String,
        "bigint" => CelVarType.Int,
        "double precision" => CelVarType.Double,
        "json" or "jsonb" => CelVarType.Dyn,
        _ => throw new NotSupportedException($"schema {table}, column {column}: unknown column type \"{sqlType}\""),
    };

    /// <summary>
    /// A schema type name as SPEC.md ("Addition and concatenation", suite v0.24.0) compares
    /// it: without regard to case, and without a length or other argument in parentheses
    /// (<c>varchar(255)</c>).
    /// </summary>
    private static string Normalized(string sqlType)
    {
        string t = sqlType.Trim().ToLowerInvariant();
        int paren = t.IndexOf('(');
        return (paren >= 0 ? t[..paren] : t).Trim();
    }

    private static string Column(Dictionary<string, string> col, string key, string table) =>
        col.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : throw new NotSupportedException($"schema {table}: a column has no {key}");

    private static bool Flag(Dictionary<string, string> col, string key) =>
        col.TryGetValue(key, out string? v) && bool.Parse(v);

    /// <summary>
    /// Maps a neutral type name of the suite to a <see cref="CelVarType"/>.
    /// <c>null</c> becomes <c>dyn</c>, as SPEC.md prescribes for a port that cannot declare a
    /// variable of null type. Throws <see cref="NotSupportedException"/> for anything else
    /// that <see cref="CelVarType"/> cannot express, and for a name the runner does not know.
    /// </summary>
    public static CelVarType MapType(string name) => MapType(name, new HashSet<string>());

    /// <summary>
    /// As <see cref="MapType(string)"/>, and <c>object&lt;name&gt;</c> is the object type of
    /// the table <c>name</c> when <paramref name="objects"/> holds it: a table under the
    /// environment's schemas, which <see cref="Build"/> declares.
    /// </summary>
    public static CelVarType MapType(string name, IReadOnlySet<string> objects)
    {
        string n = name.Trim();
        switch (n)
        {
            case "string": return CelVarType.String;
            case "int": return CelVarType.Int;
            case "uint": return CelVarType.Uint;
            case "double": return CelVarType.Double;
            case "bool": return CelVarType.Bool;
            case "bytes": return CelVarType.Bytes;
            case "timestamp": return CelVarType.Timestamp;
            case "duration": return CelVarType.Duration;
            case "dyn": return CelVarType.Dyn;
            case "null": return CelVarType.Dyn;
        }
        switch (n)
        {
            case "sql.date": return SqlTypes.Date;
            case "sql.time": return SqlTypes.Time;
            case "sql.datetime": return SqlTypes.DateTime;
            case "sql.interval": return SqlTypes.Interval;
            case "sql.date_part": return SqlTypes.DatePart;
        }
        if (n.EndsWith('>'))
        {
            string inner = n.Substring(0, n.Length - 1);
            if (inner.StartsWith("list<", StringComparison.Ordinal))
            {
                return CelVarType.List(MapType(inner.Substring("list<".Length), objects));
            }
            if (inner.StartsWith("map<", StringComparison.Ordinal))
            {
                string body = inner.Substring("map<".Length);
                int comma = TopLevelComma(body);
                if (comma < 0)
                {
                    throw new NotSupportedException($"unknown type \"{n}\"");
                }
                return CelVarType.Map(MapType(body.Substring(0, comma), objects), MapType(body.Substring(comma + 1), objects));
            }
            if (inner.StartsWith("object<", StringComparison.Ordinal))
            {
                string table = inner.Substring("object<".Length).Trim();
                if (!objects.Contains(table))
                {
                    throw new NotSupportedException(
                        $"type \"{n}\" names table \"{table}\", which is not under the environment's schemas");
                }
                return CelVarType.Object(table);
            }
        }
        throw new NotSupportedException($"unknown type \"{n}\"");
    }

    /// <summary>Parses <c>name(argument types) -> result type</c>, mapping every type.</summary>
    public static (string Name, CelVarType[] Args, CelVarType Result) ParseFunction(string signature) =>
        ParseFunction(signature, new HashSet<string>());

    private static (string Name, CelVarType[] Args, CelVarType Result) ParseFunction(
        string signature, IReadOnlySet<string> objects)
    {
        Match m = FunctionSignature.Match(signature);
        if (!m.Success)
        {
            throw new NotSupportedException($"function \"{signature}\" is not written as name(types) -> type");
        }
        string args = m.Groups["args"].Value.Trim();
        var argTypes = new List<CelVarType>();
        while (args.Length > 0)
        {
            int comma = TopLevelComma(args);
            argTypes.Add(MapType(comma < 0 ? args : args.Substring(0, comma), objects));
            args = comma < 0 ? "" : args.Substring(comma + 1).Trim();
        }
        return (m.Groups["name"].Value, argTypes.ToArray(), MapType(m.Groups["result"].Value, objects));
    }

    /// <summary>The index of the first comma that is not inside angle brackets, or -1.</summary>
    private static int TopLevelComma(string s)
    {
        int depth = 0;
        for (int i = 0; i < s.Length; i++)
        {
            switch (s[i])
            {
                case '<': depth++; break;
                case '>': depth--; break;
                case ',' when depth == 0: return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Declares the member functions of the CEL strings extension, as cel-go's
    /// <c>ext.Strings()</c> declares them, with <c>AddMemberFunction</c>, which is also how a
    /// user of this library makes these functions compile. Cel.NET does ship this extension
    /// (<c>Cel.Extension.StringsLib.Strings()</c>), with the same overload ids, but it is not used:
    /// it declares <c>split</c> as returning <c>dyn</c> rather than <c>list(string)</c>, which lets
    /// type errors such as <c>name.split(",")[0] + 1</c> compile and makes
    /// <c>size(name.split(" "))</c> convert to a string length. It is loaded as a whole, so
    /// <c>split</c> cannot be re-declared next to it, and it has no <c>format</c>.
    /// <c>strings.quote</c>, a namespaced global function that the converter does not translate,
    /// is left out.
    /// </summary>
    private static void DeclareStringsExtension(CelEnvironmentBuilder b)
    {
        CelVarType s = CelVarType.String, i = CelVarType.Int;
        CelVarType strings = CelVarType.List(CelVarType.String);
        b.AddMemberFunction("charAt", "string_char_at_int", s, s, i);
        b.AddMemberFunction("indexOf", "string_index_of_string", i, s, s);
        b.AddMemberFunction("indexOf", "string_index_of_string_int", i, s, s, i);
        b.AddMemberFunction("lastIndexOf", "string_last_index_of_string", i, s, s);
        b.AddMemberFunction("lastIndexOf", "string_last_index_of_string_int", i, s, s, i);
        b.AddMemberFunction("lowerAscii", "string_lower_ascii", s, s);
        b.AddMemberFunction("upperAscii", "string_upper_ascii", s, s);
        b.AddMemberFunction("replace", "string_replace_string_string", s, s, s, s);
        b.AddMemberFunction("replace", "string_replace_string_string_int", s, s, s, s, i);
        b.AddMemberFunction("split", "string_split_string", strings, s, s);
        b.AddMemberFunction("split", "string_split_string_int", strings, s, s, i);
        b.AddMemberFunction("substring", "string_substring_int", s, s, i);
        b.AddMemberFunction("substring", "string_substring_int_int", s, s, i, i);
        b.AddMemberFunction("trim", "string_trim", s, s);
        b.AddMemberFunction("reverse", "string_reverse", s, s);
        b.AddMemberFunction("join", "list_join", s, strings);
        b.AddMemberFunction("join", "list_join_string", s, strings, s);
        b.AddMemberFunction("format", "string_format_list", s, s, CelVarType.List(CelVarType.Dyn));
    }
}

/// <summary>
/// The capabilities of SPEC.md that this library has. A case that requires one it lacks is
/// skipped with the capability named; that is neither a failure nor a gap. Every entry, claimed
/// or not, has a probe that <c>ConformanceTest.CapabilityClaimIsTruthful</c> runs, so a claim
/// cannot outlive the feature and a missing claim cannot outlive its absence.
/// </summary>
public static class ConformanceCapabilities
{
    public sealed record Probe(string Capability, bool Claimed, string Evidence, Func<SuiteProbe, bool> Works);

    public static readonly IReadOnlyList<Probe> All = new[]
    {
        new Probe("regex", true,
            "matches() converts to the dialect's regex operator.",
            p => p.Converts("default", false, "name.matches(\"a+\")", "name ~ 'a+'")),
        new Probe("matches-function", true,
            "Cel.NET declares matches only as a member function, name.matches(re); every " +
            "CelEnvironment also declares the function form matches(string, string), and the " +
            "converter translates it as the member form.",
            p => p.Converts("default", false, "matches(name, \"a+\")", "name ~ 'a+'")),
        new Probe("format", true,
            "format() converts to FORMAT(); the member overload is declared with AddMemberFunction.",
            p => p.Converts("default", true, "\"%s!\".format([name]) == \"a!\"", "FORMAT(")),
        // Claimed on purpose, although Cel.NET's own strings extension is not loaded (see
        // DeclareStringsExtension for why): SPEC.md defines the capability as compiling the
        // extension's functions, and they compile once the runner declares the member overloads,
        // which is what a user of this library does too. strings.quote, which the converter does
        // not translate, is left out.
        new Probe("strings-ext", true,
            "The member functions of the strings extension compile once they are declared with " +
            "AddMemberFunction, overload sets included. Cel.NET's StringsLib is not loaded because it " +
            "declares split() as returning dyn, so the runner writes the declarations out, as a user of this library must.",
            p => p.Converts("default", true,
                "name.lowerAscii() == \"a\" && name.split(\",\").join(\"-\") == \"a\" && name.split(\",\", 2).join() == \"a\"",
                "LOWER(")),
        new Probe("native-arrays", true,
            "List variables convert to native array SQL on PostgreSQL, DuckDB, BigQuery and Spark.",
            p => p.Converts("default", false, "\"a\" in string_list && string_list[0] == \"a\"", "ANY(string_list)")),
        new Probe("json", true,
            "WithJsonVariables and WithSchemas turn field access into JSON operators.",
            p => p.ConvertsJson()),
        new Probe("object-types", true,
            "CelEnvironmentBuilder.AddObjectType declares a table row as an object type, and " +
            "CelVarType.Object types a variable with it: a column is found, and a name that is " +
            "not a column is rejected at compile time.",
            p => p.Converts("product", false, "product.price > 1.0", "product.price > 1")
                && p.Rejects("product", "product.no_such_column == 1")),
        new Probe("sql-date-types", true,
            "CelEnvironmentBuilder.AddSqlDateTypes declares the SQL date and time types of SqlTypes " +
            "(DATE, TIME, DATETIME, INTERVAL, date_part), the constants YEAR to SECOND, date(), time(), " +
            "datetime(), timestamp(datetime, zone), interval(), current_date(), current_datetime(), " +
            "+ and - with an interval, comparisons and the accessors; the converter translates them.",
            p => p.Builds("sql-datetime")
                && p.Converts("sql-datetime", false,
                    "birthday + interval(1, DAY) > date(\"2000-01-01\") && scheduled_at.getMonth() == 1",
                    "birthday + INTERVAL '1 DAY' > DATE('2000-01-01')")),
        new Probe("type-check", true,
            "Cel.NET type-checks: comparing a string with an int is rejected at compile time.",
            p => p.Rejects("default", "name == 1")),
    };

    public static readonly IReadOnlySet<string> Claimed =
        new HashSet<string>(All.Where(p => p.Claimed).Select(p => p.Capability), StringComparer.Ordinal);
}

/// <summary>What a capability probe can ask of the library.</summary>
public sealed class SuiteProbe
{
    private readonly ConformanceSuite _suite;

    public SuiteProbe(ConformanceSuite suite) => _suite = suite;

    /// <summary>The last reason a probe returned false, for the test output.</summary>
    public string? LastFailure { get; private set; }

    public bool Builds(string environment)
    {
        try
        {
            ConformanceEnvironments.Build(_suite.Environments[environment], false);
            return true;
        }
        catch (Exception e)
        {
            LastFailure = e.Message;
            return false;
        }
    }

    /// <summary>The expression compiles and its PostgreSQL output contains <paramref name="fragment"/>.</summary>
    public bool Converts(string environment, bool stringsExtension, string cel, string fragment)
    {
        try
        {
            SuiteEnvironment spec = _suite.Environments[environment];
            CelAst ast = ConformanceEnvironments.Build(spec, stringsExtension).Compile(cel);
            string sql = Cel2SqlConverter.Convert(ast, ConformanceEnvironments.Options(spec, null));
            if (sql.Contains(fragment, StringComparison.Ordinal))
            {
                return true;
            }
            LastFailure = $"{cel} converted to {sql}, which does not contain {fragment}";
            return false;
        }
        catch (Exception e)
        {
            LastFailure = Describe(e);
            return false;
        }
    }

    public bool ConvertsJson()
    {
        try
        {
            CelAst ast = CelEnvironment.NewBuilder()
                .AddVariable("page", CelVarType.Map(CelVarType.String, CelVarType.Dyn))
                .Build()
                .Compile("page.title == \"home\"");
            string sql = Cel2SqlConverter.Convert(ast, o => o.WithJsonVariables("page"));
            if (sql == "page->>'title' = 'home'")
            {
                return true;
            }
            LastFailure = "page.title converted to " + sql;
            return false;
        }
        catch (Exception e)
        {
            LastFailure = Describe(e);
            return false;
        }
    }

    /// <summary>The expression is refused by the type checker.</summary>
    public bool Rejects(string environment, string cel)
    {
        CelEnvironment env = ConformanceEnvironments.Build(_suite.Environments[environment], false);
        try
        {
            env.Compile(cel);
            LastFailure = cel + " compiled";
            return false;
        }
        catch (Exception e)
        {
            LastFailure = Describe(e);
            return true;
        }
    }

    private static string Describe(Exception e) =>
        e is Errors.ConversionException ce ? ce.InternalDetails : e.GetType().Name + ": " + e.Message;
}
