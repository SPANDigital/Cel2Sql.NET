using System.Linq;
using Cel;
using Cel.Checker;
using Cel.Common.Types.Pb;
using Cel2Sql.Errors;
using Google.Api.Expr.V1Alpha1;
using ProtoType = Google.Api.Expr.V1Alpha1.Type;

namespace Cel2Sql.Cel;

/// <summary>
/// A CEL compilation environment: declared variables + the standard library/macros.
/// Compiles (parses and type-checks) CEL source into a <see cref="CelAst"/>.
/// Wraps Cel.NET's <c>Env</c>.
/// </summary>
public sealed class CelEnvironment
{
    private readonly Env _env;
    private readonly IReadOnlySet<string> _variableNames;

    internal CelEnvironment(Env env, IReadOnlySet<string> variableNames)
    {
        _env = env;
        _variableNames = variableNames;
    }

    /// <summary>Starts building a new environment.</summary>
    public static CelEnvironmentBuilder NewBuilder() => new();

    /// <summary>
    /// Parses and type-checks a CEL expression, returning the checked AST.
    /// Throws <see cref="ConversionException"/> if compilation fails.
    /// </summary>
    public CelAst Compile(string celExpr)
    {
        var result = _env.Compile(celExpr);
        if (result.Ast == null || (result.Issues != null && result.Issues.HasIssues()))
        {
            throw ConversionException.Of(
                "Failed to compile CEL expression",
                "CEL compilation failed for '" + celExpr + "': " + result.Issues);
        }
        return CelAst.FromCelNet(result.Ast, _variableNames);
    }
}

/// <summary>Builder for a <see cref="CelEnvironment"/>.</summary>
public sealed class CelEnvironmentBuilder
{
    private readonly List<Decl> _decls = new();
    private readonly Dictionary<string, IReadOnlyDictionary<string, ProtoType>> _objectTypes = new(StringComparer.Ordinal);

    /// <summary>Declares a variable with the given name and type.</summary>
    public CelEnvironmentBuilder AddVariable(string name, CelVarType type)
    {
        _decls.Add(Decls.NewVar(name, type.Proto));
        return this;
    }

    /// <summary>
    /// Declares a member (receiver-style) function: <c>target.name(args...)</c>.
    /// The first element of <paramref name="argTypes"/> is the receiver type.
    /// </summary>
    public CelEnvironmentBuilder AddMemberFunction(
        string name, string overloadId, CelVarType resultType, params CelVarType[] argTypes)
    {
        var protoArgs = argTypes.Select(a => a.Proto).ToList();
        var overload = Decls.NewInstanceOverload(overloadId, protoArgs, resultType.Proto);
        _decls.Add(Decls.NewFunction(name, new[] { overload }));
        return this;
    }

    /// <summary>
    /// Declares a global (free-standing) function overload: <c>name(args...)</c>. Use it for
    /// a call the CEL standard library does not declare but the converter translates, such as
    /// the casts <c>int(bool)</c> and <c>bool(int)</c>. (The function form
    /// <c>matches(string, string)</c> is declared by <see cref="Build"/>.) An overload added to a standard function name is
    /// added beside the standard ones. The function needs no implementation: the expression
    /// is only type-checked and converted to SQL, never evaluated.
    /// </summary>
    /// <param name="name">The function name, e.g. <c>int</c>.</param>
    /// <param name="overloadId">A unique id for the overload, e.g. <c>bool_to_int</c>.</param>
    /// <param name="resultType">The result type.</param>
    /// <param name="argTypes">The argument types, in order.</param>
    public CelEnvironmentBuilder AddFunction(
        string name, string overloadId, CelVarType resultType, params CelVarType[] argTypes)
    {
        var protoArgs = argTypes.Select(a => a.Proto).ToList();
        var overload = Decls.NewOverload(overloadId, protoArgs, resultType.Proto);
        _decls.Add(Decls.NewFunction(name, new[] { overload }));
        return this;
    }

    /// <summary>
    /// Declares the SQL date and time types of <see cref="SqlTypes"/> and what uses them, as
    /// the Go library's <c>sqltypes</c> types and its <c>sql-datetime</c> test environment do
    /// (conformance capability <c>sql-date-types</c>). Variables are then declared with
    /// <see cref="SqlTypes.Date"/>, <see cref="SqlTypes.Time"/> or <see cref="SqlTypes.DateTime"/>.
    /// It declares:
    /// <list type="bullet">
    /// <item>the constants <c>YEAR</c>, <c>MONTH</c>, <c>DAY</c>, <c>HOUR</c>, <c>MINUTE</c> and
    /// <c>SECOND</c>, of type <see cref="SqlTypes.DatePart"/>;</item>
    /// <item>the functions <c>date(string)</c>, <c>date(int, int, int)</c>, <c>time(string)</c>,
    /// <c>datetime(string)</c>, <c>datetime(date, time)</c>, <c>timestamp(datetime, string)</c>
    /// (a date and time in a named zone), <c>interval(int, date_part)</c>,
    /// <c>current_date()</c> and <c>current_datetime(string)</c> (now, in a named zone);</item>
    /// <item><c>+</c> and <c>-</c> of a date, time, datetime or timestamp and an interval, and
    /// <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> and <c>&gt;=</c> between two dates, times or
    /// datetimes (CEL's <c>==</c> and <c>!=</c> already apply);</item>
    /// <item>the accessors <c>getFullYear()</c>, <c>getMonth()</c> and <c>getDayOfMonth()</c> of
    /// a date or datetime, and <c>getHours()</c>, <c>getMinutes()</c> and <c>getSeconds()</c> of
    /// a time or datetime, with the meaning they
    /// have for a CEL timestamp (<c>getMonth()</c> counts from 0).</item>
    /// </list>
    /// Call it once per builder. The functions need no implementation: the expression is only
    /// type-checked and converted to SQL, never evaluated.
    /// </summary>
    public CelEnvironmentBuilder AddSqlDateTypes()
    {
        SqlTypes.Declare(this);
        return this;
    }

    /// <summary>
    /// Declares an object type: a row of the table <paramref name="name"/>, with one field per
    /// column. A variable of this type is declared with
    /// <c>AddVariable(variable, CelVarType.Object(name))</c>, and then
    /// <c>variable.column</c> has the column's type, and a name that is not a column is
    /// rejected when the expression is compiled. The converter writes <c>variable.column</c>
    /// as the qualified column <c>variable.column</c>.
    /// <para>
    /// The CEL type says what a column holds, not how it is stored. A column held as JSON,
    /// usually declared <see cref="CelVarType.Dyn"/> (or a <see cref="CelVarType.List"/> of
    /// one), must also be described to the converter with
    /// <see cref="ConvertOptions.WithSchemas"/>, under the variable's name, so that access into
    /// it becomes the dialect's JSON operators: <c>product.metadata.brand</c> is
    /// <c>product.metadata-&gt;&gt;'brand'</c> on PostgreSQL.
    /// </para>
    /// <para>
    /// This mirrors a dev.cel <c>StructType</c> given to the compiler through a
    /// <c>CelTypeProvider</c>, as in the Java port. The type exists only for type-checking: an
    /// expression that builds a value of it is checked but never evaluated.
    /// </para>
    /// </summary>
    /// <param name="name">The type name, as passed to <see cref="CelVarType.Object"/>.</param>
    /// <param name="fields">Each field (column) name and its CEL type. A field may itself be
    /// of an object type declared on this builder.</param>
    /// <exception cref="ArgumentException">The name is blank or already declared, or a field
    /// name is blank or repeated.</exception>
    public CelEnvironmentBuilder AddObjectType(string name, IEnumerable<KeyValuePair<string, CelVarType>> fields)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(fields);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("An object type needs a name.", nameof(name));
        }
        if (_objectTypes.ContainsKey(name))
        {
            throw new ArgumentException($"Object type \"{name}\" is already declared.", nameof(name));
        }
        var declared = new Dictionary<string, ProtoType>(StringComparer.Ordinal);
        foreach ((string field, CelVarType type) in fields)
        {
            if (string.IsNullOrWhiteSpace(field))
            {
                throw new ArgumentException($"Object type \"{name}\" has a field without a name.", nameof(fields));
            }
            ArgumentNullException.ThrowIfNull(type, nameof(fields));
            if (!declared.TryAdd(field, type.Proto))
            {
                throw new ArgumentException($"Object type \"{name}\" declares field \"{field}\" twice.", nameof(fields));
            }
        }
        _objectTypes.Add(name, declared);
        return this;
    }

    /// <summary>
    /// Declares an object type from (field, type) pairs; see
    /// <see cref="AddObjectType(string, IEnumerable{KeyValuePair{string, CelVarType}})"/>.
    /// </summary>
    public CelEnvironmentBuilder AddObjectType(string name, params (string Field, CelVarType Type)[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return AddObjectType(name, fields.Select(f => new KeyValuePair<string, CelVarType>(f.Field, f.Type)));
    }

    /// <summary>
    /// Builds the environment. The standard library and macros are included by default, and
    /// the function form <c>matches(string, string)</c>, which Cel.NET's standard library lacks.
    /// </summary>
    /// <exception cref="InvalidOperationException">A variable, field or function uses an
    /// object type that is not declared with <c>AddObjectType</c>.</exception>
    public CelEnvironment Build()
    {
        // A caller that declared the function form itself (AddFunction("matches", ...)) keeps
        // its own declaration.
        bool declared = _decls.Any(d => d.Name == "matches" && d.Function != null
            && d.Function.Overloads.Any(o => !o.IsInstanceFunction && o.Params.Count == 2));
        Decl[] decls = declared ? _decls.ToArray() : _decls.Prepend(MatchesFunction).ToArray();
        IReadOnlySet<string> variables = _decls.Where(d => d.Ident != null).Select(d => d.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (_objectTypes.Count == 0)
        {
            RequireDeclared(null);
            return new(Env.NewEnv(new[] { EnvOptions.Declarations(decls) }), variables);
        }
        var provider = new ObjectTypeProvider(ProtoTypeRegistry.NewRegistry(), _objectTypes);
        RequireDeclared(provider);
        return new(Env.NewEnv(new[]
        {
            EnvOptions.CustomTypeProvider(provider),
            EnvOptions.Declarations(decls),
        }), variables);
    }

    /// <summary>
    /// The function form <c>matches(string, string) -&gt; bool</c>, which the CEL language
    /// definition gives beside the member form <c>string.matches(string)</c> and cel-go
    /// declares (overload <c>matches</c>), but Cel.NET's standard library does not. Every
    /// environment declares it (conformance capability <c>matches-function</c>).
    /// </summary>
    private static readonly Decl MatchesFunction = Decls.NewFunction("matches", new[]
    {
        Decls.NewOverload("matches",
            new List<ProtoType> { Decls.NewPrimitiveType(ProtoType.Types.PrimitiveType.String), Decls.NewPrimitiveType(ProtoType.Types.PrimitiveType.String) },
            Decls.NewPrimitiveType(ProtoType.Types.PrimitiveType.Bool)),
    });

    /// <summary>
    /// Fails when a declaration names an object type the environment cannot resolve, which
    /// the type checker would otherwise report only as an error on every expression using it.
    /// </summary>
    private void RequireDeclared(ObjectTypeProvider? provider)
    {
        // Without declared object types, a message type can only be a protobuf type the default
        // registry knows (google.protobuf.Struct and the like); that registry is made only if
        // one is named.
        global::Cel.Common.Types.Ref.ITypeProvider? registry = provider;
        void Check(ProtoType? t, string where)
        {
            if (t == null) return;
            switch (t.TypeKindCase)
            {
                case ProtoType.TypeKindOneofCase.MessageType:
                    registry ??= ProtoTypeRegistry.NewRegistry();
                    if (registry.FindType(t.MessageType) == null)
                    {
                        throw new InvalidOperationException(
                            $"{where} uses object type \"{t.MessageType}\", which is not declared with AddObjectType.");
                    }
                    break;
                case ProtoType.TypeKindOneofCase.ListType:
                    Check(t.ListType.ElemType, where);
                    break;
                case ProtoType.TypeKindOneofCase.MapType:
                    Check(t.MapType.KeyType, where);
                    Check(t.MapType.ValueType, where);
                    break;
            }
        }
        foreach (Decl d in _decls)
        {
            if (d.Ident != null)
            {
                Check(d.Ident.Type, $"Variable \"{d.Name}\"");
            }
            else if (d.Function != null)
            {
                foreach (var o in d.Function.Overloads)
                {
                    foreach (ProtoType p in o.Params)
                    {
                        Check(p, $"Function \"{d.Name}\"");
                    }
                    Check(o.ResultType, $"Function \"{d.Name}\"");
                }
            }
        }
        foreach ((string type, IReadOnlyDictionary<string, ProtoType> fields) in _objectTypes)
        {
            foreach ((string field, ProtoType t) in fields)
            {
                Check(t, $"Field \"{field}\" of object type \"{type}\"");
            }
        }
    }
}
