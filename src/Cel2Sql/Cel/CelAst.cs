using CelNet = global::Cel;
using ProtoType = Google.Api.Expr.V1Alpha1.Type;

namespace Cel2Sql.Cel;

/// <summary>
/// A checked CEL abstract syntax tree: the root expression plus per-node type information.
/// Equivalent to dev.cel's <c>CelAbstractSyntaxTree</c>.
/// </summary>
public sealed class CelAst
{
    private readonly Dictionary<long, CelTypeRef> _typeMap;

    /// <summary>The root expression node.</summary>
    public CelExprNode Expr { get; }

    /// <summary>
    /// The names of the variables the environment that compiled this tree declares, whether
    /// the expression reads them or not; empty for a tree built with
    /// <see cref="FromCelNet(CelNet.Ast)"/>. On PostgreSQL an iteration variable with the name
    /// of one of them names the column of a JSON source too (conformance SPEC.md, "JSON lists",
    /// suite v0.24.0).
    /// </summary>
    internal IReadOnlySet<string> VariableNames { get; }

    private CelAst(CelExprNode expr, Dictionary<long, CelTypeRef> typeMap, IReadOnlySet<string> variableNames)
    {
        Expr = expr;
        _typeMap = typeMap;
        VariableNames = variableNames;
    }

    /// <summary>
    /// This tree's types and variables with <paramref name="expr"/> as its root: for tests that
    /// build a tree larger than the CEL parser takes in reasonable time (a node with an id the
    /// type map lacks has no known type).
    /// </summary>
    internal CelAst WithExpr(CelExprNode expr) => new(expr, _typeMap, VariableNames);

    /// <summary>
    /// Returns the checked type of the node with the given id, or null if unknown.
    /// Equivalent to <c>ast.getType(exprId).orElse(null)</c>.
    /// </summary>
    public CelTypeRef? GetType(long exprId) =>
        _typeMap.TryGetValue(exprId, out var t) ? t : null;

    /// <summary>
    /// Builds a <see cref="CelAst"/> from a Cel.NET checked <c>Ast</c>. The AST must already be
    /// type-checked (via <c>env.Compile</c> or <c>env.Check</c>); the per-node type map is read
    /// from the proto <c>CheckedExpr</c>.
    /// </summary>
    public static CelAst FromCelNet(CelNet.Ast ast) => FromCelNet(ast, new HashSet<string>(StringComparer.Ordinal));

    /// <summary>
    /// As <see cref="FromCelNet(CelNet.Ast)"/>, with the names of the variables the compiling
    /// environment declares (<see cref="VariableNames"/>).
    /// </summary>
    internal static CelAst FromCelNet(CelNet.Ast ast, IReadOnlySet<string> variableNames)
    {
        var checkedExpr = CelNet.Cel.AstToCheckedExpr(ast);
        var typeMap = new Dictionary<long, CelTypeRef>(checkedExpr.TypeMap.Count);
        foreach (var kv in checkedExpr.TypeMap)
        {
            typeMap[kv.Key] = CelTypeRef.From(kv.Value);
        }
        return new CelAst(new CelExprNode(checkedExpr.Expr), typeMap, variableNames);
    }
}
