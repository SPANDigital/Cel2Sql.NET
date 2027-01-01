using Google.Api.Expr.V1Alpha1;
using ProtoExpr = Google.Api.Expr.V1Alpha1.Expr;
using ProtoConstant = Google.Api.Expr.V1Alpha1.Constant;
using ProtoCreateStruct = Google.Api.Expr.V1Alpha1.Expr.Types.CreateStruct;
using ProtoCreateList = Google.Api.Expr.V1Alpha1.Expr.Types.CreateList;

namespace Cel2Sql.Cel;

/// <summary>
/// A wrapper over a CEL AST expression node (proto <c>Expr</c>) that presents the same
/// accessor surface as dev.cel's <c>CelExpr</c>, so the converter is a mechanical translation.
/// </summary>
public sealed class CelExprNode
{
    private readonly ProtoExpr _expr;

    internal CelExprNode(ProtoExpr expr) => _expr = expr;

    /// <summary>
    /// The identity of the underlying node, for caches of facts about its structure: a rewrite
    /// clones the nodes it changes (keeping their ids), so a clone never shares a key.
    /// </summary>
    internal object Key => _expr;

    /// <summary>Unique node id, used for type lookups via <see cref="CelAst.GetType"/>.</summary>
    public long Id => _expr.Id;

    /// <summary>The kind of this expression.</summary>
    public CelExprKind Kind => _expr.ExprKindCase switch
    {
        ProtoExpr.ExprKindOneofCase.ConstExpr => CelExprKind.Constant,
        ProtoExpr.ExprKindOneofCase.IdentExpr => CelExprKind.Ident,
        ProtoExpr.ExprKindOneofCase.SelectExpr => CelExprKind.Select,
        ProtoExpr.ExprKindOneofCase.CallExpr => CelExprKind.Call,
        ProtoExpr.ExprKindOneofCase.ListExpr => CelExprKind.List,
        ProtoExpr.ExprKindOneofCase.ComprehensionExpr => CelExprKind.Comprehension,
        ProtoExpr.ExprKindOneofCase.StructExpr =>
            string.IsNullOrEmpty(_expr.StructExpr.MessageName) ? CelExprKind.Map : CelExprKind.Struct,
        _ => CelExprKind.Unspecified,
    };

    public CelCallNode Call() => new(_expr.CallExpr);
    public CelConstantNode Constant() => new(_expr.ConstExpr);
    public CelIdentNode Ident() => new(_expr.IdentExpr);
    public CelSelectNode Select() => new(_expr.SelectExpr);
    public CelListNode List() => new(_expr.ListExpr);
    public CelStructNode Struct() => new(_expr.StructExpr);
    public CelMapNode Map() => new(_expr.StructExpr);
    public CelComprehensionNode Comprehension() => new(_expr.ComprehensionExpr);

    /// <summary>
    /// A copy of this call with another function name and the same id, so that its checked
    /// type and its operands' are unchanged: the comparison with the inverse operator.
    /// </summary>
    internal CelExprNode WithFunction(string function)
    {
        ProtoExpr copy = _expr.Clone();
        copy.CallExpr.Function = function;
        return new CelExprNode(copy);
    }

    /// <summary>
    /// A copy of this expression with every identifier <paramref name="name"/> replaced by
    /// <paramref name="replacement"/>. Each node keeps its id, so its checked type is unchanged.
    /// Identifiers, selections, calls, list literals and constants are rewritten; any other
    /// node (a comprehension, a map or struct literal) that uses the name fails with
    /// "Unsupported dialect feature".
    /// </summary>
    internal CelExprNode SubstituteIdent(string name, CelExprNode replacement) =>
        new(Substitute(_expr, name, replacement._expr));

    private static ProtoExpr Substitute(ProtoExpr expr, string name, ProtoExpr replacement)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expr.ExprKindCase)
        {
            case ProtoExpr.ExprKindOneofCase.IdentExpr:
                return expr.IdentExpr.Name == name ? replacement : expr;
            case ProtoExpr.ExprKindOneofCase.SelectExpr:
            {
                ProtoExpr copy = expr.Clone();
                copy.SelectExpr.Operand = Substitute(expr.SelectExpr.Operand, name, replacement);
                return copy;
            }
            case ProtoExpr.ExprKindOneofCase.CallExpr:
            {
                ProtoExpr copy = expr.Clone();
                if (expr.CallExpr.Target != null)
                {
                    copy.CallExpr.Target = Substitute(expr.CallExpr.Target, name, replacement);
                }
                copy.CallExpr.Args.Clear();
                foreach (ProtoExpr arg in expr.CallExpr.Args)
                {
                    copy.CallExpr.Args.Add(Substitute(arg, name, replacement));
                }
                return copy;
            }
            case ProtoExpr.ExprKindOneofCase.ListExpr:
            {
                ProtoExpr copy = expr.Clone();
                copy.ListExpr.Elements.Clear();
                foreach (ProtoExpr element in expr.ListExpr.Elements)
                {
                    copy.ListExpr.Elements.Add(Substitute(element, name, replacement));
                }
                return copy;
            }
            case ProtoExpr.ExprKindOneofCase.ConstExpr:
                return expr;
            default:
                if (Mentions(expr, name))
                {
                    throw Errors.ConversionException.Of(Errors.ErrorMessages.UnsupportedDialectFeature,
                        "exists() over a list literal whose predicate uses the element in a " + expr.ExprKindCase);
                }
                return expr;
        }
    }

    /// <summary>
    /// This expression with each node for which <paramref name="valueOf"/> gives a value
    /// replaced by that boolean literal, which keeps the node's id, so its checked type
    /// (<c>bool</c>) is unchanged. A replaced node's operands are not visited. Where no node is
    /// replaced, this node itself is returned; otherwise a copy, and this one is unchanged.
    /// </summary>
    internal CelExprNode ReplaceWithBoolLiterals(Func<CelExprNode, bool?> valueOf)
    {
        if (!AnyReplaced(_expr, valueOf))
        {
            return this;
        }
        return new CelExprNode(Replace(_expr.Clone(), valueOf));
    }

    private static bool AnyReplaced(ProtoExpr expr, Func<CelExprNode, bool?> valueOf) =>
        expr != null && (valueOf(new CelExprNode(expr)) != null || Children(expr).Any(c => AnyReplaced(c, valueOf)));

    /// <summary>Replaces in place, in a copy that belongs to the caller.</summary>
    private static ProtoExpr Replace(ProtoExpr expr, Func<CelExprNode, bool?> valueOf)
    {
        if (expr == null)
        {
            return expr!;
        }
        if (valueOf(new CelExprNode(expr)) is bool value)
        {
            return new ProtoExpr { Id = expr.Id, ConstExpr = new ProtoConstant { BoolValue = value } };
        }
        RewriteChildren(expr, child => Replace(child, valueOf));
        return expr;
    }

    /// <summary>
    /// This expression with each node for which <paramref name="isEmptyList"/> is true replaced
    /// by the empty list literal, which keeps the node's id. The operands of a node are replaced
    /// before the node is tested, so a node whose operand became <c>[]</c> is tested with it.
    /// Where no node is replaced, this node itself is returned; otherwise a copy, and this one
    /// is unchanged.
    /// </summary>
    internal CelExprNode ReplaceWithEmptyLists(Func<CelExprNode, bool> isEmptyList)
    {
        if (!AnyEmptyList(_expr, isEmptyList))
        {
            return this;
        }
        return new CelExprNode(ReplaceLists(_expr.Clone(), isEmptyList));
    }

    // A node can only become [] when an operand of it is [] already: a literal [] is a leaf, so
    // the first node replaced has one among its operands, which this finds.
    private static bool AnyEmptyList(ProtoExpr expr, Func<CelExprNode, bool> isEmptyList) =>
        expr != null && (isEmptyList(new CelExprNode(expr)) || Children(expr).Any(c => AnyEmptyList(c, isEmptyList)));

    /// <summary>Replaces in place, operands first, in a copy that belongs to the caller.</summary>
    private static ProtoExpr ReplaceLists(ProtoExpr expr, Func<CelExprNode, bool> isEmptyList)
    {
        if (expr == null)
        {
            return expr!;
        }
        RewriteChildren(expr, child => ReplaceLists(child, isEmptyList));
        if (isEmptyList(new CelExprNode(expr)))
        {
            return new ProtoExpr { Id = expr.Id, ListExpr = new ProtoCreateList() };
        }
        return expr;
    }

    /// <summary>
    /// This expression with each node for which <paramref name="keptOperand"/> gives an index
    /// replaced by that operand of it (a call argument), which keeps its own id. The operands of
    /// a node are replaced before the node is tested. Where no node is replaced, this node itself
    /// is returned; otherwise a copy, and this one is unchanged.
    /// </summary>
    internal CelExprNode ReplaceWithOperand(Func<CelExprNode, int?> keptOperand)
    {
        if (!AnyKept(_expr, keptOperand))
        {
            return this;
        }
        return new CelExprNode(ReplaceByOperand(_expr.Clone(), keptOperand));
    }

    // As for AnyEmptyList: the first node replaced is found before any operand changes, since a
    // replaced node's test depends only on an operand that is a leaf ([]) or is replaced itself.
    private static bool AnyKept(ProtoExpr expr, Func<CelExprNode, int?> keptOperand) =>
        expr != null && (keptOperand(new CelExprNode(expr)) != null || Children(expr).Any(c => AnyKept(c, keptOperand)));

    private static ProtoExpr ReplaceByOperand(ProtoExpr expr, Func<CelExprNode, int?> keptOperand)
    {
        if (expr == null)
        {
            return expr!;
        }
        RewriteChildren(expr, child => ReplaceByOperand(child, keptOperand));
        if (expr.ExprKindCase == ProtoExpr.ExprKindOneofCase.CallExpr && keptOperand(new CelExprNode(expr)) is int i)
        {
            return expr.CallExpr.Args[i];
        }
        return expr;
    }

    /// <summary>
    /// This expression with each index by a string literal for which
    /// <paramref name="isKeyIndex"/> is true (<c>doc["a"]</c>) replaced by the field of that
    /// name (<c>doc.a</c>), which keeps the index's id, so its checked type is unchanged. The
    /// operands of a node are replaced before the node is tested, so the test sees a chain
    /// below it already in its field form. Where no index by a string literal exists, this
    /// node itself is returned; otherwise a copy, and this one is unchanged.
    /// </summary>
    internal CelExprNode ReplaceKeyIndexesWithFields(Func<CelExprNode, bool> isKeyIndex, Action<CelExprNode>? onOtherIndex = null)
    {
        if (!AnyStringIndex(_expr))
        {
            return this;
        }
        return new CelExprNode(ReplaceKeyIndexes(_expr.Clone(), isKeyIndex, onOtherIndex));
    }

    private static bool IsStringIndex(ProtoExpr expr) =>
        expr.ExprKindCase == ProtoExpr.ExprKindOneofCase.CallExpr
        && expr.CallExpr.Function == "_[_]" && expr.CallExpr.Target == null && expr.CallExpr.Args.Count == 2
        && expr.CallExpr.Args[1].ExprKindCase == ProtoExpr.ExprKindOneofCase.ConstExpr
        && expr.CallExpr.Args[1].ConstExpr.ConstantKindCase == ProtoConstant.ConstantKindOneofCase.StringValue;

    private static bool AnyStringIndex(ProtoExpr expr)
    {
        // Iterative, so a chain of thousands of steps is scanned without deep recursion.
        var stack = new Stack<ProtoExpr>();
        stack.Push(expr);
        while (stack.Count != 0)
        {
            ProtoExpr e = stack.Pop();
            if (e == null) continue;
            if (IsStringIndex(e)) return true;
            foreach (ProtoExpr c in Children(e)) stack.Push(c);
        }
        return false;
    }

    /// <summary>Replaces in place, operands first, in a copy that belongs to the caller.</summary>
    private static ProtoExpr ReplaceKeyIndexes(ProtoExpr expr, Func<CelExprNode, bool> isKeyIndex, Action<CelExprNode>? onOtherIndex)
    {
        if (expr == null)
        {
            return expr!;
        }
        RewriteChildren(expr, child => ReplaceKeyIndexes(child, isKeyIndex, onOtherIndex));
        if (onOtherIndex != null && !IsStringIndex(expr) && expr.ExprKindCase == ProtoExpr.ExprKindOneofCase.CallExpr
            && expr.CallExpr.Function == "_[_]" && expr.CallExpr.Target == null && expr.CallExpr.Args.Count == 2)
        {
            onOtherIndex(new CelExprNode(expr));
        }
        if (IsStringIndex(expr) && isKeyIndex(new CelExprNode(expr)))
        {
            return new ProtoExpr
            {
                Id = expr.Id,
                SelectExpr = new ProtoExpr.Types.Select
                {
                    Operand = expr.CallExpr.Args[0],
                    Field = expr.CallExpr.Args[1].ConstExpr.StringValue,
                },
            };
        }
        return expr;
    }

    /// <summary>Replaces each direct operand of <paramref name="expr"/>, in place, by <paramref name="rewrite"/> of it.</summary>
    /// <summary>
    /// A copy of this expression in which each comprehension whose id
    /// <paramref name="iterVars"/> names has that iteration variable, and each identifier whose
    /// id <paramref name="idents"/> names has that name. Every node keeps its id, so its checked
    /// type is unchanged. Where both are empty this node itself is returned.
    /// </summary>
    internal CelExprNode WithRenamedVariables(IReadOnlyDictionary<long, string> iterVars, IReadOnlyDictionary<long, string> idents)
    {
        if (iterVars.Count == 0 && idents.Count == 0)
        {
            return this;
        }
        return new CelExprNode(Rename(_expr.Clone(), iterVars, idents));
    }

    /// <summary>Renames in place, in a copy that belongs to the caller.</summary>
    private static ProtoExpr Rename(ProtoExpr expr, IReadOnlyDictionary<long, string> iterVars, IReadOnlyDictionary<long, string> idents)
    {
        if (expr == null)
        {
            return expr!;
        }
        if (expr.ExprKindCase == ProtoExpr.ExprKindOneofCase.IdentExpr && idents.TryGetValue(expr.Id, out string? name))
        {
            expr.IdentExpr.Name = name;
        }
        else if (expr.ExprKindCase == ProtoExpr.ExprKindOneofCase.ComprehensionExpr
            && iterVars.TryGetValue(expr.Id, out string? iterVar))
        {
            expr.ComprehensionExpr.IterVar = iterVar;
        }
        RewriteChildren(expr, child => Rename(child, iterVars, idents));
        return expr;
    }

    private static void RewriteChildren(ProtoExpr expr, Func<ProtoExpr, ProtoExpr> rewrite)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expr.ExprKindCase)
        {
            case ProtoExpr.ExprKindOneofCase.SelectExpr:
                expr.SelectExpr.Operand = rewrite(expr.SelectExpr.Operand);
                break;
            case ProtoExpr.ExprKindOneofCase.CallExpr:
                if (expr.CallExpr.Target != null)
                {
                    expr.CallExpr.Target = rewrite(expr.CallExpr.Target);
                }
                for (int i = 0; i < expr.CallExpr.Args.Count; i++)
                {
                    expr.CallExpr.Args[i] = rewrite(expr.CallExpr.Args[i]);
                }
                break;
            case ProtoExpr.ExprKindOneofCase.ListExpr:
                for (int i = 0; i < expr.ListExpr.Elements.Count; i++)
                {
                    expr.ListExpr.Elements[i] = rewrite(expr.ListExpr.Elements[i]);
                }
                break;
            case ProtoExpr.ExprKindOneofCase.StructExpr:
                foreach (ProtoCreateStruct.Types.Entry entry in expr.StructExpr.Entries)
                {
                    if (entry.MapKey != null)
                    {
                        entry.MapKey = rewrite(entry.MapKey);
                    }
                    entry.Value = rewrite(entry.Value);
                }
                break;
            case ProtoExpr.ExprKindOneofCase.ComprehensionExpr:
            {
                var c = expr.ComprehensionExpr;
                c.IterRange = rewrite(c.IterRange);
                c.AccuInit = rewrite(c.AccuInit);
                c.LoopCondition = rewrite(c.LoopCondition);
                c.LoopStep = rewrite(c.LoopStep);
                c.Result = rewrite(c.Result);
                break;
            }
        }
    }

    /// <summary>The direct operands of <paramref name="expr"/>.</summary>
    private static IEnumerable<ProtoExpr> Children(ProtoExpr expr)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expr.ExprKindCase)
        {
            case ProtoExpr.ExprKindOneofCase.SelectExpr:
                yield return expr.SelectExpr.Operand;
                break;
            case ProtoExpr.ExprKindOneofCase.CallExpr:
                if (expr.CallExpr.Target != null) yield return expr.CallExpr.Target;
                foreach (ProtoExpr arg in expr.CallExpr.Args) yield return arg;
                break;
            case ProtoExpr.ExprKindOneofCase.ListExpr:
                foreach (ProtoExpr element in expr.ListExpr.Elements) yield return element;
                break;
            case ProtoExpr.ExprKindOneofCase.StructExpr:
                foreach (ProtoCreateStruct.Types.Entry entry in expr.StructExpr.Entries)
                {
                    if (entry.MapKey != null) yield return entry.MapKey;
                    yield return entry.Value;
                }
                break;
            case ProtoExpr.ExprKindOneofCase.ComprehensionExpr:
                yield return expr.ComprehensionExpr.IterRange;
                yield return expr.ComprehensionExpr.AccuInit;
                yield return expr.ComprehensionExpr.LoopCondition;
                yield return expr.ComprehensionExpr.LoopStep;
                yield return expr.ComprehensionExpr.Result;
                break;
        }
    }

    /// <summary>Whether the identifier <paramref name="name"/> appears anywhere in <paramref name="expr"/>.</summary>
    private static bool Mentions(ProtoExpr expr, string name) => expr.ExprKindCase switch
    {
        ProtoExpr.ExprKindOneofCase.IdentExpr => expr.IdentExpr.Name == name,
        ProtoExpr.ExprKindOneofCase.SelectExpr => Mentions(expr.SelectExpr.Operand, name),
        ProtoExpr.ExprKindOneofCase.CallExpr => (expr.CallExpr.Target != null && Mentions(expr.CallExpr.Target, name))
            || expr.CallExpr.Args.Any(a => Mentions(a, name)),
        ProtoExpr.ExprKindOneofCase.ListExpr => expr.ListExpr.Elements.Any(e => Mentions(e, name)),
        ProtoExpr.ExprKindOneofCase.StructExpr => expr.StructExpr.Entries.Any(e =>
            (e.MapKey != null && Mentions(e.MapKey, name)) || Mentions(e.Value, name)),
        ProtoExpr.ExprKindOneofCase.ComprehensionExpr => true,
        _ => false,
    };

    internal static IReadOnlyList<CelExprNode> WrapAll(IEnumerable<ProtoExpr> exprs)
    {
        var list = new List<CelExprNode>();
        foreach (var e in exprs) list.Add(new CelExprNode(e));
        return list;
    }
}

/// <summary>A function call or operator (mirrors CelExpr.CelCall).</summary>
public sealed class CelCallNode
{
    private readonly ProtoExpr.Types.Call _call;
    internal CelCallNode(ProtoExpr.Types.Call call) => _call = call;

    /// <summary>The operator/function name (e.g. "_+_", "contains", "@in").</summary>
    public string Function => _call.Function;

    /// <summary>The receiver for method-style calls (null for global calls).</summary>
    public CelExprNode? Target => _call.Target != null ? new CelExprNode(_call.Target) : null;

    /// <summary>The call arguments.</summary>
    public IReadOnlyList<CelExprNode> Args => CelExprNode.WrapAll(_call.Args);
}

/// <summary>A literal constant (mirrors CelConstant).</summary>
public sealed class CelConstantNode
{
    private readonly ProtoConstant _c;
    internal CelConstantNode(ProtoConstant c) => _c = c;

    public CelConstantKind Kind => _c.ConstantKindCase switch
    {
        ProtoConstant.ConstantKindOneofCase.NullValue => CelConstantKind.NullValue,
        ProtoConstant.ConstantKindOneofCase.BoolValue => CelConstantKind.BooleanValue,
        ProtoConstant.ConstantKindOneofCase.Int64Value => CelConstantKind.Int64Value,
        ProtoConstant.ConstantKindOneofCase.Uint64Value => CelConstantKind.Uint64Value,
        ProtoConstant.ConstantKindOneofCase.DoubleValue => CelConstantKind.DoubleValue,
        ProtoConstant.ConstantKindOneofCase.StringValue => CelConstantKind.StringValue,
        ProtoConstant.ConstantKindOneofCase.BytesValue => CelConstantKind.BytesValue,
        ProtoConstant.ConstantKindOneofCase.DurationValue => CelConstantKind.DurationValue,
        ProtoConstant.ConstantKindOneofCase.TimestampValue => CelConstantKind.TimestampValue,
        _ => CelConstantKind.NullValue,
    };

    public bool BooleanValue => _c.BoolValue;
    public long Int64Value => _c.Int64Value;
    public ulong Uint64Value => _c.Uint64Value;
    public double DoubleValue => _c.DoubleValue;
    public string StringValue => _c.StringValue;
    public byte[] BytesValue => _c.BytesValue.ToByteArray();
}

/// <summary>An identifier reference (mirrors CelExpr.Ident).</summary>
public sealed class CelIdentNode
{
    private readonly ProtoExpr.Types.Ident _ident;
    internal CelIdentNode(ProtoExpr.Types.Ident ident) => _ident = ident;
    public string Name => _ident.Name;
}

/// <summary>A field selection (mirrors CelExpr.CelSelect).</summary>
public sealed class CelSelectNode
{
    private readonly ProtoExpr.Types.Select _select;
    internal CelSelectNode(ProtoExpr.Types.Select select) => _select = select;
    public CelExprNode Operand => new(_select.Operand);
    public string Field => _select.Field;
    public bool TestOnly => _select.TestOnly;
}

/// <summary>A list literal (mirrors CelExpr.CelList).</summary>
public sealed class CelListNode
{
    private readonly ProtoExpr.Types.CreateList _list;
    internal CelListNode(ProtoExpr.Types.CreateList list) => _list = list;
    public IReadOnlyList<CelExprNode> Elements => CelExprNode.WrapAll(_list.Elements);
}

/// <summary>A struct/message literal (mirrors CelExpr.CelStruct).</summary>
public sealed class CelStructNode
{
    private readonly ProtoCreateStruct _struct;
    internal CelStructNode(ProtoCreateStruct s) => _struct = s;
    public string MessageName => _struct.MessageName;
    public IReadOnlyList<CelStructEntry> Entries
    {
        get
        {
            var list = new List<CelStructEntry>();
            foreach (var e in _struct.Entries) list.Add(new CelStructEntry(e));
            return list;
        }
    }
}

/// <summary>An entry of a struct literal.</summary>
public sealed class CelStructEntry
{
    private readonly ProtoCreateStruct.Types.Entry _entry;
    internal CelStructEntry(ProtoCreateStruct.Types.Entry entry) => _entry = entry;
    public string FieldKey => _entry.FieldKey;
    public CelExprNode Value => new(_entry.Value);
}

/// <summary>A map literal (mirrors CelExpr.CelMap).</summary>
public sealed class CelMapNode
{
    private readonly ProtoCreateStruct _struct;
    internal CelMapNode(ProtoCreateStruct s) => _struct = s;
    public IReadOnlyList<CelMapEntry> Entries
    {
        get
        {
            var list = new List<CelMapEntry>();
            foreach (var e in _struct.Entries) list.Add(new CelMapEntry(e));
            return list;
        }
    }
}

/// <summary>An entry of a map literal (key + value).</summary>
public sealed class CelMapEntry
{
    private readonly ProtoCreateStruct.Types.Entry _entry;
    internal CelMapEntry(ProtoCreateStruct.Types.Entry entry) => _entry = entry;
    public CelExprNode Key => new(_entry.MapKey);
    public CelExprNode Value => new(_entry.Value);
}

/// <summary>A comprehension (all/exists/exists_one/map/filter) (mirrors CelExpr.CelComprehension).</summary>
public sealed class CelComprehensionNode
{
    private readonly ProtoExpr.Types.Comprehension _comp;
    internal CelComprehensionNode(ProtoExpr.Types.Comprehension comp) => _comp = comp;
    public string IterVar => _comp.IterVar;
    public CelExprNode IterRange => new(_comp.IterRange);
    public string AccuVar => _comp.AccuVar;
    public CelExprNode AccuInit => new(_comp.AccuInit);
    public CelExprNode LoopCondition => new(_comp.LoopCondition);
    public CelExprNode LoopStep => new(_comp.LoopStep);
    public CelExprNode Result => new(_comp.Result);
}
