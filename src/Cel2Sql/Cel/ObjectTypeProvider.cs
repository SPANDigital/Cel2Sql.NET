using Cel.Checker;
using Cel.Common.Types.Ref;
using ProtoType = Google.Api.Expr.V1Alpha1.Type;

namespace Cel2Sql.Cel;

/// <summary>
/// A Cel.NET type provider that knows the object types declared with
/// <see cref="CelEnvironmentBuilder.AddObjectType(string, IEnumerable{KeyValuePair{string, CelVarType}})"/>
/// and passes every other name to the default protobuf registry. It is what a dev.cel
/// <c>CelTypeProvider</c> holding <c>StructType</c>s is in the Java port: the type checker asks it
/// for a type by name and for the type of a field, so <c>product.price</c> is typed from the
/// declaration and <c>product.no_such_column</c> is rejected at compile time.
/// </summary>
internal sealed class ObjectTypeProvider : ITypeProvider
{
    private readonly ITypeProvider _inner;
    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, ProtoType>> _objects;

    internal ObjectTypeProvider(
        ITypeProvider inner, IReadOnlyDictionary<string, IReadOnlyDictionary<string, ProtoType>> objects)
    {
        _inner = inner;
        _objects = objects;
    }

    public ProtoType? FindType(string typeName) =>
        _objects.ContainsKey(typeName)
            ? Decls.NewTypeType(Decls.NewObjectType(typeName))
            : _inner.FindType(typeName);

    public FieldType? FindFieldType(string messageType, string fieldName)
    {
        if (!_objects.TryGetValue(messageType, out var fields))
        {
            return _inner.FindFieldType(messageType, fieldName);
        }
        // Null tells the checker that the field does not exist ("undefined field"). The tester
        // and getter are for evaluation, which this library never does: it only type-checks.
        return fields.TryGetValue(fieldName, out ProtoType? type)
            ? new FieldType(type, _ => throw NotEvaluated(), _ => throw NotEvaluated())
            : null;
    }

    public IVal? FindIdent(string identName) => _inner.FindIdent(identName);

    public IVal EnumValue(string enumName) => _inner.EnumValue(enumName);

    public IVal NewValue(string typeName, IDictionary<string, IVal> fields) =>
        _objects.ContainsKey(typeName) ? throw NotEvaluated() : _inner.NewValue(typeName, fields);

    private static NotSupportedException NotEvaluated() =>
        new("A declared object type is for type-checking only: Cel2Sql translates expressions, it does not evaluate them.");
}
