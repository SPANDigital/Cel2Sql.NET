using Cel.Checker;
using Google.Protobuf.WellKnownTypes;
using ProtoType = Google.Api.Expr.V1Alpha1.Type;

namespace Cel2Sql.Cel;

/// <summary>
/// A CEL variable type usable in declarations. Factory methods mirror the common CEL types.
/// Insulates callers from the underlying Cel.NET proto type representation.
/// </summary>
public sealed class CelVarType
{
    internal ProtoType Proto { get; }
    private CelVarType(ProtoType proto) => Proto = proto;

    public static CelVarType String { get; } = Prim(ProtoType.Types.PrimitiveType.String);
    public static CelVarType Int { get; } = Prim(ProtoType.Types.PrimitiveType.Int64);
    public static CelVarType Uint { get; } = Prim(ProtoType.Types.PrimitiveType.Uint64);
    public static CelVarType Bool { get; } = Prim(ProtoType.Types.PrimitiveType.Bool);
    public static CelVarType Double { get; } = Prim(ProtoType.Types.PrimitiveType.Double);
    public static CelVarType Bytes { get; } = Prim(ProtoType.Types.PrimitiveType.Bytes);
    public static CelVarType Timestamp { get; } = new(Decls.NewWellKnownType(ProtoType.Types.WellKnownType.Timestamp));
    public static CelVarType Duration { get; } = new(Decls.NewWellKnownType(ProtoType.Types.WellKnownType.Duration));
    public static CelVarType Dyn { get; } = new(new ProtoType { Dyn = new Empty() });

    public static CelVarType List(CelVarType elem) => new(Decls.NewListType(elem.Proto));
    public static CelVarType Map(CelVarType key, CelVarType value) => new(Decls.NewMapType(key.Proto, value.Proto));

    /// <summary>
    /// An object type: a row of the table <paramref name="name"/>, whose fields are its
    /// columns. The type and its fields are declared with
    /// <see cref="CelEnvironmentBuilder.AddObjectType(string, IEnumerable{KeyValuePair{string, CelVarType}})"/>
    /// on the same builder; <see cref="CelEnvironmentBuilder.Build"/> rejects a type that is
    /// not declared there. Equivalent to a dev.cel <c>StructType</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty or blank.</exception>
    public static CelVarType Object(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("An object type needs a name.", nameof(name));
        }
        return new(Decls.NewObjectType(name));
    }

    /// <summary>
    /// An abstract type: a type known to the type checker only by its name, with no fields and
    /// no operations but those declared for it. The SQL date and time types of
    /// <see cref="SqlTypes"/> are abstract types.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty or blank.</exception>
    public static CelVarType Abstract(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("An abstract type needs a name.", nameof(name));
        }
        return new(Decls.NewAbstractType(name, new List<ProtoType>()));
    }

    private static CelVarType Prim(ProtoType.Types.PrimitiveType p) => new(Decls.NewPrimitiveType(p));

    /// <summary>
    /// The type in cel-go's notation: <c>string</c>, <c>int</c>, <c>dyn</c>,
    /// <c>google.protobuf.Timestamp</c>, <c>list(string)</c>, <c>map(string, dyn)</c>, or the
    /// name of an object type.
    /// </summary>
    public override string ToString() => Describe(Proto);

    private static string Describe(ProtoType t) => t.TypeKindCase switch
    {
        ProtoType.TypeKindOneofCase.Primitive => t.Primitive switch
        {
            ProtoType.Types.PrimitiveType.Bool => "bool",
            ProtoType.Types.PrimitiveType.Int64 => "int",
            ProtoType.Types.PrimitiveType.Uint64 => "uint",
            ProtoType.Types.PrimitiveType.Double => "double",
            ProtoType.Types.PrimitiveType.String => "string",
            ProtoType.Types.PrimitiveType.Bytes => "bytes",
            _ => t.Primitive.ToString(),
        },
        ProtoType.TypeKindOneofCase.WellKnown => t.WellKnown switch
        {
            ProtoType.Types.WellKnownType.Timestamp => "google.protobuf.Timestamp",
            ProtoType.Types.WellKnownType.Duration => "google.protobuf.Duration",
            ProtoType.Types.WellKnownType.Any => "any",
            _ => t.WellKnown.ToString(),
        },
        ProtoType.TypeKindOneofCase.Dyn => "dyn",
        ProtoType.TypeKindOneofCase.ListType => "list(" + Describe(t.ListType.ElemType) + ")",
        ProtoType.TypeKindOneofCase.MapType => "map(" + Describe(t.MapType.KeyType) + ", " + Describe(t.MapType.ValueType) + ")",
        ProtoType.TypeKindOneofCase.MessageType => t.MessageType,
        ProtoType.TypeKindOneofCase.AbstractType => t.AbstractType.Name,
        _ => t.TypeKindCase.ToString(),
    };
}
