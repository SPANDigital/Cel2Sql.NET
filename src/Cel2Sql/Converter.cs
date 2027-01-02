using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cel2Sql.Cel;
using Cel2Sql.Dialects;
using Cel2Sql.Errors;
using Cel2Sql.Schema;
using Microsoft.Extensions.Logging;

namespace Cel2Sql;

/// <summary>
/// Core AST visitor that converts a checked CEL expression into a SQL WHERE clause.
/// This is the main workhorse of the cel2sql conversion process.
///
/// <para>Ported from Go's <c>cel2sql.converter</c> struct in <c>cel2sql.go</c> via the
/// Java cel2sql4j port.</para>
/// </summary>
internal sealed class Converter
{
    // ========================================================================
    // CEL Operator Constants (from Go's cel-go operators package)
    // ========================================================================

    internal const string CONDITIONAL = "_?_:_";
    internal const string LOGICAL_AND = "_&&_";
    internal const string LOGICAL_OR = "_||_";
    internal const string LOGICAL_NOT = "!_";
    internal const string NEGATE = "-_";
    internal const string EQUALS = "_==_";
    internal const string NOT_EQUALS = "_!=_";
    internal const string LESS = "_<_";
    internal const string LESS_EQUALS = "_<=_";
    internal const string GREATER = "_>_";
    internal const string GREATER_EQUALS = "_>=_";
    internal const string ADD = "_+_";
    internal const string SUBTRACT = "_-_";
    internal const string MULTIPLY = "_*_";
    internal const string DIVIDE = "_/_";
    internal const string MODULO = "_%_";
    internal const string INDEX = "_[_]";
    internal const string IN = "@in";
    internal const string OLD_IN = "_in_";
    internal const string NOT_STRICTLY_FALSE = "@not_strictly_false";

    // ========================================================================
    // CEL Overload Constants (from Go's cel-go overloads package)
    // ========================================================================

    internal const string CONTAINS = "contains";
    internal const string STARTS_WITH = "startsWith";
    internal const string ENDS_WITH = "endsWith";
    internal const string MATCHES = "matches";
    internal const string SIZE = "size";
    internal const string TYPE_CONVERT_BOOL = "bool";
    internal const string TYPE_CONVERT_BYTES = "bytes";
    internal const string TYPE_CONVERT_DOUBLE = "double";
    internal const string TYPE_CONVERT_INT = "int";
    internal const string TYPE_CONVERT_STRING = "string";
    internal const string TYPE_CONVERT_UINT = "uint";
    internal const string TYPE_CONVERT_DURATION = "duration";
    internal const string TYPE_CONVERT_TIMESTAMP = "timestamp";
    // The functions of the SQL date and time types (SqlTypes, CelEnvironmentBuilder.AddSqlDateTypes).
    internal const string SQL_DATE = "date";
    internal const string SQL_TIME = "time";
    internal const string SQL_DATETIME = "datetime";
    internal const string SQL_CURRENT_DATE = "current_date";
    internal const string SQL_CURRENT_DATETIME = "current_datetime";
    internal const string SQL_INTERVAL = "interval";
    internal const string TIME_GET_FULL_YEAR = "getFullYear";
    internal const string TIME_GET_MONTH = "getMonth";
    internal const string TIME_GET_DATE = "getDate";
    internal const string TIME_GET_HOURS = "getHours";
    internal const string TIME_GET_MINUTES = "getMinutes";
    internal const string TIME_GET_SECONDS = "getSeconds";
    internal const string TIME_GET_MILLISECONDS = "getMilliseconds";
    internal const string TIME_GET_DAY_OF_YEAR = "getDayOfYear";
    internal const string TIME_GET_DAY_OF_MONTH = "getDayOfMonth";
    internal const string TIME_GET_DAY_OF_WEEK = "getDayOfWeek";

    // Additional string function overloads
    internal const string LOWER_ASCII = "lowerAscii";
    internal const string UPPER_ASCII = "upperAscii";
    internal const string TRIM = "trim";
    internal const string CHAR_AT = "charAt";
    internal const string INDEX_OF = "indexOf";
    internal const string LAST_INDEX_OF = "lastIndexOf";
    internal const string SUBSTRING = "substring";
    internal const string REPLACE = "replace";
    internal const string REVERSE = "reverse";
    internal const string SPLIT = "split";
    internal const string JOIN = "join";
    internal const string FORMAT = "format";

    // Format strings are bounded to keep generated SQL small. Mirrors upstream cel2sql.
    internal const int MAX_FORMAT_STRING_LENGTH = 1000;

    // ========================================================================
    // Operator Precedence Map
    // ========================================================================

    private static readonly IReadOnlyDictionary<string, int> PRECEDENCE_MAP = new Dictionary<string, int>
    {
        { CONDITIONAL, 8 },
        { LOGICAL_OR, 7 },
        { LOGICAL_AND, 6 },
        { EQUALS, 5 },
        { NOT_EQUALS, 5 },
        { LESS, 5 },
        { LESS_EQUALS, 5 },
        { GREATER, 5 },
        { GREATER_EQUALS, 5 },
        { IN, 5 },
        { OLD_IN, 5 },
        { ADD, 4 },
        { SUBTRACT, 4 },
        { MULTIPLY, 3 },
        { DIVIDE, 3 },
        { MODULO, 3 },
        { NEGATE, 2 },
        { INDEX, 1 },
    };

    // ========================================================================
    // Reverse Binary Operator Map (CEL operator -> SQL symbol)
    // ========================================================================

    private static readonly IReadOnlyDictionary<string, string> REVERSE_BINARY_OP_MAP = new Dictionary<string, string>
    {
        { ADD, "+" },
        { SUBTRACT, "-" },
        { MULTIPLY, "*" },
        { DIVIDE, "/" },
        { MODULO, "%" },
        { EQUALS, "=" },
        { NOT_EQUALS, "!=" },
        { LESS, "<" },
        { LESS_EQUALS, "<=" },
        { GREATER, ">" },
        { GREATER_EQUALS, ">=" },
    };

    // ========================================================================
    // Duration unit pattern for parsing Go-style duration strings
    // ========================================================================

    private static readonly Regex DURATION_UNIT_PATTERN = new(@"(\d+)(h|m(?!s)|s|ms|us|ns)");

    // ========================================================================
    // Maximum comprehension nesting depth
    // ========================================================================

    // Conformance SPEC.md, "Limits": at most three comprehensions nested inside each other.
    // Each level is a correlated subquery, so the limit bounds the cost of the SQL.
    private const int MAX_COMPREHENSION_DEPTH = 3;

    // ========================================================================
    // Instance Fields
    // ========================================================================

    private readonly CelAst _ast;
    // The expression converted: the AST's, with each condition that is constant by the rule
    // of conformance SPEC.md, "Empty lists", replaced by its boolean literal (FoldEmptyLists).
    private readonly CelExprNode _root;
    private readonly StringBuilder _str = new();
    private readonly IReadOnlyDictionary<string, Schema.Schema>? _schemas;
    private readonly ILogger _logger;
    private readonly IDialect _dialect;
    private readonly int _maxDepth;
    private readonly int _maxOutputLength;
    private readonly bool _parameterize;
    private readonly IReadOnlySet<string> _jsonVariables;

    /// <summary>The root identifier of a chain of fields and indexes, by node (<see cref="GetRootIdentName"/>).</summary>
    private readonly Dictionary<object, string?> _rootIdentNames = new(ReferenceEqualityComparer.Instance);

    /// <summary>What the schema says of a chain step, by node (<see cref="SchemaChainOf"/>).</summary>
    private readonly Dictionary<object, SchemaChain> _schemaChains = new(ReferenceEqualityComparer.Instance);
    private readonly IReadOnlyDictionary<string, string> _columnAliases;

    /// <summary>
    /// The type of each index by a string literal that <see cref="FieldsForKeyIndexes"/> made a
    /// field, where it differs from the checked one: the field of a <c>dyn</c> value is
    /// <c>dyn</c>, while the checker may infer the index's type from its use
    /// (<c>tree["a"]["b"] != "x"</c> types <c>tree["a"]</c> as a map and the key as a string).
    /// </summary>
    private readonly Dictionary<long, CelTypeRef> _keyFieldTypes = new();
    private readonly List<object?> _parameters = new();
    // The ids of the list concatenations that are operands of a concatenation guarded by its NULL
    // test (IDialect.ConcatenationTakesNullAsEmpty), which tests their operands already.
    private readonly HashSet<long> _guardedConcatOperands = new();
    // How many Spark failure tests F(e) have been written (ElementFailureTest), and JSON-null
    // forms that are NULL where CEL fails (the two-values form, and the form beside an operand
    // that may fail; suite v0.26.0), so that a filter() can tell whether its predicate can fail.
    private int _failureTestsWritten;
    private int _depth = 0;
    private int _comprehensionDepth = 0;
    private int _paramCount;
    // The ids of the operands of AND being written: a disjunction that a negation pushed down
    // to the leaves gives there is parenthesized (IDialect.PushesNegationDown).
    private readonly HashSet<long> _andOperands = new();
    // The ids of the operands of the comparisons of two timestamps being written, where the
    // dialect compares a value computed from each side (IDialect.ComparesTimestampOperands).
    // Visit writes such an operand through WriteTimestampComparisonOperand.
    private readonly HashSet<long> _timestampComparisonOperands = new();
    // True while an operand of integer / or %, or the argument of timestamp() of an int, is
    // written: a JSON int (or a dyn JSON value beside an int) in the arithmetic that forms it is
    // cast to the dialect's integer type (IDialect.WriteJsonInt; conformance SPEC.md, "JSON
    // numbers"). Visit clears it below anything but arithmetic and a conditional's branches.
    private bool _jsonIntCast;
    // True while an operand of / or % between ints is written (_intDivisionIsModulo says which):
    // Visit casts an accessor in the arithmetic that forms it to the integer type where its SQL
    // type is not one (CastsAccessorInIntDivision), so that / truncates. Cleared as _jsonIntCast is.
    private bool _intDivisionOperand;
    private bool _intDivisionIsModulo;

    // Parenthesising JSON accesses for dialects that need it
    // (IDialect.JsonAccessNeedsParentheses; see WriteJsonAccess).
    // The expression that begins the current group: the whole condition, or an operand
    // VisitMaybeNested has put in parentheses.
    private long _groupStartId;
    // The operand of a comparison being visited, and whether it may be written bare.
    private long _comparisonOperandId = -1;
    private bool _comparisonOperandBare;
    // Nesting of JSON access steps being written, and the steps the outermost has written.
    private int _jsonAccessDepth;
    private int _jsonAccessSteps;

    // The iteration variables of the comprehensions being written, innermost last. A
    // reference to one is written by IDialect.WriteComprehensionElement.
    private readonly List<string> _comprehensionVars = new();
    // The iteration variables whose elements are JSON values (objects inside a JSON array
    // whose fields the comprehension reads), and whether each array is jsonb.
    private readonly Dictionary<string, bool> _jsonElementVars = new(StringComparer.Ordinal);
    // The iteration variables that range over the derived table of a map() or filter()
    // (IDialect.ComprehensionOverListComprehensionNeedsDerivedTable), whose column keeps the
    // name value: the element is IDialect.WriteDerivedTableElement.
    private readonly HashSet<string> _derivedTableVars = new(StringComparer.Ordinal);

    // Whether a condition is at the top (conformance SPEC.md, "Missing keys and JSON null"):
    // nothing but AND and OR stands between it and the top of the WHERE clause, or of the WHERE
    // of a comprehension's subquery. At the top FALSE and NULL select the same rows, so a
    // condition keeps its plain form there; elsewhere it must be TRUE, FALSE and NULL exactly
    // where CEL gives true, false and an error. _nextAtTop is set just before visiting a
    // condition at the top; Visit moves it to _exprAtTop, which the visit method of that
    // condition reads before it visits anything else. _nextUnderNot and _exprUnderNot do the
    // same for the operand of a NOT that is at the top: on MySQL an any-of is bare only there
    // (VisitComprehension).
    private bool _nextAtTop;
    private bool _exprAtTop;
    private bool _nextUnderNot;
    private bool _exprUnderNot;
    // How many expressions being written, on a dialect that writes exists() as a field
    // predicate (OpenSearch), have their value taken rather than run as a query: a conditional,
    // and an operand of a comparison, of arithmetic or of membership. The plugin runs them as a
    // script, in which an exists() over a list held in a field has no value (conformance
    // SPEC.md, "Conditionals"; WriteExistsAsFieldPredicate).
    private int _searchValueDepth;
    // The element of each membership test in the empty list that FoldEmptyLists replaced by
    // false, by the id of that literal. Where the element is a JSON value, which may be
    // missing, the literal is NULL there away from the top (WriteFoldedJsonValueIn).
    private readonly Dictionary<long, CelExprNode> _foldedInElements = new();
    // The ids of the membership tests in the empty list that FoldEmptyLists leaves in place:
    // those of a field of the iteration variable of a comprehension around them, which may be
    // missing, as is known only once the variable is bound (WriteEmptyListMembership).
    private readonly HashSet<long> _unfoldedEmptyIns = new();
    // The names of the variables of the environment the expression reads (identifiers no
    // comprehension binds), found with _unfoldedEmptyIns. With the JSON variables and the
    // schemas they say which iteration variables have the name of a variable
    // (ShadowsVariable).
    private readonly HashSet<string> _freeIdents = new();
    // The variables ConvertOptions.WithVariables names (ShadowsVariable).
    private readonly IReadOnlySet<string> _declaredVariables;

    // Maximum length of a byte literal that may be inlined into SQL. Each
    // byte expands to roughly 4 characters (e.g. \xDE), so 10 000 bytes ≈ 40 KB
    // of generated SQL. Mirrors upstream cel2sql's maxByteArrayLength constant
    // (CWE-400 — uncontrolled resource consumption). The check is bypassed in
    // parameterized mode since bytes are sent directly to the JDBC driver.
    internal const int MAX_BYTE_ARRAY_LENGTH = 10_000;

    // ========================================================================
    // Constructor
    // ========================================================================

    internal Converter(CelAst ast, ConvertOptions opts, bool parameterize)
    {
        _ast = ast;
        _schemas = opts.Schemas;
        _logger = opts.Logger;
        _dialect = opts.Dialect!;
        _maxDepth = opts.MaxDepth;
        _maxOutputLength = opts.MaxOutputLength;
        _parameterize = parameterize;
        _jsonVariables = opts.JsonVariables;
        _declaredVariables = opts.Variables;
        _columnAliases = opts.ColumnAliases;
        // paramCount is incremented before use, so start one below the configured index.
        _paramCount = opts.ParamStartIndex - 1;
        FindIterVarFieldEmptyIns(ast.Expr, new List<string>());
        _root = FoldEmptyLists(RenameCaseFoldedIterVars(FieldsForKeyIndexes(ast.Expr)));
    }

    /// <summary>
    /// Replaces in <paramref name="expr"/> each index by a string literal on a JSON value
    /// (<c>tree["a"]</c>, <c>product.metadata["specs"]</c>) by the field of that name
    /// (<c>tree.a</c>), keeping its id: the two are the same key step, so a key chain in any mix
    /// of the forms (<c>tree["a"]["b"]</c>, <c>tree.a["b"]</c>, <c>tree["a"].c.d</c>) is the
    /// field chain, and is written by the field chain's code in every context (conformance
    /// SPEC.md, "JSON key chains"). Its keys are checked as the field chain's are, when the
    /// path is collected (<see cref="CollectJsonKeyPath"/>).
    /// </summary>
    /// <remarks>
    /// The JSON value is one the environment makes JSON: a JSON variable, or a JSON column of
    /// the schema or a key step below one. The element of a comprehension over a JSON array is
    /// JSON only in the comprehension's scope, which is known when it is visited, so an index on
    /// it is left to <see cref="IsJsonKeyStep"/>; so is any chain whose root identifier is the
    /// name of an iteration or accumulator variable bound where it stands, which hides the
    /// variable of the environment. The rewrite is operands first, so each index is classified
    /// with its operand's chain already in field form, once (<see cref="SchemaChainOf"/>); the
    /// caches filled meanwhile are cleared, as the nodes they name are not all in the result.
    /// </remarks>
    private CelExprNode FieldsForKeyIndexes(CelExprNode expr)
    {
        // The indexes whose chain's root identifier is bound, where they stand, by an iteration
        // or accumulator variable: one walk, each node with the names bound around it.
        var shadowed = new HashSet<long>();
        // The indexes whose chain's root is the iteration variable of a comprehension over a
        // JSON list of objects (conformance SPEC.md, "JSON key chains", "Chains on loop
        // elements"): v["k"] is v.k there, as on a column.
        var elementKeys = new HashSet<long>();
        var stack = new Stack<(CelExprNode Node, ScopeNames? Bound)>();
        stack.Push((expr, null));
        while (stack.Count != 0)
        {
            (CelExprNode e, ScopeNames? bound) = stack.Pop();
            switch (e.Kind)
            {
                case CelExprKind.Select:
                    stack.Push((e.Select().Operand, bound));
                    break;
                case CelExprKind.Call:
                {
                    CelCallNode call = e.Call();
                    if (bound != null && call.Function == INDEX && call.Args.Count == 2 && IsStringLiteral(call.Args[1])
                        && GetRootIdentName(call.Args[0]) is { } root && bound.Find(root) is { } binding)
                    {
                        (binding.JsonElement ? elementKeys : shadowed).Add(e.Id);
                    }
                    if (call.Target != null) stack.Push((call.Target, bound));
                    foreach (CelExprNode a in call.Args) stack.Push((a, bound));
                    break;
                }
                case CelExprKind.List:
                    foreach (CelExprNode a in e.List().Elements) stack.Push((a, bound));
                    break;
                case CelExprKind.Map:
                    foreach (var entry in e.Map().Entries) { stack.Push((entry.Key, bound)); stack.Push((entry.Value, bound)); }
                    break;
                case CelExprKind.Struct:
                    foreach (var entry in e.Struct().Entries) stack.Push((entry.Value, bound));
                    break;
                case CelExprKind.Comprehension:
                {
                    CelComprehensionNode c = e.Comprehension();
                    stack.Push((c.IterRange, bound));
                    stack.Push((c.AccuInit, bound));
                    // Decided only when asked (an index on the element, or a loop over a list
                    // under it), so a loop that never reads its element by index costs nothing.
                    // Past MAX_COMPREHENSION_DEPTH levels the element is never classified:
                    // the conversion fails there anyway (EnterComprehension; a level under one
                    // that FoldEmptyLists removes goes with it), and so the classification
                    // recurses through at most that many enclosing scopes and searches each
                    // loop step at most that many times, linear in the expression.
                    ScopeNames? outer = bound;
                    int loops = (bound?.Loops ?? 0) + 1;
                    Lazy<bool>? element = loops <= MAX_COMPREHENSION_DEPTH
                        ? new Lazy<bool>(() => RangesOverJsonObjects(c, outer))
                        : null;
                    var inner = new ScopeNames(c.AccuVar, null, loops,
                        new ScopeNames(c.IterVar, element, loops, bound));
                    stack.Push((c.LoopCondition, inner));
                    stack.Push((c.LoopStep, inner));
                    stack.Push((c.Result, inner));
                    break;
                }
            }
        }
        CelExprNode result = expr.ReplaceKeyIndexesWithFields(index =>
        {
            CelExprNode operand = index.Call().Args[0];
            if (!elementKeys.Contains(index.Id) && (shadowed.Contains(index.Id) || !IsJsonValueNode(operand))) return false;
            // Typed as the field would be: a field of a dyn value is dyn.
            if (IsDynThroughIndexes(operand) && GetType(index)?.Kind != CelTypeKind.Dyn)
            {
                _keyFieldTypes[index.Id] = CelTypeRef.Dyn;
            }
            return true;
        }, index =>
        {
            // A list index of a value typed dyn is dyn, as in the field form: tree["labels"][0]
            // is tree.labels[0], whatever Cel.NET inferred for the index from its use. Operands
            // first, so a run of indexes is typed in one pass.
            if (GetType(index.Call().Args[0])?.Kind == CelTypeKind.Dyn && GetType(index)?.Kind != CelTypeKind.Dyn
                && !IsStringLiteral(index.Call().Args[1]))
            {
                _keyFieldTypes[index.Id] = CelTypeRef.Dyn;
            }
        });
        _rootIdentNames.Clear();
        _schemaChains.Clear();
        return result;
    }

    /// <summary>
    /// Whether the iteration variable of <paramref name="c"/> is a JSON value, as
    /// <see cref="JsonElementsOf"/> decides when the comprehension is written: it ranges over a
    /// list held in JSON and reads a field or key of its element. The range's root is read in
    /// the scope <paramref name="bound"/>: a root bound by an enclosing comprehension is JSON
    /// only where that comprehension's element is.
    /// </summary>
    private bool RangesOverJsonObjects(CelComprehensionNode c, ScopeNames? bound)
    {
        // The range is classified first, from its own chain; only a range that can hold JSON
        // has its loop step searched, so nested loops over other ranges take no search.
        CelExprNode range = c.IterRange;
        string? root = GetRootIdentName(range);
        bool jsonRange = root != null && bound?.Find(root) is { } binding
            ? binding.JsonElement && IsChainStep(range)
            : IsJSONArrayRange(range)
                || (GetType(range)?.Kind is CelTypeKind.Dyn or CelTypeKind.List && IsChainStep(range) && IsJsonValueNode(range));
        return jsonRange && SelectsFieldOf(c.LoopStep, c.IterVar);
    }

    /// <summary>
    /// Whether <paramref name="node"/> is a <c>dyn</c> value, where a list index of a <c>dyn</c>
    /// value is <c>dyn</c> too: Cel.NET infers the type of each step from its use, so in
    /// <c>product.attributes["variants"][0]["color"] != "x"</c> it types the index <c>[0]</c> as a
    /// map. Each such index passed is typed <c>dyn</c> (<see cref="_keyFieldTypes"/>), so a run of
    /// indexes is walked once.
    /// </summary>
    private bool IsDynThroughIndexes(CelExprNode node)
    {
        List<CelExprNode>? indexes = null;
        CelExprNode cur = node;
        while (IsListIndexStep(cur) && GetType(cur)?.Kind != CelTypeKind.Dyn)
        {
            (indexes ??= new List<CelExprNode>()).Add(cur);
            cur = cur.Call().Args[0];
        }
        if (GetType(cur)?.Kind != CelTypeKind.Dyn) return false;
        if (indexes != null)
        {
            foreach (CelExprNode i in indexes) _keyFieldTypes[i.Id] = CelTypeRef.Dyn;
        }
        return true;
    }

    /// <summary>
    /// The names bound around a node, innermost first (<see cref="FieldsForKeyIndexes"/>), each
    /// with whether it is the element of a comprehension over a JSON list of objects.
    /// </summary>
    private sealed record ScopeNames(string Name, Lazy<bool>? Element, int Loops, ScopeNames? Outer)
    {
        public bool JsonElement => Element?.Value ?? false;

        public ScopeNames? Find(string name)
        {
            for (ScopeNames? s = this; s != null; s = s.Outer)
            {
                if (string.Equals(s.Name, name, StringComparison.Ordinal)) return s;
            }
            return null;
        }
    }

    // ========================================================================
    // Public API
    // ========================================================================

    /// <summary>Converts the AST to a SQL string.</summary>
    internal string Convert()
    {
        _groupStartId = _root.Id;
        _nextAtTop = true;
        VisitPredicate(_root);
        // The limit is on the SQL written (conformance SPEC.md, "Limits"): Visit checks the
        // length before it writes each node, which would let a long last term through.
        CheckOutputLength();
        return _str.ToString();
    }

    /// <summary>Returns the collected parameter values (for parameterized mode).</summary>
    internal IReadOnlyList<object?> GetParameters()
    {
        return _parameters.ToArray();
    }

    /// <summary>
    /// Replaces in <paramref name="expr"/> each membership test in the empty list literal, and
    /// each <c>all()</c>, <c>exists()</c> or <c>exists_one()</c> over it, by the boolean literal
    /// that is its value: <c>x in []</c> and <c>[].exists(...)</c> are false whatever <c>x</c> and
    /// the predicate are, <c>[].all(...)</c> is true and <c>[].exists_one(...)</c> false. The
    /// literal is then written as any boolean literal that is a condition is
    /// (<see cref="IDialect.WriteConstantCondition"/>: <c>FALSE</c>, <c>NOT FALSE</c>, and
    /// <c>1 = 0</c> on OpenSearch; conformance SPEC.md, "Empty lists").
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each comprehension folded away has its iteration variable checked first
    /// (<see cref="ValidateBoundIterVar"/>), as it would be over a list that is not empty: so
    /// <c>[].exists(user, true)</c> fails on PostgreSQL and Spark, where <c>user</c> is reserved,
    /// and whether an expression converts does not depend on whether its list is empty
    /// (conformance SPEC.md, "Empty lists", Names come first; suite v0.30.0).
    /// </para>
    /// <para>
    /// The forms of a list that is not empty fail or mislead on an empty one: PostgreSQL cannot
    /// type <c>ARRAY[]</c>, MySQL's <c>JSON_TABLE</c> over <c>JSON_ARRAY()</c> meets a string
    /// column of another collation, and OpenSearch runs <c>name IN ()</c> on its legacy engine.
    /// The AST is not changed: the replacement is a copy, made only where there is one.
    /// </para>
    /// </remarks>
    private CelExprNode FoldEmptyLists(CelExprNode expr) =>
        expr.ReplaceWithOperand(NonEmptyConcatenationOperand)
            .ReplaceWithEmptyLists(IsListComprehensionOfEmptyList)
            .ReplaceWithOperand(NonEmptyConcatenationOperand)
            .ReplaceWithBoolLiterals(EmptyListValue);

    /// <summary>
    /// For a list concatenation with an empty literal operand, the index of the other operand,
    /// which <see cref="FoldEmptyLists"/> puts in its place: <c>l + []</c> is <c>l</c> (conformance
    /// SPEC.md, "NULL lists in a concatenation"), so that membership, comprehensions, guards and
    /// size() all see <c>l</c> itself (a NULL <c>l</c> is guarded as it would be alone).
    /// </summary>
    private int? NonEmptyConcatenationOperand(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call || expr.Call().Function != ADD || expr.Call().Args.Count != 2
            || !IsListType(GetType(expr)))
        {
            return null;
        }
        if (IsEmptyList(expr.Call().Args[1]))
        {
            return 0;
        }
        return IsEmptyList(expr.Call().Args[0]) ? 1 : null;
    }

    /// <summary>
    /// Whether <paramref name="expr"/> is a <c>map()</c> or <c>filter()</c> of the empty list
    /// literal, whose value is the empty list: <see cref="FoldEmptyLists"/> replaces it by
    /// <c>[]</c> first, so that what is done with it is folded too (conformance SPEC.md, "Empty
    /// lists": <c>"a" in [].map(x, x + "!")</c> is <c>FALSE</c>).
    /// </summary>
    private bool IsListComprehensionOfEmptyList(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Comprehension || !IsEmptyList(expr.Comprehension().IterRange))
        {
            return false;
        }
        if (IdentifyComprehension(expr.Comprehension()) is not (ComprehensionKind.MAP or ComprehensionKind.FILTER))
        {
            return false;
        }
        // Names come first: the variable is checked before the comprehension is folded away.
        ValidateBoundIterVar(expr);
        return true;
    }

    /// <summary>The value of a membership test in, or a boolean comprehension over, <c>[]</c>.</summary>
    private bool? EmptyListValue(CelExprNode expr)
    {
        if (expr.Kind == CelExprKind.Call)
        {
            CelCallNode call = expr.Call();
            bool isIn = call.Function == IN || call.Function == OLD_IN;
            if (!isIn || call.Args.Count != 2 || !IsEmptyList(call.Args[1]) || _unfoldedEmptyIns.Contains(expr.Id))
            {
                return null;
            }
            // Whether the element is a JSON value is known only where it is written, inside
            // the comprehensions around it, so every element is kept.
            _foldedInElements[expr.Id] = call.Args[0];
            return false;
        }
        if (expr.Kind != CelExprKind.Comprehension)
        {
            return null;
        }
        CelComprehensionNode comp = expr.Comprehension();
        if (!IsEmptyList(comp.IterRange))
        {
            return null;
        }
        bool? value = IdentifyComprehension(comp) switch
        {
            ComprehensionKind.ALL => true,
            ComprehensionKind.EXISTS or ComprehensionKind.EXISTS_ONE => false,
            _ => null,
        };
        if (value != null)
        {
            // Names come first: the variable is checked before the comprehension is folded away.
            ValidateBoundIterVar(expr);
        }
        return value;
    }

    /// <summary>
    /// Gives a generated name to each iteration variable that equals, ignoring ASCII case and
    /// not exactly, a name referenced inside its comprehension (its loop condition, step or
    /// result, and any comprehension within them) that the comprehension does not bind: an
    /// outer iteration variable or a variable of the environment. PostgreSQL folds unquoted
    /// names, SQLite resolves table aliases and DuckDB, Spark and BigQuery column and lambda
    /// names without regard to case, so in <c>["x"].exists(Y, doc.labels.exists(y, y == Y))</c>
    /// the inner <c>y</c> would hide the outer <c>Y</c>. The name is the first of
    /// <c>y_1</c>, <c>y_2</c>, ... that equals, ignoring case, no variable of the environment
    /// (the names <see cref="ShadowsVariable"/> counts), no iteration variable of the expression
    /// and no name generated before it, in the order the comprehensions begin (conformance
    /// SPEC.md, "JSON lists", Two names that differ only in case, both read; suite v0.26.0).
    /// The rename is made in a copy of the AST, which keeps every id; where nothing is renamed
    /// <paramref name="root"/> itself is returned.
    /// </summary>
    /// <remarks>
    /// One walk: an identifier is bound by the nearest comprehension around it whose iteration
    /// or accumulator variable has its exact name, and every comprehension between that one and
    /// the identifier whose iteration variable equals the name ignoring case is renamed. Those
    /// are found on a stack of the comprehensions in scope per name folded to lower case, so the
    /// walk does no more per identifier than the nesting of comprehensions, which the depth
    /// limit bounds.
    /// </remarks>
    private CelExprNode RenameCaseFoldedIterVars(CelExprNode root)
    {
        var scopes = new List<(long Id, string IterVar)>();
        var exact = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var folded = new Dictionary<string, List<int>>(AsciiCase.IgnoreCase);
        var renamed = new HashSet<long>();
        var comprehensions = new List<(long Id, string IterVar)>();
        var bound = new Dictionary<long, List<long>>();
        var iterVarNames = new HashSet<string>(AsciiCase.IgnoreCase);

        static void Push(Dictionary<string, List<int>> d, string name, int index)
        {
            if (!d.TryGetValue(name, out List<int>? l))
            {
                d[name] = l = new List<int>();
            }
            l.Add(index);
        }

        void Walk(CelExprNode e)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (e.Kind)
            {
                case CelExprKind.Ident:
                {
                    string name = e.Ident().Name;
                    int binder = exact.TryGetValue(name, out List<int>? b) && b.Count > 0 ? b[^1] : -1;
                    if (binder >= 0 && scopes[binder].IterVar == name)
                    {
                        bound[scopes[binder].Id].Add(e.Id);
                    }
                    // Every comprehension in scope inside the binder whose iteration variable
                    // folds to this name differs from it in case only (an exact one would be
                    // the binder).
                    if (folded.TryGetValue(name, out List<int>? f))
                    {
                        for (int i = f.Count - 1; i >= 0 && f[i] > binder; i--)
                        {
                            renamed.Add(scopes[f[i]].Id);
                        }
                    }
                    // A variable of the environment is written with its column name, which
                    // WithColumnAliases may make differ from its CEL name: every comprehension in
                    // scope whose iteration variable equals that name, ignoring case or exactly,
                    // is renamed too (conformance SPEC.md, "JSON lists", Column names; suite
                    // v0.27.0).
                    if (binder < 0 && _columnAliases.TryGetValue(name, out string? column) && column != null
                        && !string.Equals(column, name, StringComparison.Ordinal)
                        && folded.TryGetValue(column, out List<int>? fc))
                    {
                        foreach (int i in fc)
                        {
                            renamed.Add(scopes[i].Id);
                        }
                    }
                    break;
                }
                case CelExprKind.Comprehension:
                {
                    CelComprehensionNode c = e.Comprehension();
                    Walk(c.IterRange);
                    Walk(c.AccuInit);
                    int index = scopes.Count;
                    scopes.Add((e.Id, c.IterVar));
                    comprehensions.Add((e.Id, c.IterVar));
                    bound[e.Id] = new List<long>();
                    iterVarNames.Add(c.IterVar);
                    Push(exact, c.IterVar, index);
                    Push(exact, c.AccuVar, index);
                    Push(folded, c.IterVar, index);
                    Walk(c.LoopCondition);
                    Walk(c.LoopStep);
                    Walk(c.Result);
                    exact[c.IterVar].RemoveAt(exact[c.IterVar].Count - 1);
                    exact[c.AccuVar].RemoveAt(exact[c.AccuVar].Count - 1);
                    folded[c.IterVar].RemoveAt(folded[c.IterVar].Count - 1);
                    scopes.RemoveAt(index);
                    break;
                }
                case CelExprKind.Select:
                    Walk(e.Select().Operand);
                    break;
                case CelExprKind.Call:
                {
                    CelCallNode call = e.Call();
                    if (call.Target != null) Walk(call.Target);
                    foreach (CelExprNode arg in call.Args) Walk(arg);
                    break;
                }
                case CelExprKind.List:
                    foreach (CelExprNode el in e.List().Elements) Walk(el);
                    break;
                case CelExprKind.Struct:
                    foreach (var en in e.Struct().Entries) Walk(en.Value);
                    break;
                case CelExprKind.Map:
                    foreach (var en in e.Map().Entries)
                    {
                        Walk(en.Key);
                        Walk(en.Value);
                    }
                    break;
            }
        }

        Walk(root);
        if (renamed.Count == 0)
        {
            return root;
        }
        var taken = new HashSet<string>(AsciiCase.IgnoreCase);
        taken.UnionWith(_freeIdents);
        taken.UnionWith(_ast.VariableNames);
        taken.UnionWith(_declaredVariables);
        taken.UnionWith(iterVarNames);
        // A column alias is the name the SQL gives a variable, so it is taken too: with
        // WithColumnAliases({ age: "AGE_1" }) the element AGE is AGE_2.
        foreach (string alias in _columnAliases.Values)
        {
            if (alias != null) taken.Add(alias);
        }
        var iterVars = new Dictionary<long, string>();
        var idents = new Dictionary<long, string>();
        // The next suffix to try per base name, compared without regard to ASCII case: a name
        // rejected once stays taken, so sibling renames of one name do not search from 1 again.
        var nextSuffix = new Dictionary<string, int>(AsciiCase.IgnoreCase);
        foreach ((long id, string iterVar) in comprehensions)
        {
            if (!renamed.Contains(id))
            {
                continue;
            }
            string name;
            int n = nextSuffix.TryGetValue(iterVar, out int next) ? next : 1;
            do
            {
                // A name longer than the dialect's limit for an identifier has its base cut to
                // leave room for the suffix (conformance SPEC.md, "JSON lists"; suite v0.27.0). A
                // CEL identifier is ASCII, so a character is a byte.
                string suffix = "_" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                int limit = _dialect.MaxGeneratedNameLength;
                string stem = limit > 0 && iterVar.Length + suffix.Length > limit
                    ? iterVar.Substring(0, Math.Max(0, limit - suffix.Length))
                    : iterVar;
                name = stem + suffix;
                n++;
            }
            while (!taken.Add(name));
            nextSuffix[iterVar] = n;
            iterVars[id] = name;
            foreach (long identId in bound[id])
            {
                idents[identId] = name;
            }
        }
        return root.WithRenamedVariables(iterVars, idents);
    }

    /// <summary>
    /// Records in <see cref="_unfoldedEmptyIns"/> each <c>x in []</c> whose <c>x</c> is a field or
    /// a key of the iteration variable of a comprehension around it (<c>i.qty in []</c> in
    /// <c>product.items.exists(i, i.qty in [])</c>), which <see cref="FoldEmptyLists"/> does not
    /// fold: such a field may be missing, where the membership is NULL away from the top, and
    /// whether the element is a JSON value is known only once the variable is bound
    /// (conformance SPEC.md, "Empty lists"). <paramref name="iterVars"/> holds the variables in
    /// scope.
    /// </summary>
    private void FindIterVarFieldEmptyIns(CelExprNode expr, List<string> iterVars)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expr.Kind)
        {
            case CelExprKind.Call:
            {
                CelCallNode call = expr.Call();
                // A key of the variable in either form, i.qty or i["qty"]: this runs before
                // FieldsForKeyIndexes makes the index the field, and the two must not differ.
                if ((call.Function == IN || call.Function == OLD_IN) && call.Args.Count == 2
                    && IsEmptyList(call.Args[1]) && IsChainStep(call.Args[0])
                    && GetRootIdentName(call.Args[0]) is { } root && iterVars.Contains(root))
                {
                    _unfoldedEmptyIns.Add(expr.Id);
                }
                if (call.Target != null) FindIterVarFieldEmptyIns(call.Target, iterVars);
                foreach (CelExprNode arg in call.Args) FindIterVarFieldEmptyIns(arg, iterVars);
                break;
            }
            case CelExprKind.Comprehension:
            {
                CelComprehensionNode comp = expr.Comprehension();
                FindIterVarFieldEmptyIns(comp.IterRange, iterVars);
                FindIterVarFieldEmptyIns(comp.AccuInit, iterVars);
                iterVars.Add(comp.IterVar);
                FindIterVarFieldEmptyIns(comp.LoopCondition, iterVars);
                FindIterVarFieldEmptyIns(comp.LoopStep, iterVars);
                FindIterVarFieldEmptyIns(comp.Result, iterVars);
                iterVars.RemoveAt(iterVars.Count - 1);
                break;
            }
            case CelExprKind.Ident:
                if (!iterVars.Contains(expr.Ident().Name))
                {
                    _freeIdents.Add(expr.Ident().Name);
                }
                break;
            case CelExprKind.Select:
                FindIterVarFieldEmptyIns(expr.Select().Operand, iterVars);
                break;
            case CelExprKind.List:
                foreach (CelExprNode e in expr.List().Elements) FindIterVarFieldEmptyIns(e, iterVars);
                break;
            case CelExprKind.Struct:
                foreach (var e in expr.Struct().Entries) FindIterVarFieldEmptyIns(e.Value, iterVars);
                break;
            case CelExprKind.Map:
                foreach (var e in expr.Map().Entries)
                {
                    FindIterVarFieldEmptyIns(e.Key, iterVars);
                    FindIterVarFieldEmptyIns(e.Value, iterVars);
                }
                break;
        }
    }

    /// <summary>
    /// Walks the AST to collect index recommendations without generating SQL.
    /// This is used by the analysis engine.
    /// </summary>
    internal IReadOnlyList<IndexRecommendation> CollectIndexRecommendations(IIndexAdvisor advisor)
    {
        var recommendations = new Dictionary<string, IndexRecommendation>();
        AnalyzeExpr(_root, advisor, recommendations);
        return recommendations.Values.ToArray();
    }

    private void AnalyzeExpr(CelExprNode? expr, IIndexAdvisor advisor, Dictionary<string, IndexRecommendation> recommendations)
    {
        if (expr == null) return;
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        CelExprKind kind = expr.Kind;
        switch (kind)
        {
            case CelExprKind.Call:
            {
                CelCallNode call = expr.Call();
                string fn = call.Function;
                // Analyze comparison operators for index recommendations
                if (fn == EQUALS || fn == NOT_EQUALS || fn == LESS || fn == LESS_EQUALS
                        || fn == GREATER || fn == GREATER_EQUALS)
                {
                    if (call.Args.Count >= 2)
                    {
                        string? col = ExtractColumnName(call.Args[0]);
                        if (col != null)
                        {
                            AddRecommendation(recommendations, advisor, col, PatternType.Comparison);
                        }
                    }
                }
                // Analyze regex matches
                if (fn == MATCHES)
                {
                    CelExprNode? target = call.Target != null ? call.Target : (call.Args.Count >= 1 ? call.Args[0] : null);
                    if (target != null)
                    {
                        string? col = ExtractColumnName(target);
                        if (col != null)
                        {
                            AddRecommendation(recommendations, advisor, col, PatternType.RegexMatch);
                        }
                    }
                }
                // Analyze IN operators
                if (fn == IN || fn == OLD_IN)
                {
                    if (call.Args.Count >= 2)
                    {
                        string? col = ExtractColumnName(call.Args[1]);
                        if (col != null)
                        {
                            AddRecommendation(recommendations, advisor, col, PatternType.ArrayMembership);
                        }
                    }
                }
                // Recurse into target and arguments
                if (call.Target != null) AnalyzeExpr(call.Target, advisor, recommendations);
                foreach (CelExprNode arg in call.Args)
                {
                    AnalyzeExpr(arg, advisor, recommendations);
                }
                break;
            }
            case CelExprKind.Comprehension:
            {
                CelComprehensionNode comp = expr.Comprehension();
                string? col = ExtractColumnName(comp.IterRange);
                if (col != null)
                {
                    AddRecommendation(recommendations, advisor, col, PatternType.ArrayComprehension);
                }
                AnalyzeExpr(comp.IterRange, advisor, recommendations);
                AnalyzeExpr(comp.AccuInit, advisor, recommendations);
                AnalyzeExpr(comp.LoopCondition, advisor, recommendations);
                AnalyzeExpr(comp.LoopStep, advisor, recommendations);
                AnalyzeExpr(comp.Result, advisor, recommendations);
                break;
            }
            case CelExprKind.Select:
            {
                CelSelectNode sel = expr.Select();
                AnalyzeExpr(sel.Operand, advisor, recommendations);
                break;
            }
            case CelExprKind.List:
            {
                CelListNode list = expr.List();
                foreach (CelExprNode elem in list.Elements)
                {
                    AnalyzeExpr(elem, advisor, recommendations);
                }
                break;
            }
            default:
                /* CONSTANT, IDENT, etc. - nothing to analyze */
                break;
        }
    }

    private string? ExtractColumnName(CelExprNode? expr)
    {
        if (expr == null) return null;
        if (expr.Kind == CelExprKind.Ident)
        {
            return expr.Ident().Name;
        }
        if (expr.Kind == CelExprKind.Select)
        {
            CelSelectNode sel = expr.Select();
            string? operandName = ExtractColumnName(sel.Operand);
            if (operandName != null)
            {
                return operandName + "." + sel.Field;
            }
            return sel.Field;
        }
        return null;
    }

    private void AddRecommendation(Dictionary<string, IndexRecommendation> recommendations, IIndexAdvisor advisor, string column, PatternType pattern)
    {
        IndexRecommendation? rec = advisor.RecommendIndex(new IndexPattern(column, pattern));
        if (rec == null) return;
        if (!recommendations.TryGetValue(column, out var existing))
        {
            recommendations[column] = rec;
        }
        else
        {
            // More specialized index types take priority over basic ones
            if (IsBasicIndexType(existing.IndexType) && !IsBasicIndexType(rec.IndexType))
            {
                recommendations[column] = rec;
            }
        }
    }

    private static bool IsBasicIndexType(string indexType)
    {
        return indexType == "BTREE" || indexType == "ART" || indexType == "CLUSTERING";
    }

    // ========================================================================
    // Core Visitor Dispatch
    // ========================================================================

    /// <summary>
    /// Main visitor dispatch. Counts <paramref name="expr"/> toward the depth limit, runs the
    /// checks of <see cref="CheckLimits"/>, and writes it: a marked operand of a comparison of two
    /// timestamps by <see cref="WriteTimestampComparisonOperand"/>, anything else by
    /// <see cref="VisitKind"/>.
    /// </summary>
    private void Visit(CelExprNode expr)
    {
        _depth++;
        bool savedJsonIntCast = _jsonIntCast;
        bool savedIntDivisionOperand = _intDivisionOperand;
        try
        {
            CheckLimits();
            TakeContextFlags();
            if (_jsonIntCast || _intDivisionOperand)
            {
                if (CastsAccessorInIntDivision(expr))
                {
                    WriteIntegerAccessor(expr);
                    return;
                }
                // The casts apply in the arithmetic that forms the operand or argument (and the
                // branches of a conditional in it), not in a function, comprehension or
                // condition below it. A JSON int keeps the flag for WriteJsonValue.
                if (!PropagatesIntegerContext(expr))
                {
                    _intDivisionOperand = false;
                    if (!IsJsonIntAccess(expr))
                    {
                        _jsonIntCast = false;
                    }
                }
            }
            if (!_dialect.SupportsListsOfLists && GetType(expr) is { Kind: CelTypeKind.List } listType
                && IsListType(listType.ElemType))
            {
                // BigQuery has no array of arrays (conformance SPEC.md, "Lists of lists").
                throw UnsupportedFeature("a list of lists is not supported by the " + _dialect.Name.Value() + " dialect");
            }
            if (_timestampComparisonOperands.Contains(expr.Id))
            {
                WriteTimestampComparisonOperand(expr);
                return;
            }
            VisitKind(expr);
        }
        finally
        {
            _jsonIntCast = savedJsonIntCast;
            _intDivisionOperand = savedIntDivisionOperand;
            _depth--;
        }
    }

    /// <summary>
    /// The checks of <see cref="Visit"/> at the current depth: the depth limit and the output
    /// length limit, and that the stack has room for the node (conformance SPEC.md, "Limits":
    /// deep input must never exhaust the stack, in any build; an
    /// <see cref="InsufficientExecutionStackException"/> becomes a limit error in
    /// <see cref="Cel2SqlConverter"/>).
    /// </summary>
    private void CheckLimits()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (_depth > _maxDepth)
        {
            throw ConversionException.Of(
                    ErrorMessages.ConversionFailed,
                    "maximum recursion depth " + _maxDepth + " exceeded");
        }
        CheckOutputLength();
    }

    /// <summary>
    /// The output length limit: the SQL written, and in the parameterized conversion the
    /// strings and bytes bound to its placeholders as well, so that the limit does not depend on
    /// which conversion is asked for (conformance SPEC.md, "Limits": a 70,000-character literal
    /// fails both, <c>limits/output_length_exceeded</c>).
    /// </summary>
    private void CheckOutputLength()
    {
        // While a provisional copy is written, the length is the one it had when the copy began:
        // the copy repeats SQL already written and checked, and counts only once it is kept.
        long length = _provisionalCopyDepth > 0
            ? _provisionalCopyBaseLength
            : _str.Length + _boundChars - _provisionalChars;
        if (length > _maxOutputLength)
        {
            throw ConversionException.Of(
                    ErrorMessages.ConversionFailed,
                    "output length exceeds maximum of " + _maxOutputLength + " characters");
        }
    }

    // The characters of the strings, and the bytes, bound to placeholders so far (CheckOutputLength).
    private long _boundChars;

    // The characters, and bound strings and bytes, written for the converter's own purposes and
    // not yet known to stay in the SQL: the copy of L in Spark's slice(L, 1, 0) start, dropped
    // again if the filter stays a filter(). The output length limit is on the SQL written
    // (conformance SPEC.md, "Limits", Depth and length), so CheckOutputLength leaves them out
    // until the copy is kept, as the libraries that write it only when it is kept do.
    private long _provisionalChars;

    // How many provisional copies are being written (nested, as a filter() inside the range of
    // a filter() that is copied), and the output length CheckOutputLength counted when the
    // outermost began: nothing written inside a copy counts until the copy is kept.
    private int _provisionalCopyDepth;
    private long _provisionalCopyBaseLength;

    /// <summary>
    /// Writes SQL by <paramref name="write"/> that the converter may drop again, with the output
    /// length frozen at its value before it (<see cref="CheckOutputLength"/>); the depth limit
    /// and the stack check of <see cref="CheckLimits"/> still apply.
    /// </summary>
    private void WriteProvisional(Action write)
    {
        if (_provisionalCopyDepth == 0)
        {
            _provisionalCopyBaseLength = _str.Length + _boundChars - _provisionalChars;
        }
        _provisionalCopyDepth++;
        try
        {
            write();
        }
        finally
        {
            _provisionalCopyDepth--;
        }
    }

    /// <summary>
    /// Makes the context the parent set for the node about to be written (at the top of a
    /// condition, under NOT) the node's own, and clears it for the node's children.
    /// </summary>
    private void TakeContextFlags()
    {
        _exprAtTop = _nextAtTop;
        _nextAtTop = false;
        _exprUnderNot = _nextUnderNot;
        _nextUnderNot = false;
    }

    /// <summary>
    /// Writes <paramref name="expr"/>, which <see cref="Visit"/> has entered (counted toward the
    /// depth limit and checked), by its kind.
    /// </summary>
    private void VisitKind(CelExprNode expr)
    {
        CelExprKind kind = expr.Kind;
        switch (kind)
        {
            case CelExprKind.Call: VisitCall(expr); break;
            case CelExprKind.Comprehension: VisitComprehension(expr); break;
            case CelExprKind.Constant: VisitConst(expr); break;
            case CelExprKind.Ident: VisitIdent(expr); break;
            case CelExprKind.List: VisitList(expr); break;
            case CelExprKind.Select: VisitSelect(expr); break;
            case CelExprKind.Struct: VisitStruct(expr); break;
            case CelExprKind.Map: VisitStructMap(expr); break;
            default:
                throw ConversionException.Of(
                    ErrorMessages.UnsupportedExpression,
                    "unsupported expression kind: " + kind);
        }
    }

    // ========================================================================
    // Type Helpers
    // ========================================================================

    /// <summary>Gets the type of an expression from the AST type map.</summary>
    private CelTypeRef? GetType(CelExprNode expr)
    {
        return _keyFieldTypes.TryGetValue(expr.Id, out CelTypeRef? t) ? t : _ast.GetType(expr.Id);
    }

    /// <summary>Checks if a type represents a string.</summary>
    private static bool IsStringType(CelTypeRef? type)
    {
        return type != null && type.Kind == CelTypeKind.String;
    }

    /// <summary>Checks if a type is <c>dyn</c>.</summary>
    private static bool IsDynType(CelTypeRef? type)
    {
        return type != null && type.Kind == CelTypeKind.Dyn;
    }

    /// <summary>Checks if a type represents a list/array.</summary>
    private static bool IsListType(CelTypeRef? type)
    {
        return type != null && type.Kind == CelTypeKind.List;
    }

    /// <summary>Checks if a type represents a map.</summary>
    private static bool IsMapType(CelTypeRef? type)
    {
        return type != null && type.Kind == CelTypeKind.Map;
    }

    /// <summary>Whether a type is a map or <c>dyn</c>: the operand of a <c>has()</c> of a JSON or map key.</summary>
    private static bool IsMapOrDyn(CelTypeRef? type)
    {
        return type != null && (type.Kind == CelTypeKind.Map || type.Kind == CelTypeKind.Dyn);
    }

    /// <summary>Checks if a type represents a timestamp.</summary>
    private static bool IsTimestampType(CelTypeRef? type)
    {
        return type != null && type.Kind == CelTypeKind.Timestamp;
    }

    /// <summary>Checks if a type represents a duration.</summary>
    private static bool IsDurationType(CelTypeRef? type)
    {
        return type != null && type.Kind == CelTypeKind.Duration;
    }

    /// <summary>Checks if a type is numeric (int, uint, double).</summary>
    private static bool IsNumericType(CelTypeRef? type)
    {
        if (type == null) return false;
        return type.Kind == CelTypeKind.Int || type.Kind == CelTypeKind.Uint || type.Kind == CelTypeKind.Double;
    }

    /// <summary>Checks if a comparison involves numeric types on both sides.</summary>
    private bool IsNumericComparison(CelExprNode lhs, CelExprNode rhs)
    {
        CelTypeRef? lhsType = GetType(lhs);
        CelTypeRef? rhsType = GetType(rhs);
        return IsNumericType(lhsType) && IsNumericType(rhsType);
    }

    // ========================================================================
    // Literal Detection Helpers
    // ========================================================================

    /// <summary>Checks if an expression is a null literal.</summary>
    private static bool IsNullLiteral(CelExprNode expr)
    {
        return expr.Kind == CelExprKind.Constant
                && expr.Constant().Kind == CelConstantKind.NullValue;
    }

    /// <summary>Checks if an expression is a boolean literal (true or false).</summary>
    private static bool IsBoolLiteral(CelExprNode expr)
    {
        return expr.Kind == CelExprKind.Constant
                && expr.Constant().Kind == CelConstantKind.BooleanValue;
    }

    /// <summary>Checks if an expression is a string literal.</summary>
    /// <summary>Whether <paramref name="expr"/> is an int, uint or double literal.</summary>
    private static bool IsNumberLiteral(CelExprNode expr) =>
        expr.Kind == CelExprKind.Constant
            && expr.Constant().Kind is CelConstantKind.Int64Value or CelConstantKind.Uint64Value or CelConstantKind.DoubleValue;

    private static bool IsStringLiteral(CelExprNode expr)
    {
        return expr.Kind == CelExprKind.Constant
                && expr.Constant().Kind == CelConstantKind.StringValue;
    }

    /// <summary>Checks if an expression is an int64 literal with value 0.</summary>
    private static bool IsIntZero(CelExprNode expr)
    {
        return expr.Kind == CelExprKind.Constant
                && expr.Constant().Kind == CelConstantKind.Int64Value
                && expr.Constant().Int64Value == 0;
    }

    /// <summary>Checks if an expression is a boolean literal true.</summary>
    private static bool IsBoolTrue(CelExprNode expr)
    {
        return IsBoolLiteral(expr) && expr.Constant().BooleanValue;
    }

    /// <summary>Checks if an expression is a boolean literal false.</summary>
    private static bool IsBoolFalse(CelExprNode expr)
    {
        return IsBoolLiteral(expr) && !expr.Constant().BooleanValue;
    }

    /// <summary>Checks if an expression is an empty list literal.</summary>
    private static bool IsEmptyList(CelExprNode expr)
    {
        return expr.Kind == CelExprKind.List && expr.List().Elements.Count == 0;
    }

    /// <summary>Checks if an expression is a field access (identifier or select).</summary>
    private static bool IsFieldAccessExpression(CelExprNode expr)
    {
        return expr.Kind == CelExprKind.Ident || expr.Kind == CelExprKind.Select;
    }

    // ========================================================================
    // VisitConst - Constant Literals
    // ========================================================================

    /// <summary>Visits a constant expression and writes the SQL literal.</summary>
    private void VisitConst(CelExprNode expr)
    {
        CelConstantNode c = expr.Constant();
        switch (c.Kind)
        {
            case CelConstantKind.BooleanValue:
                if (!_exprAtTop && WriteFoldedJsonValueIn(expr))
                {
                    break;
                }
                _str.Append(c.BooleanValue ? "TRUE" : "FALSE");
                break;
            case CelConstantKind.NullValue:
                _str.Append("NULL");
                break;
            case CelConstantKind.Int64Value:
            {
                if (_parameterize)
                {
                    WriteParam(c.Int64Value);
                }
                else
                {
                    _str.Append(c.Int64Value);
                }
                break;
            }
            case CelConstantKind.Uint64Value:
            {
                ulong val = c.Uint64Value;
                if (_parameterize)
                {
                    // A uint above the largest long is bound as a ulong, not wrapped around.
                    WriteParam(val <= long.MaxValue ? (object)(long)val : val);
                }
                else
                {
                    _dialect.WriteUintLiteral(_str, val);
                }
                break;
            }
            case CelConstantKind.DoubleValue:
            {
                if (_parameterize)
                {
                    WriteParam(c.DoubleValue);
                }
                else
                {
                    _str.Append(FormatDoubleLiteral(c.DoubleValue));
                }
                break;
            }
            case CelConstantKind.StringValue:
            {
                WriteStringValue(c.StringValue);
                break;
            }
            case CelConstantKind.BytesValue:
            {
                WriteBytesConstant(c.BytesValue, typed: false);
                break;
            }
            default:
                throw ConversionException.Of(
                    ErrorMessages.UnsupportedType,
                    "unsupported constant kind: " + c.Kind);
        }
    }

    /// <summary>
    /// Writes a bytes constant: a bound parameter in parameterized mode, which the driver
    /// sends as a binary value, and otherwise a literal. <paramref name="typed"/> asks for a
    /// literal that is binary by itself (<see cref="IDialect.WriteTypedBytesLiteral"/>), for
    /// a place where nothing else gives it a type; elsewhere, as in a comparison with a
    /// bytes column, the plain literal takes its type from the other operand.
    /// </summary>
    private void WriteBytesConstant(byte[] bytes, bool typed)
    {
        if (_parameterize)
        {
            WriteParam(bytes);
            return;
        }
        if (bytes.Length > MAX_BYTE_ARRAY_LENGTH)
        {
            throw ConversionException.Of(
                    ErrorMessages.ConversionFailed,
                    "byte literal length " + bytes.Length
                            + " exceeds maximum of " + MAX_BYTE_ARRAY_LENGTH);
        }
        if (typed)
        {
            _dialect.WriteTypedBytesLiteral(_str, bytes);
        }
        else
        {
            _dialect.WriteBytesLiteral(_str, bytes);
        }
    }

    /// <summary>
    /// Writes a double as an SQL literal (conformance SPEC.md, "Double literals"), from the
    /// shortest digits that read back as the same double:
    /// <list type="bullet">
    /// <item>zero, and a magnitude of at least 1e-4 and less than 1e15, in positional notation
    /// with a point and at least one digit after it (<c>2.0</c>, <c>0.0001</c>,
    /// <c>999999999999999.0</c>). Written as <c>2</c> a whole number is an integer, and
    /// <c>7 / 4</c> is integer division on PostgreSQL and SQLite and <c>100000 * 100000</c>
    /// overflows INT32 on PostgreSQL and DuckDB.</item>
    /// <item>any other magnitude with an exponent, <c>d[.ddd]e[-]X</c>: a lower-case
    /// <c>e</c>, no plus sign and no leading zeros (<c>1e15</c>, <c>-1.5e16</c>, <c>1e-5</c>,
    /// <c>5e-324</c>). On MySQL and DuckDB a number with a point and no exponent is a DECIMAL,
    /// and a product of large or small ones overflows or loses digits; with an exponent it
    /// is a DOUBLE.</item>
    /// </list>
    /// A negative value, <c>-0.0</c> included, begins with a minus sign. NaN and the
    /// infinities, which a CEL literal cannot spell, are written as .NET writes them
    /// (<c>NaN</c>, <c>Infinity</c>, <c>-Infinity</c>), which no dialect reads as a number.
    /// </summary>
    internal static string FormatDoubleLiteral(double value)
    {
        // "R" gives the shortest round-trip digits on .NET Core 3.0 and later, in one of the
        // forms "123.45", "1E+17", "1.5E-05" (or "NaN", "Infinity", "-Infinity", "-0").
        string r = value.ToString("R", CultureInfo.InvariantCulture);
        if (!double.IsFinite(value))
        {
            return r;
        }

        // Split "R" into its significant digits and the decimal exponent of the first one:
        // value = d1.d2...dn * 10^exponent.
        int start = r[0] == '-' ? 1 : 0;
        int ePos = r.IndexOf('E', start);
        string mantissa = ePos < 0 ? r[start..] : r[start..ePos];
        int exponent = ePos < 0 ? 0 : int.Parse(r[(ePos + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        int point = mantissa.IndexOf('.');
        string allDigits = point < 0 ? mantissa : mantissa.Remove(point, 1);
        int pointPos = (point < 0 ? mantissa.Length : point) + exponent;
        string digits = allDigits.TrimStart('0');
        pointPos -= allDigits.Length - digits.Length;
        digits = digits.TrimEnd('0');

        var sb = new StringBuilder(digits.Length + 8);
        if (double.IsNegative(value))
        {
            sb.Append('-');
        }
        if (digits.Length == 0)
        {
            return sb.Append("0.0").ToString();
        }

        int exp = pointPos - 1;
        if (exp >= -4 && exp < 15)
        {
            if (exp < 0)
            {
                sb.Append("0.").Append('0', -exp - 1).Append(digits);
            }
            else if (digits.Length <= exp + 1)
            {
                sb.Append(digits).Append('0', exp + 1 - digits.Length).Append(".0");
            }
            else
            {
                sb.Append(digits, 0, exp + 1).Append('.').Append(digits, exp + 1, digits.Length - exp - 1);
            }
            return sb.ToString();
        }

        sb.Append(digits[0]);
        if (digits.Length > 1)
        {
            sb.Append('.').Append(digits, 1, digits.Length - 1);
        }
        return sb.Append('e').Append(exp.ToString(CultureInfo.InvariantCulture)).ToString();
    }

    /// <summary>
    /// Writes a string value as a literal, or as a placeholder with the value bound when the
    /// conversion is parameterized.
    /// </summary>
    private void WriteStringValue(string value)
    {
        if (_parameterize)
        {
            WriteParam(value);
        }
        else
        {
            _dialect.WriteStringLiteral(_str, value);
        }
    }

    /// <summary>Writes a parameter placeholder and records the value.</summary>
    private void WriteParam(object? value)
    {
        _paramCount++;
        _parameters.Add(value);
        _boundChars += value switch { string t => t.Length, byte[] b => b.Length, _ => 0 };
        _dialect.WriteParamPlaceholder(_str, _paramCount);
    }

    // ========================================================================
    // VisitIdent - Identifiers
    // ========================================================================

    /// <summary>
    /// Visits an identifier expression, validates it, and writes the SQL identifier.
    /// If the identifier matches a key in the column-alias map, the alias is
    /// emitted instead (validated against the dialect's identifier rules).
    /// </summary>
    private void VisitIdent(CelExprNode expr)
    {
        string name = expr.Ident().Name;
        if (SqlTypes.IsDatePart(GetType(expr)))
        {
            // YEAR, MONTH, ... are the unit of interval(n, UNIT), not a value.
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    "the date part " + name + " is only an argument of interval()");
        }
        if (_comprehensionVars.Contains(name))
        {
            // The element of an enclosing comprehension, which shadows any column of that name.
            // It is written as a table alias, a column alias or a lambda variable, never as a
            // column, so it meets the dialect's alias limit (conformance SPEC.md, "Limits",
            // Identifier length; suite v0.28.0).
            _dialect.ValidateLoopVariableName(name);
            if (_elementTextUses.Contains(expr.Id) && IsJSONElementVar(name))
            {
                _dialect.WriteJsonElementText(_str, _jsonElementVars[name], name);
                return;
            }
            WriteElementOf(name);
            return;
        }
        if (_columnAliases.TryGetValue(name, out var alias) && alias != null)
        {
            _dialect.ValidateFieldName(alias);
            _str.Append(alias);
            return;
        }
        _dialect.ValidateFieldName(name);
        _str.Append(name);
    }

    // ========================================================================
    // VisitSelect - Field Selection (including JSON paths)
    // ========================================================================

    /// <summary>
    /// Visits a select (field access) expression. Handles:
    /// - Regular field access: table.field
    /// - has() macro: field presence test
    /// - JSON path access: json_col->'field'->>'nested'
    /// </summary>
    private void VisitSelect(CelExprNode expr)
    {
        CelSelectNode sel = expr.Select();

        // Handle has() macro
        if (sel.TestOnly)
        {
            VisitHasField(expr);
            return;
        }

        // Check for JSON path access
        if (ShouldUseJSONPath(expr))
        {
            WriteJsonValue(expr, () => VisitJSONSelect(expr));
            return;
        }

        // Regular field access: operand.field
        CelExprNode operand = sel.Operand;
        string field = sel.Field;
        _dialect.ValidateFieldName(field);

        // If the operand is an ident, this is table.field or simple field access
        if (operand.Kind == CelExprKind.Ident)
        {
            Visit(operand);
            _str.Append('.');
            _str.Append(field);
        }
        else
        {
            Visit(operand);
            _str.Append('.');
            _str.Append(field);
        }
    }

    /// <summary>
    /// Handles the has() macro which tests for field presence.
    /// For JSON fields, generates: json_col ? 'field' (JSONB) or json_col->'field' IS NOT NULL (JSON)
    /// For regular fields, generates: field IS NOT NULL
    /// </summary>
    private void VisitHasField(CelExprNode expr)
    {
        // A form that is a CASE (the guarded form away from the top, MySQL's after a list
        // index) takes no parentheses of its own: CASE ... END IS FALSE, CASE CASE ... END WHEN
        // TRUE, (CASE ... END) != TRUE by the comparison, NOT (CASE ... END) by NOT
        // (conformance SPEC.md, "JSON key chains", "has() inside an expression").
        VisitHasFieldForm(expr);
    }

    private void VisitHasFieldForm(CelExprNode expr)
    {
        CelSelectNode sel = expr.Select();
        CelExprNode operand = sel.Operand;
        string field = sel.Field;
        // Away from the top a has() of a JSON key is NULL where its parent is not an object
        // (conformance SPEC.md, "JSON key chains", "has() where CEL fails").
        bool guard = !_exprAtTop && _dialect.GuardsJsonKeyPresence;

        if (!_dialect.SupportsJsonKeyPresence && IsMapOrDyn(GetType(operand)))
        {
            throw UnsupportedFeature("has() on a field of a JSON or map value is not supported by the "
                + _dialect.Name.Value() + " dialect");
        }

        // A path under the element of a comprehension whose elements are JSON values is tested
        // as on a JSON column, with the element in place of the column.
        string? rootName = GetRootIdentName(operand);
        if (rootName != null && IsJSONElementVar(rootName))
        {
            if (!_dialect.SupportsJsonElementKeyPresence)
            {
                throw UnsupportedFeature("has() of a field of the element of a comprehension over a JSON list is "
                    + "not supported by the " + _dialect.Name.Value() + " dialect (a string element holding JSON "
                    + "text cannot be told from an object)");
            }
            WriteJsonKeyPresence(operand, field, _jsonElementVars[rootName], guard);
            return;
        }

        // A key of a JSON variable, or of a key path reached by index below any JSON value
        // (has(page.a), has(meta["a"].b), has(product.metadata["specs"].k)): the whole path
        // is probed, as for a JSON column (conformance SPEC.md, "has() on BigQuery and Spark").
        if (rootName != null && IsUnshadowedJsonVariable(rootName)
            || IsJsonKeyStep(operand)
            // A list index of a JSON value, a column's included (has(product.tree_json.rows[0].a)):
            // a step of the path, as under a JSON variable.
            || (IsListIndexStep(operand) && IsJsonValueNode(operand)))
        {
            var keys = new List<string>();
            CelExprNode root = CollectJsonKeyPath(operand, keys, _depth + 1);
            if (IsJsonValueNode(root))
            {
                WriteJsonKeyPresence(operand, field, IsJsonbSource(root), guard);
                return;
            }
        }

        // Check if this is a JSON field
        TableAndField? tf = GetTableAndFieldFromSelectChain(operand);
        if (tf != null)
        {
            FieldSchema? fieldSchema = FindFieldSchema(tf.Table, tf.Field);
            if (fieldSchema != null && fieldSchema.IsJson)
            {
                bool isJSONB = fieldSchema.IsJsonb;
                // Check for nested JSON path
                if (HasJSONFieldInChain(operand) && operand.Kind == CelExprKind.Select)
                {
                    // Nested JSON: build a path and test it with the dialect's path probe
                    var path = new List<string> { field };
                    CelExprNode root = BuildJSONPathInternal(operand, path);
                    _dialect.WriteJsonExtractPath(_str, isJSONB, path, () => Visit(root));
                    return;
                }
                SqlWriter writeColumn = () => Visit(operand);
                WriteGuardedKeyPresence(guard, isJSONB, writeColumn, Array.Empty<string>(), null,
                    () => _dialect.WriteJsonExistence(_str, isJSONB, field, writeColumn));
                return;
            }
        }

        // Regular has(): field IS NOT NULL
        Visit(operand);
        _str.Append('.');
        _str.Append(field);
        _str.Append(" IS NOT NULL");
    }

    /// <summary>
    /// Writes <c>has(operand.field)</c> where <paramref name="operand"/> is a JSON value: the
    /// dialect's key test for one key, its path probe for a path of two or more (the keys of
    /// the key steps above <paramref name="field"/>, <see cref="CollectJsonKeyPath"/>).
    /// </summary>
    private void WriteJsonKeyPresence(CelExprNode operand, string field, bool isJsonb, bool guard)
    {
        _dialect.ValidateJsonKey(field);
        var path = new List<string>();
        CelExprNode root = CollectJsonKeyPath(operand, path, _depth + 1);
        var parent = guard ? path.ToArray() : Array.Empty<string>();
        path.Add(field);
        // The has() node is this key step; the key steps above it are counted by the depth
        // at which the root is visited.
        SqlWriter writeRoot = VisitJsonRoot(root, _depth + path.Count - 1);
        string? element = root.Kind == CelExprKind.Ident && IsJSONElementVar(root.Ident().Name) ? root.Ident().Name : null;
        if (path.Exists(DialectBase.IsJsonNullIndexStep))
        {
            // Through a literal index no list has: the reads are NULL, and the guard is kept
            // around them, NOT (CASE WHEN jsonb_typeof(NULL) = 'object' THEN NULL IS NOT NULL END)
            // (conformance SPEC.md, "List indexes that read nothing"; suite v0.35.0).
            ValidateUnwritten(writeRoot, path);
            SqlWriter nothing = () => _dialect.WriteJsonNothingRead(_str);
            WriteGuardedKeyPresence(guard || _dialect.GuardsJsonKeyPresenceThroughIndex, isJsonb, nothing,
                Array.Empty<string>(), null, () =>
            {
                _dialect.WriteJsonNothingRead(_str);
                _str.Append(" IS NOT NULL");
            });
            return;
        }
        WriteGuardedKeyPresence(guard, isJsonb, writeRoot, parent, element, () =>
        {
            if (path.Count == 1)
            {
                _dialect.WriteJsonExistence(_str, isJsonb, field, writeRoot);
            }
            else
            {
                _dialect.WriteJsonExtractPath(_str, isJsonb, path, writeRoot, guard);
            }
        });
    }

    /// <summary>
    /// Writes the <c>has()</c> form <paramref name="writeForm"/>, and where
    /// <paramref name="guard"/>, guarded by the test that its parent, the value at
    /// <paramref name="parentPath"/> below the root, is an object:
    /// <c>(CASE WHEN jsonb_typeof(tree-&gt;'a') = 'object' THEN jsonb_extract_path(tree, 'a', 'b') IS NOT NULL END)</c>,
    /// NULL where CEL fails (conformance SPEC.md, "JSON key chains", "has() where CEL fails").
    /// For one key the parent is the root itself.
    /// </summary>
    private void WriteGuardedKeyPresence(bool guard, bool isJsonb, SqlWriter writeRoot, IReadOnlyList<string> parentPath, string? element, Action writeForm)
    {
        if (!guard)
        {
            if (element != null && _dialect.TestsJsonElementTypeForPresence)
            {
                // At the top too, where the element is an object (SQLite's json_each type).
                _str.Append("CASE WHEN ");
                _dialect.WriteJsonElementIsObject(_str, isJsonb, element, writeRoot, Array.Empty<string>());
                _str.Append(" THEN ");
                writeForm();
                _str.Append(" END");
                return;
            }
            writeForm();
            return;
        }
        _str.Append("CASE WHEN ");
        if (element != null)
        {
            // The root is a comprehension's element (SQLite tests its json_each type).
            _dialect.WriteJsonElementIsObject(_str, isJsonb, element, writeRoot, parentPath);
        }
        else
        {
            _dialect.WriteJsonIsObject(_str, isJsonb, writeRoot, parentPath);
        }
        _str.Append(" THEN ");
        writeForm();
        _str.Append(" END");
    }

    /// <summary>
    /// Visits a JSON field access, building the appropriate -> or ->> operator chain.
    /// </summary>
    private void VisitJSONSelect(CelExprNode expr) => VisitJSONSelect(expr, IsJSONTextExtraction(expr));

    /// <summary>
    /// Writes the JSON field access <paramref name="expr"/>: the keys from the JSON value
    /// (column, variable or JSON element) down to this field, through
    /// <see cref="IDialect.WriteJsonPathAccess"/>. Every step but the last yields JSON;
    /// <paramref name="isFinal"/> asks for the last as text, and false keeps it JSON, as where
    /// the value is used as a JSON array.
    /// </summary>
    private void VisitJSONSelect(CelExprNode expr, bool isFinal)
    {
        var path = new List<string>();
        CelExprNode root = CollectJsonKeyPath(expr, path, _depth);
        _jsonAccessSteps += path.Count;
        // expr, the last key step, has been entered; each key step between it and the root is
        // a node of the syntax tree too, so the root is visited as deep as it lies.
        SqlWriter writeRoot = VisitJsonRoot(root, _depth + path.Count - 1);
        if (path.Exists(DialectBase.IsJsonNullIndexStep))
        {
            // The JSON read through a literal index no list has (WriteJsonValue).
            ValidateUnwritten(writeRoot, path);
            _dialect.WriteJsonNothingRead(_str);
            return;
        }
        // A read that ends in a list index, as JSON for size() or membership, is guarded as the
        // value read at the index is (IDialect.WriteJsonIndexGuarded).
        if (path.Count != 0 && DialectBase.IsJsonIndexStep(path[^1]))
        {
            _dialect.WriteJsonIndexGuarded(_str, IsJsonbSource(root), writeRoot, path,
                () => _dialect.WriteJsonPathAccess(_str, writeRoot, path, isFinal));
            return;
        }
        _dialect.WriteJsonPathAccess(_str, writeRoot, path, isFinal);
    }

    /// <summary>
    /// A writer that visits <paramref name="root"/>, the JSON value a collapsed chain of key
    /// steps starts from, as a child of a node at depth <paramref name="parentDepth"/>: the key
    /// steps the path writes in one go are never visited, but they count toward
    /// <see cref="ConvertOptions.MaxDepth"/> (conformance SPEC.md, "Limits"), so
    /// <c>m["a"]["b"]["c"]</c> is as deep as it would be visited step by step. The depth is
    /// taken when the writer is made, where the path was collected.
    /// </summary>
    private SqlWriter VisitJsonRoot(CelExprNode root, int parentDepth) =>
        () => AtDepth(parentDepth, () => Visit(root));

    /// <summary>
    /// Writes a list held in JSON as JSON, not as text (<c>doc-&gt;'labels'</c>), with the
    /// parentheses of <see cref="WriteJsonAccess"/>; anything else is visited as it is.
    /// </summary>
    /// <summary>Whether a step of the chain of path steps ending at <paramref name="expr"/> is a computed list index.</summary>
    private bool ReadsThroughComputedIndex(CelExprNode expr)
    {
        CelExprNode b = expr;
        while (IsPathStep(b))
        {
            if (!IsChainStep(b) && b.Call().Args[1].Kind != CelExprKind.Constant) return true;
            b = ChainOperand(b);
        }
        return false;
    }

    private void VisitJSONArray(CelExprNode expr, bool asText = false)
    {
        // An element of a JSON list, itself taken to be a list (size(tree.grid[0])), read as
        // JSON with the index the last step of the path.
        if ((expr.Kind == CelExprKind.Select && ShouldUseJSONPath(expr))
            || (expr.Kind == CelExprKind.Call && GetType(expr)?.Kind == CelTypeKind.Dyn && IsJsonListIndex(expr)))
        {
            // Written in place of Visit(expr), so the node is entered here.
            _depth++;
            try
            {
                CheckLimits();
                // A list read at a computed index is read as JSON even where the dialect's loop
                // takes text (MySQL's JSON_TABLE(JSON_EXTRACT(tree, CONCAT(...)), ...); suite v0.35.0).
                bool text = asText && !(expr.Kind == CelExprKind.Call && ReadsThroughComputedIndex(expr));
                WriteJsonAccess(expr, () => VisitJSONSelect(expr, text));
            }
            finally
            {
                _depth--;
            }
            return;
        }
        Visit(expr);
    }

    // ========================================================================
    // VisitCall - Function Calls and Operators
    // ========================================================================

    /// <summary>Dispatches call expressions based on the function name.</summary>
    private void VisitCall(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        string fun = call.Function;

        CheckIntervalValues(call, fun);
        bool value = _dialect.ExistsAsFieldPredicate && IsValueOperator(fun);
        bool timestamps = MarkTimestampComparisonOperands(call, fun);
        if (value) _searchValueDepth++;
        try
        {
            VisitCallByFunction(expr, call, fun);
        }
        finally
        {
            if (value) _searchValueDepth--;
            if (timestamps)
            {
                _timestampComparisonOperands.Remove(call.Args[0].Id);
                _timestampComparisonOperands.Remove(call.Args[1].Id);
            }
        }
    }

    /// <summary>
    /// Refuses, where the dialect has no interval value (<see cref="IDialect.HasIntervalValues"/>),
    /// a duration outside timestamp arithmetic: a comparison with an operand typed duration
    /// (<c>duration("10s") &gt; duration("9s")</c>, <c>updated_at - created_at &gt; d</c>), and the
    /// difference of two timestamps and a duration plus or minus a duration wherever they are
    /// (conformance SPEC.md, "Durations outside timestamp arithmetic"). Each is decided from the
    /// checked types of the call's own operands, never by searching the subtree, so a long chain
    /// of moves is classified in linear time: <c>updated_at - (created_at + d)</c> is a
    /// difference of two timestamps, its right operand a timestamp moved by <c>d</c>, never the
    /// duration of a move.
    /// </summary>
    private void CheckIntervalValues(CelCallNode call, string fun)
    {
        if (_dialect.HasIntervalValues || call.Target != null || call.Args.Count != 2)
        {
            return;
        }
        CelTypeRef? lhsType = GetType(call.Args[0]);
        CelTypeRef? rhsType = GetType(call.Args[1]);
        if (fun is EQUALS or NOT_EQUALS or LESS or LESS_EQUALS or GREATER or GREATER_EQUALS
            && (IsDurationType(lhsType) || IsDurationType(rhsType)))
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                "a comparison of durations is not supported in the " + _dialect.Name.Value() + " dialect");
        }
        if (fun is IN or OLD_IN && IsDurationType(lhsType))
        {
            // A duration in a list is a duration outside timestamp arithmetic (suite v0.21.0).
            throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                "a duration in a list is not supported in the " + _dialect.Name.Value() + " dialect");
        }
        if (fun == SUBTRACT && IsTimestampType(lhsType) && IsTimestampType(rhsType))
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                "the difference of two timestamps is not supported in the " + _dialect.Name.Value() + " dialect");
        }
        // A duration plus or minus a duration is a duration value too; a timestamp moved by a
        // duration is not (created_at + d1 + d2 is (created_at + d1) + d2).
        if (fun is ADD or SUBTRACT && IsDurationType(lhsType) && IsDurationType(rhsType))
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                "arithmetic on durations is not supported in the " + _dialect.Name.Value() + " dialect");
        }
    }

    /// <summary>
    /// Marks the operands of <paramref name="call"/> to be written through
    /// <see cref="IDialect.WriteTimestampComparisonOperand"/> where it is a comparison of two
    /// timestamps and the dialect compares a value computed from each side
    /// (<see cref="IDialect.ComparesTimestampOperands"/>; conformance SPEC.md, "Timestamp
    /// comparisons on SQLite"). <see cref="Visit"/> writes a marked operand with
    /// <see cref="WriteTimestampComparisonOperand"/> wherever the comparison writes it, in the
    /// null-safe forms of <c>==</c> and <c>!=</c> too. Returns whether it marked them; the marks
    /// are lifted when the comparison is written.
    /// </summary>
    private bool MarkTimestampComparisonOperands(CelCallNode call, string fun)
    {
        if (!_dialect.ComparesTimestampOperands
            || fun is not (EQUALS or NOT_EQUALS or LESS or LESS_EQUALS or GREATER or GREATER_EQUALS)
            || call.Args.Count != 2
            || !IsTimestampType(GetType(call.Args[0]))
            || !IsTimestampType(GetType(call.Args[1])))
        {
            return false;
        }
        _timestampComparisonOperands.Add(call.Args[0].Id);
        _timestampComparisonOperands.Add(call.Args[1].Id);
        return true;
    }

    /// <summary>
    /// Writes <paramref name="expr"/>, a marked operand of a comparison of two timestamps
    /// (<see cref="MarkTimestampComparisonOperands"/>), through
    /// <see cref="IDialect.WriteTimestampComparisonOperand"/>. <see cref="Visit"/> has entered
    /// <paramref name="expr"/>.
    /// <para>
    /// The operand is normalized from the top down: a timestamp moved by a duration or an
    /// interval, <c>x + d</c>, <c>x - d</c> or <c>d + x</c>, gives a move and goes on with
    /// <c>x</c>, and <c>timestamp(ts)</c> of a timestamp, an identity cast, goes on with
    /// <c>ts</c>, in any order (<c>timestamp(created_at + d) - e</c>). Each step enters a child of
    /// the node before it, so it counts one level toward the depth limit and runs the checks of
    /// <see cref="Visit"/> (<see cref="CheckLimits"/>), as visiting that child would; a move is
    /// written at the depth of its own parent. What is left is described by
    /// <see cref="TimestampOperandOf"/>.
    /// </para>
    /// <para>
    /// The mark is lifted while the operand is written, so that writing it as it otherwise is
    /// does not come back here, and put back after, as an operand may be written more than once.
    /// </para>
    /// </summary>
    private void WriteTimestampComparisonOperand(CelExprNode expr)
    {
        _timestampComparisonOperands.Remove(expr.Id);
        int start = _depth;
        try
        {
            var moves = new List<TimestampMove>();
            CelExprNode timestamp = expr;
            while (true)
            {
                CelExprNode next;
                if (TimestampMoveOf(timestamp) is { } split)
                {
                    // In reverse, as the list is reversed at the end: x + (d1 + d2) moves by d1, then d2.
                    for (int i = split.Moves.Count - 1; i >= 0; i--)
                    {
                        moves.Add(split.Moves[i]);
                    }
                    next = split.Base;
                }
                else if (IdentityTimestampCastArg(timestamp) is { } arg)
                {
                    next = arg;
                }
                else
                {
                    break;
                }
                timestamp = next;
                _depth++;
                CheckLimits();
            }
            moves.Reverse();
            _dialect.WriteTimestampComparisonOperand(_str, TimestampOperandOf(timestamp, moves));
        }
        finally
        {
            _depth = start;
            _timestampComparisonOperands.Add(expr.Id);
        }
    }

    /// <summary>
    /// The argument <c>ts</c> of <paramref name="expr"/> where it is <c>timestamp(ts)</c> of a
    /// timestamp, an identity cast; null otherwise.
    /// </summary>
    private CelExprNode? IdentityTimestampCastArg(CelExprNode expr)
    {
        if (!IsTimestampCall(expr))
        {
            return null;
        }
        CelExprNode arg = expr.Call().Args[0];
        return IsTimestampType(GetType(arg)) ? arg : null;
    }

    /// <summary>Whether <paramref name="expr"/> is <c>timestamp(x)</c>: one argument and no target.</summary>
    private static bool IsTimestampCall(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call)
        {
            return false;
        }
        CelCallNode call = expr.Call();
        return call.Function == TYPE_CONVERT_TIMESTAMP && call.Target == null && call.Args.Count == 1;
    }

    /// <summary>
    /// Runs <paramref name="write"/> at depth <paramref name="at"/>, the depth of the node it
    /// writes or of that node's parent, whatever depth the normalization of
    /// <see cref="WriteTimestampComparisonOperand"/> has reached when it runs.
    /// </summary>
    private void AtDepth(int at, Action write)
    {
        int saved = _depth;
        _depth = at;
        try
        {
            write();
        }
        finally
        {
            _depth = saved;
        }
    }

    /// <summary>
    /// Splits <paramref name="expr"/>, where it is a timestamp plus or minus a duration or an
    /// interval (<c>x + d</c>, <c>x - d</c> or <c>d + x</c>), into <c>x</c> and the moves by
    /// <c>d</c>: one, or one for each duration of a sum or difference of durations, in turn
    /// (<see cref="DurationSteps"/>); null for anything else. The duration is a child of
    /// <paramref name="expr"/>, and is visited at the depth of <paramref name="expr"/> (a duration
    /// of a sum, at the depth of its sum), the depth when this is called; an operator expression,
    /// such as a conditional, is in parentheses: SQLite's <c>julianday(x, (CASE ... END))</c>.
    /// </summary>
    private (CelExprNode Base, List<TimestampMove> Moves)? TimestampMoveOf(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call)
        {
            return null;
        }
        CelCallNode call = expr.Call();
        string fun = call.Function;
        if ((fun != ADD && fun != SUBTRACT) || call.Target != null || call.Args.Count != 2)
        {
            return null;
        }
        CelExprNode lhs = call.Args[0];
        CelExprNode rhs = call.Args[1];
        CelTypeRef? lhsType = GetType(lhs);
        CelTypeRef? rhsType = GetType(rhs);
        static bool IsMove(CelTypeRef? type) => IsDurationType(type) || SqlTypes.IsInterval(type);
        CelExprNode timestamp, move;
        if (IsTimestampType(lhsType) && IsMove(rhsType))
        {
            (timestamp, move) = (lhs, rhs);
        }
        else if (fun == ADD && IsTimestampType(rhsType) && IsMove(lhsType))
        {
            (timestamp, move) = (rhs, lhs);
        }
        else
        {
            return null;
        }
        int at = _depth;
        string op = fun == ADD ? "+" : "-";
        if (!IsDurationType(GetType(move)))
        {
            return (timestamp, new List<TimestampMove> { new(op, () => AtDepth(at, () => VisitMaybeNested(expr, move))) });
        }
        // A sum or difference of durations: a move by each in turn (CallTimestampOperation).
        var steps = new List<DurationStep>();
        DurationSteps(move, op, at, steps);
        return (timestamp, steps.ConvertAll(step =>
            new TimestampMove(step.Op, () => AtDepth(step.Depth, () => VisitGrouped(step.Duration)))));
    }

    /// <summary>
    /// The timestamp <paramref name="expr"/> moved by <paramref name="moves"/> for
    /// <see cref="IDialect.WriteTimestampComparisonOperand"/>: a literal, <c>timestamp(s)</c> of a
    /// string literal, is written as <c>s</c> alone; anything else as it otherwise is. For
    /// <c>timestamp(s)</c> of any string <c>s</c>, or of a dyn value (a JSON field),
    /// <see cref="TimestampOperand.WriteString"/> writes <c>s</c> alone too. <paramref name="expr"/>
    /// has been entered already, by <see cref="Visit"/> or by
    /// <see cref="WriteTimestampComparisonOperand"/>, so it is written by <see cref="VisitKind"/>
    /// at its own depth, without being counted again.
    /// </summary>
    private TimestampOperand TimestampOperandOf(CelExprNode expr, IReadOnlyList<TimestampMove> moves)
    {
        int at = _depth;
        SqlWriter write = () => AtDepth(at, () =>
        {
            TakeContextFlags();
            VisitKind(expr);
        });
        if (IsTimestampCall(expr))
        {
            CelExprNode arg = expr.Call().Args[0];
            if (arg.Kind == CelExprKind.Constant && arg.Constant().Kind == CelConstantKind.StringValue)
            {
                return new TimestampOperand(() => Visit(arg), arg.Constant().StringValue, moves, () => Visit(arg));
            }
            // A string, or a value that may hold one: dyn, such as a field of a JSON map
            // declared map<string,dyn>, or of no known type. A timestamp, a number (CEL's
            // seconds since the epoch) and anything else keep the dialect's cast.
            CelTypeRef? argType = GetType(arg);
            if (argType == null || argType.Kind is CelTypeKind.String or CelTypeKind.Dyn or CelTypeKind.Unknown)
            {
                return new TimestampOperand(write, null, moves, () => Visit(arg));
            }
            if (argType.Kind == CelTypeKind.Int)
            {
                return new TimestampOperand(write, null, moves, WriteSeconds: () => VisitUnixSeconds(arg));
            }
        }
        return new TimestampOperand(write, null, moves);
    }

    /// <summary>
    /// Whether the operands of <paramref name="fun"/> are values, not conditions: a
    /// conditional, a comparison, arithmetic, an index or membership. The operands of
    /// <c>AND</c>, <c>OR</c> and <c>!</c> are conditions.
    /// </summary>
    private static bool IsValueOperator(string fun) => fun is CONDITIONAL or EQUALS or NOT_EQUALS
        or LESS or LESS_EQUALS or GREATER or GREATER_EQUALS or ADD or SUBTRACT or MULTIPLY or DIVIDE
        or MODULO or NEGATE or INDEX or IN or OLD_IN;

    private void VisitCallByFunction(CelExprNode expr, CelCallNode call, string fun)
    {
        if (fun is EQUALS or NOT_EQUALS or LESS or LESS_EQUALS or GREATER or GREATER_EQUALS
            && TryWriteJsonElementComparison(expr))
        {
            return;
        }
        switch (fun)
        {
            case CONDITIONAL: VisitCallConditional(expr); break;
            case LOGICAL_AND:
            case LOGICAL_OR: VisitCallBinary(expr); break;
            case EQUALS:
            case NOT_EQUALS: VisitCallEqualityOp(expr); break;
            case LESS:
            case LESS_EQUALS:
            case GREATER:
            case GREATER_EQUALS: VisitCallComparisonOp(expr); break;
            case ADD: VisitCallAdd(expr); break;
            case SUBTRACT: VisitCallSubtract(expr); break;
            case MULTIPLY:
            case DIVIDE:
            case MODULO: VisitCallBinary(expr); break;
            case LOGICAL_NOT: VisitCallUnary(expr); break;
            case NEGATE: VisitCallNegate(expr); break;
            case INDEX: VisitCallIndex(expr); break;
            case IN:
            case OLD_IN: VisitCallIn(expr); break;
            case NOT_STRICTLY_FALSE:
            {
                // Unwrap @not_strictly_false - just visit the inner expression
                if (call.Args.Count != 0)
                {
                    _nextAtTop = _exprAtTop;
                    Visit(call.Args[0]);
                }
                break;
            }
            default: VisitCallFunc(expr); break;
        }
    }

    // ========================================================================
    // VisitCallBinary - Binary Operators
    // ========================================================================

    /// <summary>
    /// Visits a binary operator call (AND, OR, arithmetic, comparison).
    /// Handles parenthesization based on operator precedence.
    /// </summary>
    private void VisitCallBinary(CelExprNode expr)
    {
        // Read before any operand is visited, which overwrites it.
        bool top = _exprAtTop;
        CelCallNode call = expr.Call();
        string fun = call.Function;
        CelExprNode lhs = call.Args[0];
        CelExprNode rhs = call.Args[1];

        string sqlOp;
        switch (fun)
        {
            case LOGICAL_AND: sqlOp = "AND"; break;
            case LOGICAL_OR: sqlOp = "OR"; break;
            default:
            {
                if (!REVERSE_BINARY_OP_MAP.TryGetValue(fun, out var op))
                {
                    throw ConversionException.Of(
                            ErrorMessages.InvalidOperator,
                            "unknown binary operator: " + fun);
                }
                sqlOp = op;
                break;
            }
        }

        if (fun == MODULO || (fun == DIVIDE && IsIntDivision(expr, lhs, rhs)))
        {
            WriteIntDivision(expr, lhs, rhs, fun == MODULO);
            return;
        }

        if (fun == LOGICAL_AND || fun == LOGICAL_OR)
        {
            if (fun == LOGICAL_AND)
            {
                // A disjunction that a negation pushed down gives here is parenthesized.
                _andOperands.Add(lhs.Id);
                _andOperands.Add(rhs.Id);
            }
            // An operand of AND or OR is at the top where the operator is.
            _nextAtTop = top;
            VisitPredicateOperand(expr, lhs);
            _str.Append(' ').Append(sqlOp).Append(' ');
            _nextAtTop = top;
            VisitPredicateOperand(expr, rhs);
            _nextAtTop = false;
            return;
        }

        VisitArithmeticOperand(expr, lhs, rhs);
        _str.Append(' ').Append(sqlOp).Append(' ');
        VisitArithmeticOperand(expr, rhs, lhs);
    }

    /// <summary>
    /// Visits an operand of arithmetic (<c>+</c>, <c>-</c>, <c>*</c>, <c>/</c>, <c>%</c>). A JSON
    /// value whose CEL type is dyn is written as a number when the other operand is a number
    /// (<see cref="IsDynJsonNumber"/>; conformance SPEC.md, "JSON numbers"), in parentheses as
    /// an operand of <c>*</c>, <c>/</c> or <c>%</c>, as <see cref="VisitMaybeNested"/> writes a
    /// JSON number whose CEL type is a number: <c>((i-&gt;&gt;'qty')::numeric) * 1.5</c>.
    /// </summary>
    private void VisitArithmeticOperand(CelExprNode parent, CelExprNode operand, CelExprNode other)
    {
        if (!IsDynJsonNumber(operand, other))
        {
            VisitMaybeNested(parent, operand);
            return;
        }
        if (_jsonIntCast && IsIntegerType(GetType(other)))
        {
            // Beside an int in integer division or timestamp(): CEL requires an int there.
            WriteDynJsonAsInt(operand, IsMultiplicativeOrNegate(parent) && !_dialect.JsonIntIsOneTerm);
            return;
        }
        bool tight = IsMultiplicativeOrNegate(parent);
        if (tight) _str.Append('(');
        WriteAsJsonNumber(operand);
        if (tight) _str.Append(')');
    }

    /// <summary>
    /// True for a JSON value whose CEL type is not a number (dyn), such as a field of an element
    /// of a JSON list, whose other operand in arithmetic is a number: the number says that it
    /// is one (conformance SPEC.md, "JSON numbers"). A comparison does the same in
    /// <see cref="IsJSONFieldRequiringCast"/>.
    /// </summary>
    private bool IsDynJsonNumber(CelExprNode json, CelExprNode other) =>
        IsJsonValueAccess(json) && !IsJsonNumber(json) && IsNumericType(GetType(other));

    // ========================================================================
    // Integer division and modulo (conformance SPEC.md, "Integer division")
    // ========================================================================

    /// <summary>Whether <paramref name="type"/> is <c>int</c> or <c>uint</c>.</summary>
    private static bool IsIntegerType(CelTypeRef? type) =>
        type != null && (type.Kind == CelTypeKind.Int || type.Kind == CelTypeKind.Uint);

    /// <summary>
    /// Whether the <c>/</c> call <paramref name="expr"/> divides ints: its checked type, or that
    /// of an operand, is <c>int</c> or <c>uint</c>. CEL has no arithmetic between an int and a
    /// double, so an int operand makes it integer division whatever the other's type (a
    /// <c>dyn</c> value).
    /// </summary>
    private bool IsIntDivision(CelExprNode expr, CelExprNode lhs, CelExprNode rhs) =>
        IsIntegerType(GetType(expr)) || IsIntegerType(GetType(lhs)) || IsIntegerType(GetType(rhs));

    /// <summary>
    /// Writes CEL's <c>/</c> between two ints, or <c>%</c>, in the dialect's form that truncates
    /// toward zero: an infix operator (<see cref="IDialect.IntDivisionOperator"/>,
    /// <see cref="IDialect.ModuloOperator"/>), whose operands are parenthesized as for <c>/</c>,
    /// or a function (<see cref="IDialect.WriteIntDivision"/>, <see cref="IDialect.WriteModulo"/>),
    /// whose operands are arguments. A divisor that is the literal 0 fails, as CEL does on every
    /// row; any divisor but an int literal is <c>NULLIF(d, 0)</c>, NULL where CEL fails. A JSON
    /// int in either operand, at any depth of its arithmetic, is cast to the dialect's integer
    /// type (<see cref="_jsonIntCast"/>), and for <c>/</c> on a dialect whose accessors are
    /// numeric, so is an accessor (<see cref="_intDivisionOperand"/>).
    /// </summary>
    private void WriteIntDivision(CelExprNode expr, CelExprNode lhs, CelExprNode rhs, bool modulo)
    {
        long? divisor = IntLiteralValue(rhs);
        if (divisor == 0)
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                "division by zero: the divisor of " + (modulo ? "%" : "/") + " is the literal 0");
        }
        bool jsonUint = HasJsonUint(lhs) || HasJsonUint(rhs);
        if (jsonUint && !modulo && !_dialect.SupportsJsonUintDivision)
        {
            throw UnsupportedFeature("the division of a JSON uint is not supported by the " + _dialect.Name.Value()
                + " dialect, whose integer quotient of an exact type wraps around");
        }
        string? op = modulo ? _dialect.ModuloOperator
            : jsonUint ? _dialect.JsonUintDivisionOperator : _dialect.IntDivisionOperator;
        bool savedJsonIntCast = _jsonIntCast;
        bool savedIntDivisionOperand = _intDivisionOperand;
        bool savedIntDivisionIsModulo = _intDivisionIsModulo;
        _jsonIntCast = true;
        _intDivisionOperand = true;
        _intDivisionIsModulo = modulo;
        try
        {
            SqlWriter writeDivisor = divisor != null
                ? () => WriteIntDivisionOperand(expr, rhs, lhs, argument: op == null)
                : () =>
                {
                    _str.Append("NULLIF(");
                    WriteIntDivisionOperand(expr, rhs, lhs, argument: true);
                    _str.Append(", 0)");
                };
            if (op != null)
            {
                WriteIntDivisionOperand(expr, lhs, rhs, argument: false);
                _str.Append(' ').Append(op).Append(' ');
                writeDivisor();
            }
            else if (modulo)
            {
                _dialect.WriteModulo(_str, () => WriteIntDivisionOperand(expr, lhs, rhs, argument: true), writeDivisor);
            }
            else
            {
                _dialect.WriteIntDivision(_str, () => WriteIntDivisionOperand(expr, lhs, rhs, argument: true), writeDivisor);
            }
        }
        finally
        {
            _jsonIntCast = savedJsonIntCast;
            _intDivisionOperand = savedIntDivisionOperand;
            _intDivisionIsModulo = savedIntDivisionIsModulo;
        }
    }

    /// <summary>
    /// Whether <paramref name="expr"/>, in an operand of integer <c>/</c> or <c>%</c>
    /// (<see cref="_intDivisionOperand"/>), is an accessor whose SQL type is not an integer, so
    /// that it is cast to the integer type (<see cref="WriteIntegerAccessor"/>): a timestamp
    /// accessor in <c>/</c> where <see cref="IDialect.AccessorsAreNumeric"/> (PostgreSQL's
    /// <c>EXTRACT</c> is a <c>numeric</c>), and a duration total in either where
    /// <see cref="IDialect.DurationTotalIsInteger"/> is false (the <c>TRUNC(EXTRACT(EPOCH ...))</c>
    /// of PostgreSQL and DuckDB is a <c>numeric</c> or a <c>DOUBLE</c>, whose <c>//</c> floors).
    /// </summary>
    private bool CastsAccessorInIntDivision(CelExprNode expr)
    {
        if (!_intDivisionOperand || !IsTimeAccessor(expr))
        {
            return false;
        }
        if (IsDurationType(GetType(expr.Call().Target!)))
        {
            return !_dialect.DurationTotalIsInteger && _dialect.HasIntervalValues;
        }
        return !_intDivisionIsModulo && _dialect.AccessorsAreNumeric;
    }

    /// <summary>
    /// Writes an operand of integer <c>/</c> or <c>%</c>: as a function argument
    /// (<paramref name="argument"/>: <c>DIV(a, b)</c>, <c>MOD(a, b)</c>, <c>NULLIF(d, 0)</c>) a
    /// whole expression without parentheses of its own, otherwise as an operand of the infix
    /// operator, in parentheses where precedence needs them (an accessor written with an
    /// operator too, <c>(CAST(strftime('%m', x) AS INTEGER) - 1) / 2</c>). A dyn JSON value
    /// beside the int is cast to the integer type, as a JSON int is.
    /// </summary>
    private void WriteIntDivisionOperand(CelExprNode expr, CelExprNode operand, CelExprNode other, bool argument)
    {
        if (!argument)
        {
            VisitArithmeticOperand(expr, operand, other);
            return;
        }
        if (IsDynJsonNumber(operand, other))
        {
            WriteDynJsonAsInt(operand, parenthesized: false);
            return;
        }
        Visit(operand);
    }

    /// <summary>
    /// Writes a dyn JSON value, an operand beside an int in integer division or in the argument
    /// of <c>timestamp()</c>, as the dialect's integer type (<see cref="IDialect.WriteJsonInt"/>),
    /// in parentheses if <paramref name="parenthesized"/>. Inside the form the access begins a
    /// group of its own: the comparison-operand marking is cleared.
    /// </summary>
    private void WriteDynJsonAsInt(CelExprNode json, bool parenthesized)
    {
        long savedId = _comparisonOperandId;
        _comparisonOperandId = -1;
        try
        {
            if (parenthesized) _str.Append('(');
            _dialect.WriteJsonInt(_str, () => Visit(json), unsigned: false);
            if (parenthesized) _str.Append(')');
        }
        finally
        {
            _comparisonOperandId = savedId;
        }
    }

    /// <summary>
    /// Writes <paramref name="arg"/>, the int argument of <c>timestamp(n)</c>, as a whole
    /// expression. A JSON int anywhere in its arithmetic, such as a value of a
    /// <c>map&lt;string,int&gt;</c> variable, is cast to the dialect's integer type
    /// (<see cref="_jsonIntCast"/>), <c>CAST(string_int_map-&gt;&gt;'one' AS BIGINT)</c>:
    /// BigQuery's <c>TIMESTAMP_SECONDS</c> takes an <c>INT64</c> only (conformance SPEC.md,
    /// "JSON numbers").
    /// </summary>
    private void VisitUnixSeconds(CelExprNode arg)
    {
        bool saved = _jsonIntCast;
        _jsonIntCast = true;
        try
        {
            Visit(arg);
        }
        finally
        {
            _jsonIntCast = saved;
        }
    }

    /// <summary>The value of <paramref name="expr"/> if it is an int or uint literal, or unary minus of one; null otherwise.</summary>
    private static long? IntLiteralValue(CelExprNode expr)
    {
        long sign = 1;
        CelExprNode e = expr;
        if (e.Kind == CelExprKind.Call && e.Call().Function == NEGATE && e.Call().Args.Count == 1)
        {
            sign = -1;
            e = e.Call().Args[0];
        }
        if (e.Kind != CelExprKind.Constant) return null;
        return e.Constant().Kind switch
        {
            CelConstantKind.Int64Value => sign * e.Constant().Int64Value,
            CelConstantKind.Uint64Value => sign * unchecked((long)e.Constant().Uint64Value),
            _ => null,
        };
    }

    /// <summary>
    /// Whether <paramref name="expr"/> carries the context of an operand of integer division or
    /// of the argument of <c>timestamp()</c> to its operands: arithmetic, and a conditional,
    /// whose branches are the value (<see cref="VisitCallConditional"/> clears the context for
    /// its condition).
    /// </summary>
    private static bool PropagatesIntegerContext(CelExprNode expr) =>
        expr.Kind == CelExprKind.Call
        && expr.Call().Function is ADD or SUBTRACT or MULTIPLY or DIVIDE or MODULO or NEGATE or CONDITIONAL;

    /// <summary>
    /// Whether <paramref name="expr"/> is a JSON value whose CEL type is <c>int</c> or
    /// <c>uint</c>, such as a value of a <c>map&lt;string,int&gt;</c> variable.
    /// </summary>
    private bool IsJsonIntAccess(CelExprNode expr) => IsJsonValueAccess(expr) && IsIntegerType(GetType(expr));

    /// <summary>
    /// Whether <paramref name="expr"/> is a JSON value whose CEL type is <c>uint</c>, such as a
    /// value of a <c>map&lt;string,uint&gt;</c> variable: it may exceed the largest signed 64-bit
    /// integer, and is cast to an exact type wherever it is (<see cref="IDialect.WriteJsonUint"/>;
    /// conformance SPEC.md, "JSON uints").
    /// </summary>
    private bool IsJsonUint(CelExprNode expr) => IsJsonValueAccess(expr) && GetType(expr)?.Kind == CelTypeKind.Uint;

    /// <summary>
    /// Whether <paramref name="expr"/> is a JSON uint (<see cref="IsJsonUint"/>) or uint arithmetic
    /// with one in an operand, at any depth of the arithmetic or of a conditional's branches: its
    /// SQL is of the exact type <see cref="IDialect.WriteJsonUint"/> gives, so integer <c>/</c> of
    /// it takes <see cref="IDialect.JsonUintDivisionOperator"/> (PostgreSQL <c>DIV(a, b)</c> of a
    /// <c>NUMERIC</c>) or is refused (conformance SPEC.md, "JSON uints",
    /// <c>json/json_uint_difference_divided</c>). Memoized by node, so a chain of divisions is
    /// read once.
    /// </summary>
    private bool HasJsonUint(CelExprNode expr)
    {
        if (_hasJsonUint.TryGetValue(expr.Id, out bool known))
        {
            return known;
        }
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        bool result = false;
        if (IsJsonUint(expr))
        {
            result = true;
        }
        else if (expr.Kind == CelExprKind.Call && GetType(expr)?.Kind == CelTypeKind.Uint)
        {
            CelCallNode call = expr.Call();
            if (call.Function is ADD or SUBTRACT or MULTIPLY or DIVIDE or MODULO && call.Args.Count == 2)
            {
                result = HasJsonUint(call.Args[0]) || HasJsonUint(call.Args[1]);
            }
            else if (call.Function == CONDITIONAL)
            {
                result = HasJsonUint(call.Args[1]) || HasJsonUint(call.Args[2]);
            }
        }
        _hasJsonUint[expr.Id] = result;
        return result;
    }

    private readonly Dictionary<long, bool> _hasJsonUint = new();

    /// <summary>Whether <paramref name="expr"/> is a timestamp (or SQL date type) accessor, <c>x.getFullYear()</c>.</summary>
    private static bool IsTimeAccessor(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call || expr.Call().Target == null) return false;
        return expr.Call().Function is TIME_GET_FULL_YEAR or TIME_GET_MONTH or TIME_GET_DATE or TIME_GET_HOURS
            or TIME_GET_MINUTES or TIME_GET_SECONDS or TIME_GET_MILLISECONDS or TIME_GET_DAY_OF_YEAR
            or TIME_GET_DAY_OF_MONTH or TIME_GET_DAY_OF_WEEK;
    }

    /// <summary>
    /// Writes <paramref name="expr"/>, which <see cref="Visit"/> has entered, in an operand of
    /// <c>/</c> between ints, cast to the dialect's integer type, so that the division truncates:
    /// an accessor where accessors are numeric (PostgreSQL's <c>EXTRACT</c> is a <c>numeric</c>,
    /// and <c>EXTRACT(YEAR FROM x) / 100</c> is 20.24 for 2024), and a remainder where
    /// <c>MOD()</c> is a <c>REAL</c> (SQLite, <c>CAST(MOD(7, 4) AS INTEGER) / 2</c>). The cast is
    /// one term, so an accessor written with an operator (<c>EXTRACT(MONTH FROM x) - 1</c>)
    /// needs no parentheses of its own.
    /// </summary>
    private void WriteIntegerAccessor(CelExprNode expr)
    {
        _intDivisionOperand = false;
        _jsonIntCast = false;
        _str.Append("CAST(");
        VisitKind(expr);
        _str.Append(" AS ");
        _dialect.WriteTypeName(_str, "int");
        _str.Append(')');
    }

    // ========================================================================
    // Equality Operators (==, !=) with IS NULL / IS TRUE / IS FALSE handling
    // ========================================================================

    /// <summary>Handles equality/inequality with special cases for NULL, TRUE, FALSE.</summary>
    private void VisitCallEqualityOp(CelExprNode expr)
    {
        // Read before any operand is visited, which overwrites it.
        bool top = _exprAtTop;
        CelCallNode call = expr.Call();
        string fun = call.Function;
        CelExprNode lhs = call.Args[0];
        CelExprNode rhs = call.Args[1];
        bool isEquals = EQUALS == fun;

        // Handle NULL comparisons: IS NULL / IS NOT NULL
        if (IsNullLiteral(rhs))
        {
            VisitMaybeNested(expr, lhs);
            _str.Append(isEquals ? " IS NULL" : " IS NOT NULL");
            return;
        }
        if (IsNullLiteral(lhs))
        {
            VisitMaybeNested(expr, rhs);
            _str.Append(isEquals ? " IS NULL" : " IS NOT NULL");
            return;
        }

        // A dyn JSON value may be JSON null, which CEL compares as null: == is tested for it
        // away from the top, and != everywhere (conformance SPEC.md, "Missing keys and JSON null").
        CelExprNode? value = IsDynJsonValue(lhs) ? lhs : IsDynJsonValue(rhs) ? rhs : null;
        if (value != null)
        {
            CelExprNode other = ReferenceEquals(value, lhs) ? rhs : lhs;
            // Beside another value that can be null, a dyn value or a column, the nulls are
            // compared, wherever the comparison is (suite v0.25.0, Two values that can be null).
            if (IsDynJsonValue(other) || IsNullableColumn(other))
            {
                WriteTwoNullableValues(expr, isEquals, top);
                return;
            }
            if (!isEquals || !top)
            {
                // Beside an operand that is never null but may fail (a value of a map variable,
                // arithmetic, a call, an index), the null branch is taken only where that
                // operand is present: its SQL is NULL only where CEL fails (suite v0.25.0,
                // Beside an operand that may fail).
                Action? present = other.Kind == CelExprKind.Constant ? null : () =>
                {
                    _str.Append(" AND ");
                    VisitMaybeNested(expr, other);
                    _str.Append(" IS NOT NULL");
                };
                if (present != null)
                {
                    // NULL where the other operand fails: a predicate that can fail inside a
                    // Spark filter() (suite v0.26.0).
                    _failureTestsWritten++;
                }
                WriteJsonNullTested(value, isEquals ? "FALSE" : "TRUE", () => WriteEquality(expr, top), present);
                return;
            }
        }
        WriteEquality(expr, top);
    }

    /// <summary>
    /// Writes <c>==</c> or <c>!=</c> of two values that can be null, at least one of them a dyn
    /// JSON value (conformance SPEC.md, "Missing keys and JSON null", Two values that can be
    /// null; suite v0.25.0): with <c>Na</c> and <c>Nb</c> the null tests of the operands (a dyn
    /// value's JSON type test, NULL for a missing key; <c>c IS NULL</c> for a column),
    /// <c>CASE WHEN Na OR Nb THEN Na AND Nb ELSE a = b END</c> and
    /// <c>CASE WHEN Na OR Nb THEN NOT (Na AND Nb) ELSE a != b END</c>, the top included. The
    /// <c>ELSE</c> uses the plain operators: no operand is null there, and one may be missing,
    /// where <c>IS DISTINCT FROM</c> would be true. A dialect that cannot tell a JSON null from a
    /// missing key (OpenSearch) fails in the null test.
    /// </summary>
    private void WriteTwoNullableValues(CelExprNode expr, bool isEquals, bool top)
    {
        CelExprNode lhs = expr.Call().Args[0];
        CelExprNode rhs = expr.Call().Args[1];
        // NULL where a dyn value is missing, as CEL fails there: a predicate that can fail
        // inside a Spark filter() (suite v0.26.0).
        _failureTestsWritten++;
        long savedGroupStart = _groupStartId;
        _groupStartId = -1;
        _str.Append("CASE WHEN ");
        WriteNullTest(lhs);
        _str.Append(" OR ");
        WriteNullTest(rhs);
        _str.Append(isEquals ? " THEN " : " THEN NOT (");
        WriteNullTest(lhs);
        _str.Append(" AND ");
        WriteNullTest(rhs);
        _str.Append(isEquals ? " ELSE " : ") ELSE ");
        bool savedPlain = _plainEquality;
        _plainEquality = true;
        try
        {
            WriteEquality(expr, top);
        }
        finally
        {
            _plainEquality = savedPlain;
        }
        _groupStartId = savedGroupStart;
        _str.Append(" END");

        void WriteNullTest(CelExprNode operand)
        {
            if (IsDynJsonValue(operand))
            {
                WriteJsonNullTest(operand, nullWhenMissing: true);
                return;
            }
            VisitMaybeNested(expr, operand);
            _str.Append(" IS NULL");
        }
    }

    // Set while the ELSE of WriteTwoNullableValues is written: the comparison takes the plain
    // operators, never the null-safe ones (WriteEquality).
    private bool _plainEquality;

    /// <summary>
    /// Writes <c>==</c> or <c>!=</c> of operands neither of which is the null literal;
    /// <paramref name="top"/> says whether it is at the top of the condition.
    /// </summary>
    private void WriteEquality(CelExprNode expr, bool top)
    {
        CelCallNode call = expr.Call();
        CelExprNode lhs = call.Args[0];
        CelExprNode rhs = call.Args[1];
        bool isEquals = EQUALS == call.Function;
        // Read once: the operands below are written with the usual rules.
        bool plain = _plainEquality;
        _plainEquality = false;

        // Where a negation is pushed down (OpenSearch) two columns compared have no form: a
        // missing field on either side cannot be told from a value, NOT name = mark selects a
        // document with neither and name = mark misses it (conformance SPEC.md, "NULL columns",
        // suite v0.26.0). Wherever the comparison is.
        if (_dialect.PushesNegationDown && IsNullableColumn(lhs) && IsNullableColumn(rhs))
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                "comparing two columns that may be missing has no form on " + _dialect.Name.Value());
        }

        // A boolean expression that is not a column, compared with true or false (conformance
        // SPEC.md, "Comparisons with true and false").
        if (WriteBoolLiteralComparison(expr, isEquals, top))
        {
            return;
        }

        // A column compared with a literal, a parameter or another column: != wherever it is,
        // and == away from the top, are null-safe (conformance SPEC.md, "NULL columns"). == of
        // two columns, row fields or elements is null-safe at the top too: CEL's null == null
        // is true (suite v0.27.0).
        if ((!isEquals || !top || _dialect.PushesNegationDown || (IsNullableColumn(lhs) && IsNullableColumn(rhs)))
            && !plain && IsNullSafeComparison(lhs, rhs))
        {
            // Beside an operand CEL may reject, an element's comparison is NULL where that
            // operand fails: CASE WHEN F(e) THEN x <=> e END (conformance SPEC.md,
            // "Comprehensions on Spark"). The dialects that write one have no PushesNegationDown.
            Action? test = ElementFailureTest(expr, lhs, rhs);
            if (test != null)
            {
                _failureTestsWritten++;
                _str.Append("CASE WHEN ");
                test();
                _str.Append(" THEN ");
                WriteNullSafeComparison(expr, isEquals);
                _str.Append(" END");
                return;
            }
            if (WriteNullSafeComparison(expr, isEquals))
            {
                return;
            }
        }

        // Handle boolean comparisons: IS TRUE / IS NOT TRUE / IS FALSE / IS NOT FALSE
        if (IsBoolLiteral(rhs))
        {
            _dialect.WriteBoolComparison(_str, () => VisitMaybeNested(expr, lhs), rhs.Constant().BooleanValue, !isEquals);
            return;
        }
        if (IsBoolLiteral(lhs))
        {
            _dialect.WriteBoolComparison(_str, () => VisitMaybeNested(expr, rhs), lhs.Constant().BooleanValue, !isEquals);
            return;
        }

        // Handle JSON field comparison with numeric cast
        if (IsJSONFieldRequiringCast(lhs, rhs) || IsJSONFieldRequiringCast(rhs, lhs))
        {
            VisitJSONComparisonWithCast(expr, lhs, rhs, isEquals ? "=" : "!=");
            return;
        }

        // Regular equality
        VisitMaybeNested(expr, lhs);
        _str.Append(isEquals ? " = " : " != ");
        VisitMaybeNested(expr, rhs);
    }

    /// <summary>Handles comparison operators (&lt;, &lt;=, &gt;, &gt;=) with numeric cast for JSON fields.</summary>
    private void VisitCallComparisonOp(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        string fun = call.Function;
        CelExprNode lhs = call.Args[0];
        CelExprNode rhs = call.Args[1];
        string sqlOp = REVERSE_BINARY_OP_MAP[fun];

        // Handle JSON field comparison with numeric cast
        if (IsJSONFieldRequiringCast(lhs, rhs) || IsJSONFieldRequiringCast(rhs, lhs))
        {
            VisitJSONComparisonWithCast(expr, lhs, rhs, sqlOp);
            return;
        }

        VisitMaybeNested(expr, lhs);
        _str.Append(' ').Append(sqlOp).Append(' ');
        VisitMaybeNested(expr, rhs);
    }

    /// <summary>Checks if a JSON field access needs a numeric cast for comparison.</summary>
    private bool IsJSONFieldRequiringCast(CelExprNode field, CelExprNode other)
    {
        if (!ShouldUseJSONPath(field)) return false;
        // A JSON number is written as a number by WriteJsonValue wherever it appears.
        if (IsJsonNumber(field)) return false;
        CelTypeRef? otherType = GetType(other);
        return IsNumericType(otherType);
    }

    /// <summary>
    /// Writes a comparison of a JSON value whose CEL type is not a number (dyn) with a number,
    /// with the JSON side in the dialect's numeric form (<see cref="IDialect.WriteJsonNumber"/>).
    /// </summary>
    private void VisitJSONComparisonWithCast(CelExprNode parent, CelExprNode lhs, CelExprNode rhs, string op)
    {
        bool lhsIsJSON = ShouldUseJSONPath(lhs);
        if (lhsIsJSON)
        {
            WriteAsJsonNumber(lhs);
        }
        else
        {
            VisitMaybeNested(parent, lhs);
        }
        _str.Append(' ').Append(op).Append(' ');
        if (!lhsIsJSON && ShouldUseJSONPath(rhs))
        {
            WriteAsJsonNumber(rhs);
        }
        else
        {
            VisitMaybeNested(parent, rhs);
        }
    }

    /// <summary>
    /// Writes a JSON value in the dialect's numeric form. Inside the form the access begins a
    /// group of its own, so it is written bare: the comparison-operand marking is cleared.
    /// </summary>
    private void WriteAsJsonNumber(CelExprNode json)
    {
        long savedId = _comparisonOperandId;
        _comparisonOperandId = -1;
        try
        {
            _dialect.WriteJsonNumber(_str, () => Visit(json));
        }
        finally
        {
            _comparisonOperandId = savedId;
        }
    }

    /// <summary>
    /// True for a JSON access (field or map key) whose CEL type is a number, such as a value of
    /// a <c>map&lt;string,int&gt;</c> JSON variable (conformance SPEC.md, "JSON numbers").
    /// </summary>
    private bool IsJsonNumber(CelExprNode expr)
    {
        if (!IsJsonValueAccess(expr)) return false;
        return IsNumericType(GetType(expr));
    }

    /// <summary>
    /// True for a constant index into a list held in JSON, <c>doc.labels[0]</c>, written as a
    /// step of the JSON path (<see cref="IDialect.WriteJsonListIndex"/>).
    /// </summary>
    private bool IsJsonListIndex(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call || expr.Call().Function != INDEX || expr.Call().Args.Count != 2)
        {
            return false;
        }
        CelExprNode operand = expr.Call().Args[0];
        if (!IsListIndexStep(expr))
        {
            return false;
        }
        // A list under a key (doc.labels), a dyn value under one (a list, since it is indexed by
        // an int), a JSON variable that holds a list (labels), or a repeated JSON column
        // (product.keywords): suite v0.23.0, SPEC.md "JSON lists", An element compared with a value.
        CelTypeRef? type = GetType(operand);
        // A list index below a JSON value too (tree.rows[0][1]): both indexes are steps of the
        // one path, tree->'rows'->0->>1, never an index into the text of the first.
        if (IsJsonKeyStep(operand) || (IsListIndexStep(operand) && IsJsonValueNode(operand)))
        {
            return IsListType(type) || type?.Kind == CelTypeKind.Dyn;
        }
        // The element of a comprehension over a JSON list, read as JSON, indexed: a step of a
        // path from the element (conformance SPEC.md, "Loop elements compared with a value").
        if (operand.Kind == CelExprKind.Ident && IsJSONElementVar(operand.Ident().Name) && type?.Kind == CelTypeKind.Dyn)
        {
            return true;
        }
        return IsJsonVariableList(operand) || IsRepeatedJsonField(operand);
    }

    /// <summary>True for a JSON field access, JSON map-key access (not has()) or JSON list index.</summary>
    private bool IsJsonValueAccess(CelExprNode expr)
    {
        if (IsJsonListIndex(expr))
        {
            return true;
        }
        if (expr.Kind == CelExprKind.Select)
        {
            return !expr.Select().TestOnly && ShouldUseJSONPath(expr);
        }
        if (expr.Kind == CelExprKind.Call && expr.Call().Function == INDEX && expr.Call().Args.Count == 2)
        {
            CelExprNode operand = expr.Call().Args[0];
            return IsMapType(GetType(operand)) && IsStringLiteral(expr.Call().Args[1]) && ShouldUseJSONPath(operand);
        }
        return false;
    }

    /// <summary>
    /// Writes a JSON access through <see cref="WriteJsonAccess"/>, in the dialect's numeric
    /// form when its CEL type is a number.
    /// </summary>
    private void WriteJsonValue(CelExprNode expr, Action write)
    {
        if (_jsonAccessDepth == 0 && ReadsNothing(expr))
        {
            // A read through a literal index no list has is NULL, the forms around it kept
            // (conformance SPEC.md, "JSON key chains", "List indexes that read nothing"); its
            // keys, computed indexes and root are still checked, as the read would be.
            var path = new List<string>();
            CelExprNode root = CollectJsonKeyPath(expr, path, _depth);
            ValidateUnwritten(path.Count == 0 ? null : VisitJsonRoot(root, _depth + path.Count - 1), path);
            _dialect.WriteJsonNothingRead(_str);
            return;
        }
        if (_jsonAccessDepth == 0 && IsNumericType(GetType(expr)))
        {
            long savedId = _comparisonOperandId;
            _comparisonOperandId = -1;
            CelTypeRef? type = GetType(expr);
            try
            {
                if (type!.Kind == CelTypeKind.Uint)
                {
                    // A JSON uint is cast to an exact type wherever it is, one term
                    // (conformance SPEC.md, "JSON uints").
                    _jsonIntCast = false;
                    _dialect.WriteJsonUint(_str, () => WriteJsonAccess(expr, write));
                    return;
                }
                if (_jsonIntCast && IsIntegerType(type))
                {
                    // In integer division or timestamp(): the dialect's integer type, unsigned
                    // for a uint (conformance SPEC.md, "JSON numbers").
                    _jsonIntCast = false;
                    _dialect.WriteJsonInt(_str, () => WriteJsonAccess(expr, write), type!.Kind == CelTypeKind.Uint);
                    return;
                }
                _dialect.WriteJsonNumber(_str, () => WriteJsonAccess(expr, write));
            }
            finally
            {
                _comparisonOperandId = savedId;
            }
            return;
        }
        WriteJsonAccess(expr, write);
    }

    /// <summary>
    /// Visits the element of a membership test (<c>in</c>). On DuckDB a JSON access there is
    /// parenthesised (<c>(page-&gt;&gt;'title') = ANY([...])</c>), as an operand of string
    /// concatenation is; anything else is visited as it is.
    /// </summary>
    private void VisitInElement(CelExprNode elem)
    {
        if (_dialect.JsonAccessNeedsParentheses && IsJsonValueAccess(elem) && !IsJsonNumber(elem))
        {
            VisitJsonOperand(elem, elem, rightOfConcat: false);
            return;
        }
        Visit(elem);
    }

    /// <summary>
    /// Visits an operand of string concatenation or of membership, parenthesising a JSON
    /// access where the dialect needs it: on either side on DuckDB
    /// (<see cref="IDialect.JsonAccessNeedsParentheses"/>), and on the right of <c>||</c> on
    /// PostgreSQL (<see cref="IDialect.JsonAccessNeedsParenthesesAfterConcat"/>).
    /// </summary>
    private void VisitJsonOperand(CelExprNode parent, CelExprNode child, bool rightOfConcat)
    {
        if (!IsJsonValueAccess(child) || IsJsonNumber(child))
        {
            VisitMaybeNested(parent, child);
            return;
        }
        if (_dialect.JsonAccessNeedsParentheses)
        {
            long savedId = _comparisonOperandId;
            bool savedBare = _comparisonOperandBare;
            _comparisonOperandId = child.Id;
            _comparisonOperandBare = false;
            try { Visit(child); }
            finally
            {
                _comparisonOperandId = savedId;
                _comparisonOperandBare = savedBare;
            }
            return;
        }
        if (rightOfConcat && _dialect.JsonAccessNeedsParenthesesAfterConcat)
        {
            _str.Append('(');
            Visit(child);
            _str.Append(')');
            return;
        }
        VisitMaybeNested(parent, child);
    }

    // ========================================================================
    // Add operator (handles string concat and timestamp arithmetic)
    // ========================================================================

    /// <summary>Handles the + operator. Dispatches to string concat, timestamp arithmetic, or regular add.</summary>
    private void VisitCallAdd(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode lhs = call.Args[0];
        CelExprNode rhs = call.Args[1];

        CelTypeRef? lhsType = GetType(lhs);
        CelTypeRef? rhsType = GetType(rhs);

        // String concatenation. CEL adds a string only to a string, so a dyn operand beside a
        // string (an element of a list read from JSON, y + "!") is a string too.
        if ((IsStringType(lhsType) && (IsStringType(rhsType) || IsDynType(rhsType)))
            || (IsDynType(lhsType) && IsStringType(rhsType)))
        {
            _dialect.WriteStringConcat(_str,
                    () => VisitJsonOperand(expr, lhs, rightOfConcat: false),
                    () => VisitJsonOperand(expr, rhs, rightOfConcat: true));
            return;
        }

        // Timestamp + duration
        if (IsTimestampType(lhsType) && IsDurationType(rhsType))
        {
            CallTimestampOperation(lhs, rhs, "+");
            return;
        }

        // Duration + timestamp
        if (IsDurationType(lhsType) && IsTimestampType(rhsType))
        {
            CallTimestampOperation(rhs, lhs, "+");
            return;
        }

        // A date, time, datetime or timestamp + interval (SqlTypes)
        if ((SqlTypes.IsDateOrTime(lhsType) || IsTimestampType(lhsType)) && SqlTypes.IsInterval(rhsType))
        {
            CallDateIntervalOperation(expr, "+");
            return;
        }

        // List concatenation: || on arrays, JSON_MERGE_PRESERVE on MySQL. A dyn JSON list (a
        // JSON variable that holds one) beside a list is a list too.
        if ((IsListType(lhsType) && IsListType(rhsType))
            || (IsListType(lhsType) && IsJsonVariableList(rhs)) || (IsJsonVariableList(lhs) && IsListType(rhsType)))
        {
            WriteListConcat(expr, lhs, rhs);
            return;
        }

        // Regular arithmetic addition
        VisitCallBinary(expr);
    }

    /// <summary>
    /// Writes the list concatenation <c>lhs + rhs</c> (conformance SPEC.md, "NULL lists in a
    /// concatenation"). An empty literal operand is left out, <c>l + []</c> being <c>l</c>. Where
    /// <see cref="IDialect.ConcatenationTakesNullAsEmpty"/> (PostgreSQL, whose <c>||</c> takes a
    /// NULL array as an empty one) it is <c>CASE WHEN T(a) AND T(b) THEN a || b END</c>, <c>T</c>
    /// the NULL test of <see cref="NullTest"/>, unless neither operand has one or a guarded
    /// concatenation around it tests its operands already (<see cref="_guardedConcatOperands"/>).
    /// </summary>
    private void WriteListConcat(CelExprNode expr, CelExprNode lhs, CelExprNode rhs)
    {
        if (IsEmptyList(rhs))
        {
            VisitMaybeNested(expr, lhs);
            return;
        }
        if (IsEmptyList(lhs))
        {
            VisitMaybeNested(expr, rhs);
            return;
        }
        Action? test = _dialect.ConcatenationTakesNullAsEmpty && !_guardedConcatOperands.Contains(expr.Id)
            ? NullTest(expr) : null;
        void WriteConcat() => _dialect.WriteListConcat(_str,
            () => VisitListConcatOperand(expr, lhs),
            () => VisitListConcatOperand(expr, rhs));
        if (test == null)
        {
            WriteConcat();
            return;
        }
        // The operands' own concatenations (an empty literal operand of theirs left out) are
        // covered by this test while it is written; a node written again elsewhere (a split of a
        // join writes its string more than once) is guarded again there.
        var covered = new List<long>();
        foreach (CelExprNode operand in new[] { WithoutEmptyListOperands(lhs), WithoutEmptyListOperands(rhs) })
        {
            if (operand.Kind == CelExprKind.Call && operand.Call().Function == ADD && _guardedConcatOperands.Add(operand.Id))
            {
                covered.Add(operand.Id);
            }
        }
        try
        {
            _str.Append("CASE WHEN ");
            test();
            _str.Append(" THEN ");
            WriteConcat();
            _str.Append(" END");
        }
        finally
        {
            foreach (long id in covered)
            {
                _guardedConcatOperands.Remove(id);
            }
        }
    }

    /// <summary>
    /// <paramref name="expr"/> with every empty literal operand of list concatenation left out, as
    /// <see cref="WriteListConcat"/> leaves it out: <c>l + []</c> is <c>l</c>, <c>[] + []</c> is
    /// <c>[]</c>.
    /// </summary>
    private CelExprNode WithoutEmptyListOperands(CelExprNode expr)
    {
        CelExprNode cur = expr;
        while (cur.Kind == CelExprKind.Call && cur.Call().Function == ADD && cur.Call().Args.Count == 2
            && IsListType(GetType(cur)))
        {
            if (IsEmptyList(cur.Call().Args[1]))
            {
                cur = cur.Call().Args[0];
            }
            else if (IsEmptyList(cur.Call().Args[0]))
            {
                cur = cur.Call().Args[1];
            }
            else
            {
                break;
            }
        }
        return cur;
    }

    /// <summary>
    /// Visits an operand of list concatenation. Where
    /// <see cref="IDialect.GuardsConcatenationAggregates"/> (MySQL, DuckDB), a <c>map()</c> or
    /// <c>filter()</c> operand, or such a branch of a conditional operand, is guarded in place
    /// (<see cref="WriteGuardedConcatOperand"/>). Where <see cref="IDialect.ListConcatIsFunction"/>
    /// (MySQL's <c>JSON_MERGE_PRESERVE</c>) an operand is an argument, written without
    /// parentheses of its own.
    /// </summary>
    private void VisitListConcatOperand(CelExprNode expr, CelExprNode operand)
    {
        // An operand that is itself a concatenation with an empty literal is the other operand
        // (WithoutEmptyListOperands), so that a built list there is guarded as an operand.
        operand = WithoutEmptyListOperands(operand);
        if (_dialect.GuardsConcatenationAggregates && ContainsAggregateBranch(operand))
        {
            WriteGuardedConcatOperand(operand);
            return;
        }
        if (_dialect.SupportsNativeArrays && IsJsonHeldList(operand))
        {
            // A list held in JSON beside a native list is converted to the native list first:
            // PostgreSQL has no jsonb || text[]. A list of strings (or of dyn, a repeated JSON
            // column) is read as text, as a comprehension over it reads it, and a list of
            // numbers whose element type is declared as a native array of that type (suite
            // v0.23.0). A JSON list whose type says nothing of its elements (a dyn variable) has
            // no type for a native array (conformance SPEC.md, "JSON lists"), and nor has a
            // repeated JSON column with no element type (suite v0.24.0). On DuckDB a converted
            // list read from a JSON key is in parentheses as an operand of ||; a repeated
            // column is not (CAST(product.codes AS BIGINT[]) || [1], suite v0.24.0).
            bool parens = _dialect.JsonAccessNeedsParentheses && !IsRepeatedJsonField(operand);
            if (parens) _str.Append('(');
            WriteJsonListAsNativeArray(operand);
            if (parens) _str.Append(')');
            return;
        }
        if (_dialect.ListConcatIsFunction)
        {
            Visit(operand);
            return;
        }
        VisitMaybeNested(expr, operand);
    }

    /// <summary>
    /// Writes <paramref name="list"/>, a list held in JSON (<see cref="IsJsonHeldList"/>), as a
    /// native array where <see cref="IDialect.SupportsNativeArrays"/>: a list of strings or of
    /// <c>dyn</c> by <see cref="IDialect.WriteJsonListAsArray"/>, a list of ints or doubles by
    /// <see cref="IDialect.WriteJsonNumberListAsArray"/> (conformance SPEC.md, "JSON lists",
    /// JSON lists of numbers). Any other list, and a <c>dyn</c> value that is not typed a list,
    /// fails with "Unsupported dialect feature".
    /// </summary>
    private void WriteJsonListAsNativeArray(CelExprNode list)
    {
        CelTypeKind? elem = JsonListElementKind(list);
        switch (elem)
        {
            case CelTypeKind.String or CelTypeKind.Dyn:
                _dialect.WriteJsonListAsArray(_str, IsJsonbSource(list), () => VisitJSONArray(list));
                return;
            case CelTypeKind.Int or CelTypeKind.Double:
                _dialect.WriteJsonNumberListAsArray(_str, IsJsonbSource(list), () => VisitJSONArray(list),
                    isDouble: elem == CelTypeKind.Double);
                return;
            default:
                throw UnsupportedFeature("the concatenation of a list held in JSON whose element type is not a string "
                    + "or a declared number is not supported by the " + _dialect.Name.Value() + " dialect");
        }
    }

    /// <summary>
    /// Whether <paramref name="list"/> is a list of ints or doubles held in JSON whose element
    /// type is declared, read as a native array of that type where
    /// <see cref="IDialect.SupportsNativeArrays"/> (<see cref="WriteJsonListAsNativeArray"/>).
    /// </summary>
    private bool IsJsonNumberList(CelExprNode list) =>
        JsonListElementKind(list) is CelTypeKind.Int or CelTypeKind.Double;

    /// <summary>
    /// The kind of an element of <paramref name="list"/>, a list held in JSON: its CEL element
    /// type, unless that is <c>dyn</c> and the list is a repeated JSON column, whose schema
    /// <c>element_type</c> then says (suite v0.24.0): an int type (<c>bigint</c>) is
    /// <see cref="CelTypeKind.Int"/>, a double type <see cref="CelTypeKind.Double"/>, the text
    /// family <see cref="CelTypeKind.String"/>, a JSON element <see cref="CelTypeKind.Dyn"/>
    /// (read as text, as before), and a column with no element type null: nothing says what its
    /// elements are, as for a <c>dyn</c> variable, so it has no native array.
    /// </summary>
    private CelTypeKind? JsonListElementKind(CelExprNode list)
    {
        CelTypeRef? type = GetType(list);
        CelTypeKind? elem = IsListType(type) && type!.HasElemType ? type.ElemType?.Kind : null;
        if (elem != CelTypeKind.Dyn || !IsRepeatedJsonField(list))
        {
            return elem;
        }
        TableAndField? tf = GetTableAndFieldFromSelectChain(list);
        FieldSchema? field = tf != null ? FindFieldSchema(tf.Table, tf.Field) : null;
        string declared = (field?.ElementType ?? "").Trim().ToLowerInvariant();
        int paren = declared.IndexOf('(');
        declared = (paren >= 0 ? declared[..paren] : declared).Trim();
        return declared switch
        {
            "" => null,
            "bigint" or "integer" or "int" or "smallint" or "int2" or "int4" or "int8" or "int64" => CelTypeKind.Int,
            "double precision" or "double" or "float" or "float4" or "float8" or "float64" or "real" => CelTypeKind.Double,
            _ when SchemaTypes.IsTextFamily(declared) => CelTypeKind.String,
            _ => CelTypeKind.Dyn,
        };
    }

    /// <summary>
    /// Whether <paramref name="list"/> is a list held in JSON: a repeated JSON column of a
    /// row-typed variable (<c>product.notes</c>) or a list read from a JSON key (<c>doc.labels</c>).
    /// </summary>
    private bool IsJsonHeldList(CelExprNode list) =>
        IsJsonVariableList(list)
        || (IsListType(GetType(list))
            && (IsRepeatedJsonField(list) || (list.Kind == CelExprKind.Select && !list.Select().TestOnly && ShouldUseJSONPath(list))));

    /// <summary>
    /// Whether <paramref name="operand"/> is a <c>map()</c>/<c>filter()</c>, or a conditional with
    /// one as a branch (at any depth of conditionals).
    /// </summary>
    private bool ContainsAggregateBranch(CelExprNode operand)
    {
        while (true)
        {
            operand = WithoutEmptyListOperands(operand);
            if (MapOrFilterSource(operand) != null)
            {
                return true;
            }
            if (operand.Kind != CelExprKind.Call || operand.Call().Function != CONDITIONAL)
            {
                return false;
            }
            if (ContainsAggregateBranch(operand.Call().Args[1]))
            {
                return true;
            }
            operand = operand.Call().Args[2];
        }
    }

    /// <summary>
    /// Writes a concatenation operand that <see cref="ContainsAggregateBranch"/>: a
    /// <c>map()</c>/<c>filter()</c> guarded in place, <c>CASE WHEN T(r) THEN &lt;form&gt; END</c>,
    /// <c>r</c> its source list, as its subquery over a NULL list gives an empty list; where
    /// <see cref="IDialect.EmptyListComprehensionIsNull"/> (MySQL's <c>JSON_ARRAYAGG</c>) its form
    /// is <c>COALESCE(&lt;result&gt;, JSON_ARRAY())</c>, so that an empty result is <c>[]</c>. A
    /// conditional is written with its branches written so, in parentheses unless the
    /// concatenation is a function; it counts one level toward the depth limit, as visiting it
    /// would.
    /// </summary>
    private void WriteGuardedConcatOperand(CelExprNode operand)
    {
        operand = WithoutEmptyListOperands(operand);
        CelExprNode? source = MapOrFilterSource(operand);
        if (source != null)
        {
            Action? test = NullTest(source);
            if (test != null)
            {
                _str.Append("CASE WHEN ");
                test();
                _str.Append(" THEN ");
            }
            if (_dialect.EmptyListComprehensionIsNull)
            {
                _str.Append("COALESCE(");
                Visit(operand);
                _str.Append(", ");
                _dialect.WriteArrayLiteralOpen(_str);
                _dialect.WriteArrayLiteralClose(_str);
                _str.Append(')');
            }
            else
            {
                Visit(operand);
            }
            if (test != null)
            {
                _str.Append(" END");
            }
            return;
        }
        if (operand.Kind != CelExprKind.Call || operand.Call().Function != CONDITIONAL)
        {
            Visit(operand);
            return;
        }
        CelCallNode call = operand.Call();
        bool parens = !_dialect.ListConcatIsFunction;
        bool value = _dialect.ExistsAsFieldPredicate;
        _depth++;
        if (value) _searchValueDepth++;
        try
        {
            CheckLimits();
            if (parens) _str.Append('(');
            _str.Append("CASE ");
            VisitPredicate(call.Args[0]);
            _str.Append(" WHEN TRUE THEN ");
            WriteGuardedConcatOperand(call.Args[1]);
            _str.Append(" WHEN FALSE THEN ");
            WriteGuardedConcatOperand(call.Args[2]);
            _str.Append(" END");
            if (parens) _str.Append(')');
        }
        finally
        {
            if (value) _searchValueDepth--;
            _depth--;
        }
    }

    /// <summary>
    /// The NULL test <c>T(l)</c> of the list <paramref name="list"/>, a condition TRUE where it
    /// is not NULL in CEL and NULL or FALSE where it is, or null where it has none (conformance
    /// SPEC.md, "NULL lists in a concatenation"): none for a literal; <c>&lt;l&gt; IS NOT NULL</c>
    /// for a list that may be NULL (<see cref="GuardsNullableList"/>: a list column where the
    /// dialect's lists may be NULL, a list field of a row-typed variable, a list read from a JSON
    /// key, a split); <c>T(r)</c> for <c>map()</c> or <c>filter()</c> of <c>r</c>;
    /// <c>T(a) AND T(b)</c> for <c>a + b</c>, leaving out an operand with none; for
    /// <c>c ? a : b</c>, <c>c IS NOT NULL</c> when neither branch has a test, otherwise
    /// <c>CASE c WHEN TRUE THEN T(a) WHEN FALSE THEN T(b) END</c> with <c>TRUE</c> for a branch
    /// that has none. Each node is read once, so the test is linear in the size of the list's
    /// expression; a conditional counts one level toward the depth limit when written.
    /// </summary>
    private Action? NullTest(CelExprNode list)
    {
        if (list.Kind == CelExprKind.List)
        {
            return null;
        }
        if (MapOrFilterSource(list) is { } source)
        {
            return NullTest(source);
        }
        if (list.Kind == CelExprKind.Call && list.Call().Function == ADD && list.Call().Args.Count == 2
            && IsListType(GetType(list)))
        {
            Action? a = NullTest(list.Call().Args[0]);
            Action? b = NullTest(list.Call().Args[1]);
            if (a == null || b == null)
            {
                return a ?? b;
            }
            return () =>
            {
                a();
                _str.Append(" AND ");
                b();
            };
        }
        if (list.Kind == CelExprKind.Call && list.Call().Function == CONDITIONAL)
        {
            CelExprNode condition = list.Call().Args[0];
            Action? a = NullTest(list.Call().Args[1]);
            Action? b = NullTest(list.Call().Args[2]);
            return () =>
            {
                bool value = _dialect.ExistsAsFieldPredicate;
                _depth++;
                if (value) _searchValueDepth++;
                try
                {
                    CheckLimits();
                    if (a == null && b == null)
                    {
                        bool parens = !HasNoFailureTest(condition);
                        if (parens) _str.Append('(');
                        VisitPredicate(condition);
                        if (parens) _str.Append(')');
                        _str.Append(" IS NOT NULL");
                        return;
                    }
                    _str.Append("CASE ");
                    VisitPredicate(condition);
                    _str.Append(" WHEN TRUE THEN ");
                    if (a == null) _str.Append("TRUE"); else a();
                    _str.Append(" WHEN FALSE THEN ");
                    if (b == null) _str.Append("TRUE"); else b();
                    _str.Append(" END");
                }
                finally
                {
                    if (value) _searchValueDepth--;
                    _depth--;
                }
            };
        }
        if (GuardsNullableList(list))
        {
            return () => WriteNullableListTest(list);
        }
        return null;
    }

    /// <summary>
    /// Writes <c>&lt;list&gt; IS NOT NULL</c> for a list that <see cref="GuardsNullableList"/>: a
    /// list read from a JSON key is tested as JSON (<c>product.metadata-&gt;'labels'</c>), as a
    /// comprehension reads it; any other as it is written.
    /// </summary>
    private void WriteNullableListTest(CelExprNode list)
    {
        if (IsJsonKeyList(list))
        {
            VisitJSONArray(list);
        }
        else
        {
            Visit(list);
        }
        _str.Append(" IS NOT NULL");
    }

    /// <summary>Handles the - operator. Dispatches to timestamp arithmetic or regular subtract.</summary>
    private void VisitCallSubtract(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode lhs = call.Args[0];
        CelExprNode rhs = call.Args[1];

        CelTypeRef? lhsType = GetType(lhs);
        CelTypeRef? rhsType = GetType(rhs);

        // Timestamp - duration
        if (IsTimestampType(lhsType) && IsDurationType(rhsType))
        {
            CallTimestampOperation(lhs, rhs, "-");
            return;
        }

        // A date, time, datetime or timestamp - interval (SqlTypes)
        if ((SqlTypes.IsDateOrTime(lhsType) || IsTimestampType(lhsType)) && SqlTypes.IsInterval(rhsType))
        {
            CallDateIntervalOperation(expr, "-");
            return;
        }

        // Regular arithmetic subtraction
        VisitCallBinary(expr);
    }

    // ========================================================================
    // Conditional (ternary) operator
    // ========================================================================

    /// <summary>
    /// Converts CEL ternary <c>c ? a : b</c> to SQL <c>CASE c WHEN TRUE THEN a WHEN FALSE THEN b
    /// END</c> on every dialect (conformance SPEC.md, "Conditionals"). CEL fails where
    /// <c>c</c> fails or is null, and the simple <c>CASE</c> is NULL there, where
    /// <c>CASE WHEN c THEN a ELSE b END</c> would take the <c>ELSE</c>. <c>c</c> is written once,
    /// as a condition below the top: a dyn JSON value compared with <c>==</c> is tested for JSON
    /// null, DuckDB parenthesizes a JSON access in it, and MySQL compares an any-of with
    /// <c>TRUE</c>.
    /// </summary>
    private void VisitCallConditional(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode condition = call.Args[0];
        CelExprNode trueExpr = call.Args[1];
        CelExprNode falseExpr = call.Args[2];

        _str.Append("CASE ");
        bool savedJsonIntCast = _jsonIntCast;
        bool savedIntDivisionOperand = _intDivisionOperand;
        _jsonIntCast = false;
        _intDivisionOperand = false;
        VisitPredicate(condition);
        _jsonIntCast = savedJsonIntCast;
        _intDivisionOperand = savedIntDivisionOperand;
        _str.Append(" WHEN TRUE THEN ");
        WriteConditionalBranch(trueExpr, falseExpr);
        _str.Append(" WHEN FALSE THEN ");
        WriteConditionalBranch(falseExpr, trueExpr);
        _str.Append(" END");
    }

    /// <summary>
    /// Writes <paramref name="branch"/>, one branch of a conditional whose other branch is
    /// <paramref name="other"/>. Where the branches of a <c>CASE</c> must have one type
    /// (<see cref="IDialect.UniformCaseTypes"/>), an integer literal next to a branch that is
    /// not one is cast to the dialect's int: <c>CAST(100 AS LONG)</c> on OpenSearch
    /// (conformance SPEC.md, "Conditionals", Branch types on OpenSearch).
    /// </summary>
    private void WriteConditionalBranch(CelExprNode branch, CelExprNode other)
    {
        if (IsEmptyList(branch) && !IsEmptyList(other))
        {
            // An empty list beside a branch that is not one takes that branch's type: PostgreSQL
            // '{}', which ARRAY[] cannot (conformance SPEC.md, "NULL lists in a concatenation",
            // arrays/size_concatenation_nested_conditional_empty_branch).
            _dialect.WriteUntypedEmptyArray(_str);
            return;
        }
        if (!_dialect.UniformCaseTypes || !IsIntLiteral(branch) || IsIntLiteral(other))
        {
            Visit(branch);
            return;
        }
        _str.Append("CAST(");
        Visit(branch);
        _str.Append(" AS ");
        _dialect.WriteTypeName(_str, "int");
        _str.Append(')');
    }

    /// <summary>Whether <paramref name="expr"/> is an int or uint literal.</summary>
    private static bool IsIntLiteral(CelExprNode expr) =>
        expr.Kind == CelExprKind.Constant
        && expr.Constant().Kind is CelConstantKind.Int64Value or CelConstantKind.Uint64Value;

    // ========================================================================
    // Unary Operators
    // ========================================================================

    /// <summary>Converts CEL logical not <c>!x</c> to SQL <c>NOT x</c>.</summary>
    private void VisitCallUnary(CelExprNode expr)
    {
        // Only the operand of a NOT at the top is under NOT for an any-of (VisitComprehension):
        // below the top, NOT NOT (TRUE IN (...)) is FALSE IN to MySQL's optimizer, which
        // selects nothing. Read before the operand is visited, which overwrites it.
        bool top = _exprAtTop;
        CelCallNode call = expr.Call();
        CelExprNode arg = call.Args[0];
        if (_dialect.PushesNegationDown)
        {
            VisitNegated(arg, _andOperands.Contains(expr.Id));
            return;
        }
        _str.Append("NOT ");
        if ((arg.Kind == CelExprKind.Select && arg.Select().TestOnly) || IsDynMembership(arg))
        {
            // has() and membership in a dyn value: a form that is a CASE (the guarded form) is in
            // parentheses, NOT (CASE ... END); the others are a single term or a comparison, which
            // NOT takes bare (Spark's NOT map_contains_key(...)).
            int start = _str.Length;
            long savedStart = _groupStartId;
            _groupStartId = arg.Id;
            _nextUnderNot = top;
            Visit(arg);
            _nextUnderNot = false;
            _groupStartId = savedStart;
            // A value sought that is not a string literal is in parentheses on Spark too,
            // NOT (map_contains_key(M, concat(name, 'x'))) (conformance SPEC.md, "A value sought
            // that is not a string literal").
            bool soughtValue = IsDynMembership(arg) && !IsStringLiteral(arg.Call().Args[0]);
            if (soughtValue || (_str.Length - start > 5 && _str.ToString(start, 5) == "CASE "))
            {
                _str.Insert(start, '(');
                _str.Append(')');
            }
            return;
        }
        if (!NotOperandIsCase(arg))
        {
            _nextUnderNot = top;
            VisitPredicateOperand(expr, arg);
            _nextUnderNot = false;
            return;
        }
        // A CASE or an any-of, which NOT takes in parentheses: NOT (CASE WHEN ... END).
        _str.Append('(');
        long savedGroupStart = _groupStartId;
        _groupStartId = arg.Id;
        _nextUnderNot = top;
        VisitPredicateOperand(expr, arg);
        _nextUnderNot = false;
        _groupStartId = savedGroupStart;
        _str.Append(')');
    }

    /// <summary>
    /// Converts CEL negation <c>-x</c> to SQL by <see cref="IDialect.WriteUnaryMinus"/>: <c>-x</c>,
    /// or <c>0 - x</c> on OpenSearch. A negative number literal is a constant, never a negation.
    /// </summary>
    private void VisitCallNegate(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode arg = call.Args[0];
        _dialect.WriteUnaryMinus(_str, () =>
        {
            if (IsJsonValueAccess(arg) && !IsJsonNumber(arg))
            {
                // A JSON value whose CEL type is dyn: CEL negates only a number, so it is one.
                _str.Append('(');
                WriteAsJsonNumber(arg);
                _str.Append(')');
                return;
            }
            VisitMaybeNested(expr, arg);
        });
    }

    // ========================================================================
    // Negation pushed down to the leaves (IDialect.PushesNegationDown)
    // ========================================================================

    /// <summary>The operator of the negation of each comparison.</summary>
    private static readonly IReadOnlyDictionary<string, string> INVERSE_COMPARISONS = new Dictionary<string, string>
    {
        [EQUALS] = NOT_EQUALS, [NOT_EQUALS] = EQUALS,
        [LESS] = GREATER_EQUALS, [GREATER_EQUALS] = LESS,
        [GREATER] = LESS_EQUALS, [LESS_EQUALS] = GREATER,
    };

    /// <summary>The operator of each comparison with its operands swapped.</summary>
    private static readonly IReadOnlyDictionary<string, string> MIRRORED_COMPARISONS = new Dictionary<string, string>
    {
        [EQUALS] = EQUALS, [LESS] = GREATER, [GREATER] = LESS,
        [LESS_EQUALS] = GREATER_EQUALS, [GREATER_EQUALS] = LESS_EQUALS,
    };

    private static ConversionException UnsupportedFeature(string details) =>
        ConversionException.Of(ErrorMessages.UnsupportedDialectFeature, details);

    /// <summary>
    /// Writes the negation of the predicate <paramref name="expr"/> where the dialect
    /// <see cref="IDialect.PushesNegationDown"/>: De Morgan's laws for <c>AND</c> and <c>OR</c>,
    /// the inverse operator for a comparison, and the negated form of the other leaves it knows
    /// (conformance SPEC.md, "OpenSearch", "Negation"). <paramref name="inAnd"/> is true when
    /// the result is an operand of <c>AND</c>, where a disjunction is put in parentheses.
    /// Anything else fails with "Unsupported dialect feature".
    /// </summary>
    private void VisitNegated(CelExprNode expr, bool inAnd)
    {
        _depth++;
        try
        {
            if (_depth > _maxDepth)
            {
                throw ConversionException.Of(ErrorMessages.ConversionFailed,
                    "maximum recursion depth " + _maxDepth + " exceeded");
            }
            WriteNegated(expr, inAnd);
        }
        finally
        {
            _depth--;
        }
    }

    private void WriteNegated(CelExprNode expr, bool inAnd)
    {
        if (IsBoolLiteral(expr))
        {
            if (_foldedInElements.TryGetValue(expr.Id, out CelExprNode? elem) && IsJsonValueAccess(elem))
            {
                // !(x in []), x a JSON value: CEL fails where x is missing, and is true
                // elsewhere. A value of a map<K, V> variable is indexed, and x IS NOT NULL
                // selects it; a dyn value may be a JSON null, which is not (conformance SPEC.md,
                // "Missing keys and JSON null").
                if (IsDynJsonValue(elem))
                {
                    throw UnsupportedJsonNull();
                }
                Visit(elem);
                _str.Append(" IS NOT NULL");
                return;
            }
            // A constant condition is negated as the other constant.
            _dialect.WriteConstantCondition(_str, !expr.Constant().BooleanValue);
            return;
        }
        if (IsBooleanField(expr))
        {
            _dialect.WriteBoolComparison(_str, () => Visit(expr), false, false);
            return;
        }
        if (expr.Kind == CelExprKind.Comprehension)
        {
            VisitComprehension(expr, negated: true);
            return;
        }
        if (expr.Kind == CelExprKind.Call)
        {
            CelCallNode call = expr.Call();
            switch (call.Function)
            {
                case NOT_STRICTLY_FALSE:
                    WriteNegated(call.Args[0], inAnd);
                    return;
                case LOGICAL_NOT:
                {
                    // NOT NOT a is a.
                    CelExprNode operand = call.Args[0];
                    bool parens = inAnd && operand.Kind == CelExprKind.Call && operand.Call().Function == LOGICAL_OR;
                    if (parens) _str.Append('(');
                    VisitPredicate(operand);
                    if (parens) _str.Append(')');
                    return;
                }
                case LOGICAL_AND:
                    // NOT (a AND b) is NOT a OR NOT b.
                    if (inAnd) _str.Append('(');
                    VisitNegated(call.Args[0], false);
                    _str.Append(" OR ");
                    VisitNegated(call.Args[1], false);
                    if (inAnd) _str.Append(')');
                    return;
                case LOGICAL_OR:
                    // NOT (a OR b) is NOT a AND NOT b.
                    VisitNegated(call.Args[0], true);
                    _str.Append(" AND ");
                    VisitNegated(call.Args[1], true);
                    return;
                case EQUALS:
                case NOT_EQUALS:
                case LESS:
                case LESS_EQUALS:
                case GREATER:
                case GREATER_EQUALS:
                    // The comparison with the inverse operator; the same node id otherwise, so
                    // its operands keep their types.
                    Visit(expr.WithFunction(INVERSE_COMPARISONS[call.Function]));
                    return;
                case IN:
                case OLD_IN:
                    WriteNegatedIn(expr);
                    return;
                case CONTAINS:
                    CallContains(expr, negated: true);
                    return;
                case STARTS_WITH:
                    CallStartsWith(expr, negated: true);
                    return;
                case ENDS_WITH:
                    CallEndsWith(expr, negated: true);
                    return;
                case MATCHES:
                    CallMatches(expr, negated: true);
                    return;
            }
        }
        throw UnsupportedFeature("the " + _dialect.Name.Value() + " dialect pushes NOT down to the leaves of its "
            + "operand and has no negated form of this one");
    }

    /// <summary>
    /// Writes <c>!(x in [a, b])</c> as <c>x != a AND x != b</c>, and for a column <c>x</c> as
    /// <c>NOT x = a AND NOT x = b</c>: a negated membership test against
    /// a non-empty list literal of numbers or strings only.
    /// </summary>
    private void WriteNegatedIn(CelExprNode inExpr)
    {
        CelExprNode elem = inExpr.Call().Args[0];
        CelExprNode collection = inExpr.Call().Args[1];
        if (IsDynJsonValue(elem))
        {
            // in below the top: a JSON null cannot be told from a missing key.
            throw UnsupportedJsonNull();
        }
        if (collection.Kind != CelExprKind.List || collection.List().Elements.Count == 0
            || !collection.List().Elements.All(IsNumberOrStringLiteral))
        {
            throw UnsupportedFeature("a negated membership test needs a non-empty list literal of numbers "
                + "or strings on the " + _dialect.Name.Value() + " dialect");
        }
        IReadOnlyList<CelExprNode> elements = collection.List().Elements;
        // A column: NOT x = a, which like CEL's null != a selects a document with no x
        // (conformance SPEC.md, "NULL columns"). A JSON value, on which CEL fails where it is
        // missing: x != a.
        bool column = IsNullableColumn(elem);
        for (int i = 0; i < elements.Count; i++)
        {
            if (i > 0) _str.Append(" AND ");
            if (column) _str.Append("NOT ");
            VisitInElement(elem);
            _str.Append(column ? " = " : " != ");
            Visit(elements[i]);
        }
    }

    /// <summary>Whether <paramref name="expr"/> is a string, int, uint or double literal.</summary>
    private static bool IsNumberOrStringLiteral(CelExprNode expr) =>
        expr.Kind == CelExprKind.Constant && expr.Constant().Kind is CelConstantKind.StringValue
            or CelConstantKind.Int64Value or CelConstantKind.Uint64Value or CelConstantKind.DoubleValue;

    // ========================================================================
    // Index Operator (array[i] and map["key"])
    // ========================================================================

    /// <summary>
    /// Handles the index operator: arr[i] or map["key"].
    /// Routes to list index or map index based on the operand type.
    /// </summary>
    private void VisitCallIndex(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode operand = call.Args[0];
        CelExprNode index = call.Args[1];

        CelTypeRef? operandType = GetType(operand);

        if (IsListType(operandType))
        {
            VisitCallListIndex(expr, operand, index);
        }
        else if (IsMapType(operandType))
        {
            VisitCallMapIndex(expr, operand, index);
        }
        else
        {
            // A string key of a JSON value whose type is dyn (product.metadata["specs"]).
            if (IsJsonKeyStep(expr))
            {
                WriteJsonValue(expr, () => VisitJSONSelect(expr));
                return;
            }
            // Check for JSON array access
            if (IsJsonListIndex(expr))
            {
                VisitCallListIndex(expr, operand, index);
                return;
            }
            if (ShouldUseJSONPath(operand))
            {
                // JSON array: operand->index
                CheckConstantListIndex(index);
                WriteJsonAccess(expr, () => WriteJsonArrayIndex(operand, index));
                return;
            }
            // Default: treat as list index
            VisitCallListIndex(expr, operand, index);
        }
    }

    /// <summary>
    /// Writes the list being indexed: in parentheses if it is an operator expression
    /// (<c>(a || b)[1]</c>), on every dialect, as the Go library does, and, where
    /// <see cref="IDialect.ParenthesizesListIndexOperand"/> (PostgreSQL), if it is anything but a
    /// variable or a field: <c>string_list[1]</c> but <c>(ARRAY[1, 2, 3])[1]</c>
    /// (conformance arrays/list_var_index, arrays/list_index_literal). A list written as a
    /// <c>CASE</c>, as a split with a limit is, is parenthesized on every dialect:
    /// <c>(CASE ... END)[2]</c> (conformance SPEC.md, "Splitting a string").
    /// </summary>
    private void VisitListIndexOperand(CelExprNode operand)
    {
        bool op = operand.Kind == CelExprKind.Call && operand.Call().Function != INDEX
            && IsBinaryOrTernaryOperator(operand.Call().Function);
        // An index into an element of a list of lists follows the first: on PostgreSQL
        // (ARRAY[ARRAY['a']])[1][1], since (ARRAY[ARRAY['a']])[1] of a two-dimensional array is
        // NULL (conformance SPEC.md, "Lists of lists").
        bool chained = operand.Kind == CelExprKind.Call && operand.Call().Function == INDEX
            && operand.Call().Args.Count == 2 && IsListType(GetType(operand.Call().Args[0]));
        bool parens = op || (_dialect.ParenthesizesListIndexOperand && !chained
            && operand.Kind != CelExprKind.Ident && operand.Kind != CelExprKind.Select);
        if (!parens)
        {
            int start = _str.Length;
            Visit(operand);
            if (_str.Length - start > 5 && _str.ToString(start, 5) == "CASE ")
            {
                _str.Insert(start, '(');
                _str.Append(')');
            }
            return;
        }
        _str.Append('(');
        Visit(operand);
        _str.Append(')');
    }

    /// <summary>
    /// Writes a list (array) index expression. Uses dialect-specific 0-to-1 index conversion.
    /// </summary>
    private void VisitCallListIndex(CelExprNode expr, CelExprNode operand, CelExprNode index)
    {
        if (IsJsonListIndex(expr))
        {
            // An index into a list held in JSON is a step of the path, read as text:
            // doc->'labels'->>0, labels->>0 for a JSON variable, product.keywords->>0 for a
            // repeated JSON column (conformance SPEC.md, "JSON lists"). It is a JSON value like
            // any other (WriteJsonValue): a number in the dialect's numeric form, the integer
            // type in integer division, and parenthesized where a JSON access is (DuckDB, the
            // right of || on PostgreSQL). An element of a list whose type says nothing of its
            // elements takes the type of the value it is compared with.
            var path = new List<string>();
            CelExprNode root = CollectJsonKeyPath(operand, path, _depth + 1);
            SqlWriter writeRoot = VisitJsonRoot(root, _depth + path.Count);
            bool jsonb = IsJsonbSource(root);
            string last = JsonIndexStepOf(index, _depth);
            var full = new List<string>(path) { last };
            // An index into the element of a comprehension itself: the element is tested for
            // an array, by its json_each type on SQLite, and counts as a step of the chain
            // (conformance SPEC.md, "Loop elements compared with a value").
            string? element = path.Count == 0 && root.Kind == CelExprKind.Ident && IsJSONElementVar(root.Ident().Name)
                ? root.Ident().Name : null;
            if (element != null && !_dialect.SupportsJsonElementComparison)
            {
                throw UnsupportedFeature("an index into a loop element of a JSON list is not supported by the "
                    + _dialect.Name.Value() + " dialect (its elements are read as text of any JSON type)");
            }
            WriteJsonValue(expr, () =>
            {
                _jsonAccessSteps += path.Count + (element != null ? 2 : 1);
                if (element != null)
                {
                    _dialect.WriteJsonElementIndexGuarded(_str, jsonb, element, writeRoot, full,
                        DialectBase.HasJsonComputedIndexStep(full)
                            ? () => _dialect.WriteJsonPathAccess(_str, writeRoot, full, isFinal: true)
                            : () => _dialect.WriteJsonListIndex(_str, writeRoot, path,
                                long.Parse(last, NumberStyles.None, CultureInfo.InvariantCulture)));
                    return;
                }
                if (DialectBase.HasJsonComputedIndexStep(full))
                {
                    // A computed index, the last step or one before it: the dialect's path
                    // with the index as an expression (conformance SPEC.md, "Computed list
                    // indexes", "An index into a JSON list").
                    _dialect.WriteJsonIndexGuarded(_str, jsonb, writeRoot, full,
                        () => _dialect.WriteJsonPathAccess(_str, writeRoot, full, isFinal: true));
                    return;
                }
                long idx = long.Parse(last, NumberStyles.None, CultureInfo.InvariantCulture);
                _dialect.WriteJsonIndexGuarded(_str, jsonb, writeRoot, full,
                    () => _dialect.WriteJsonListIndex(_str, writeRoot, path, idx));
            });
            return;
        }
        if (operand.Kind != CelExprKind.List && index.Kind == CelExprKind.Constant
            && index.Constant().Kind == CelConstantKind.Int64Value
            && index.Constant().Int64Value is < 0 or > int.MaxValue)
        {
            // A literal index into a list column that is negative or past int4 fails in CEL on
            // every list, so the read is NULL; the list is written and taken back, to meet every
            // check it would (conformance SPEC.md, "List indexes that read nothing"; suite v0.35.0).
            ValidateUnwritten(() => VisitListIndexOperand(operand), Array.Empty<string>());
            _dialect.WriteJsonNothingRead(_str);
            return;
        }
        CheckConstantListIndex(index);

        // Check for JSON array field
        TableAndField? tf = GetTableAndFieldFromSelectChain(operand);
        if (tf != null)
        {
            FieldSchema? fieldSchema = FindFieldSchema(tf.Table, tf.Field);
            if (fieldSchema != null && (fieldSchema.IsJson || fieldSchema.IsJsonb))
            {
                // JSON array index: operand->index
                WriteJsonAccess(expr, () => WriteJsonArrayIndex(operand, index));
                return;
            }
        }

        // Check if index is a constant int for optimized output
        if (index.Kind == CelExprKind.Constant && index.Constant().Kind == CelConstantKind.Int64Value)
        {
            long idx = index.Constant().Int64Value;
            if (IsStringElementList(operand))
            {
                _dialect.WriteStringListIndexConst(_str, () => VisitListIndexOperand(operand), idx, IsListColumn(operand));
                return;
            }
            _dialect.WriteListIndexConst(_str, () => VisitListIndexOperand(operand), idx);
        }
        else if (IsStringElementList(operand))
        {
            _dialect.WriteStringListIndex(_str, () => VisitListIndexOperand(operand), () => Visit(index));
        }
        else
        {
            _dialect.WriteListIndex(_str, () => VisitListIndexOperand(operand), () => Visit(index));
        }
    }

    /// <summary>
    /// Whether <paramref name="list"/> is a list whose elements are strings, or <c>dyn</c> (the
    /// elements of a list read from JSON), so that an element of it is read as text where the
    /// dialect's list is JSON (<see cref="IDialect.WriteStringListIndexConst"/>; conformance
    /// SPEC.md, "Indexes into lists of strings on MySQL").
    /// </summary>
    private bool IsStringElementList(CelExprNode list) =>
        GetType(list) is { Kind: CelTypeKind.List } type && type.HasElemType
        && type.ElemType?.Kind is CelTypeKind.String or CelTypeKind.Dyn;

    /// <summary>
    /// Rejects a constant list index that no list can satisfy. CEL fails on a negative index,
    /// and SQL would not: PostgreSQL and DuckDB would read element 0 or -1+1, JSON operators count
    /// from the end. <see cref="long.MaxValue"/> is past the end of every list, and on the 1-based
    /// dialects adding 1 to it overflows to <see cref="long.MinValue"/>.
    /// </summary>
    private static void CheckConstantListIndex(CelExprNode index)
    {
        if (index.Kind != CelExprKind.Constant || index.Constant().Kind != CelConstantKind.Int64Value)
        {
            return;
        }
        long idx = index.Constant().Int64Value;
        if (idx < 0)
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    "negative list index " + idx.ToString(CultureInfo.InvariantCulture) + " is not supported");
        }
        if (idx == long.MaxValue)
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    "list index overflow: " + idx.ToString(CultureInfo.InvariantCulture) + " cannot be converted to a 1-based index");
        }
    }

    /// <summary>Writes a map index expression, converting to JSON field access if needed.</summary>
    private void VisitCallMapIndex(CelExprNode expr, CelExprNode operand, CelExprNode index)
    {
        // For map types, we treat map["key"] as a JSON field access if applicable
        if (IsStringLiteral(index))
        {
            string key = index.Constant().StringValue;
            _dialect.ValidateJsonKey(key);
            // A key of a JSON value: one JSON path with the keys above it, as doc.a.b is.
            if (IsJsonKeyStep(expr))
            {
                WriteJsonValue(expr, () => VisitJSONSelect(expr));
                return;
            }
        }
        // Default: array-style index
        Visit(operand);
        _str.Append('[');
        Visit(index);
        _str.Append(']');
    }

    // ========================================================================
    // IN Operator
    // ========================================================================

    /// <summary>
    /// Handles the 'in' operator: elem in list.
    /// Supports: regular arrays, JSON arrays, and literal lists.
    /// </summary>
    private void VisitCallIn(CelExprNode expr)
    {
        // Read before any operand is visited, which overwrites it.
        bool top = _exprAtTop;
        CelExprNode elem = expr.Call().Args[0];
        // A dyn JSON value sought may be JSON null, and null in a list of strings is false
        // (conformance SPEC.md, "Missing keys and JSON null").
        if (!top && IsDynJsonValue(elem))
        {
            WriteJsonNullTested(elem, "FALSE", () => WriteIn(expr, top));
            return;
        }
        WriteIn(expr, top);
    }

    /// <summary>
    /// Writes the list of a membership test. A conditional is in parentheses, as an operand of a
    /// function or of <c>= ANY</c> (conformance SPEC.md, "Limits",
    /// <c>limits/nested_list_conditionals_converts</c>); where the dialect writes
    /// <c>exists()</c> as a field predicate (OpenSearch) it fails, since the plugin runs a
    /// <c>CASE</c> as a script, which reads one value of a list field.
    /// </summary>
    private void VisitMembershipList(CelExprNode collection)
    {
        if (collection.Kind != CelExprKind.Call || collection.Call().Function != CONDITIONAL)
        {
            Visit(collection);
            return;
        }
        if (_dialect.ExistsAsFieldPredicate)
        {
            // Written first, so that a conditional nested beyond the depth limit fails with the
            // limit, as on every other dialect.
            Visit(collection);
            throw UnsupportedFeature("membership in a conditional of lists is not supported by the "
                + _dialect.Name.Value() + " dialect, whose script reads one value of a list field");
        }
        _str.Append('(');
        Visit(collection);
        _str.Append(')');
    }

    /// <summary>
    /// Writes <c>elem in collection</c>; <paramref name="top"/> says whether it is at the top of
    /// the condition (<see cref="_nextAtTop"/>).
    /// </summary>
    private void WriteIn(CelExprNode expr, bool top)
    {
        CelCallNode call = expr.Call();
        CelExprNode elem = call.Args[0];
        CelExprNode collection = call.Args[1];

        CelTypeRef? collectionType = GetType(collection);

        // x in [], x a field of an iteration variable, which FoldEmptyLists leaves in place.
        if (IsEmptyList(collection))
        {
            WriteEmptyListMembership(elem, top);
            return;
        }

        // A string sought in a dyn JSON value, or in a map held in JSON: a CASE on its JSON type
        // (conformance SPEC.md, "JSON lists", "Membership in a dyn value").
        if (IsDynMembershipValue(elem) && DynMembershipMapOnly(collection) is bool mapOnly)
        {
            WriteDynMembership(elem, collection, top, mapOnly);
            return;
        }

        // Away from the top, membership in a list column that may be NULL is guarded where the
        // dialect's membership is false for a NULL list (conformance SPEC.md, "NULL list columns").
        if (!top && !_dialect.PushesNegationDown && GuardsListColumn(collection, membership: true))
        {
            WriteListColumnGuarded(collection, true, () => WriteIn(expr, top: true));
            return;
        }

        // Away from the top, membership in a concatenation is guarded by the concatenation's NULL
        // test where the dialect's membership is false, not NULL, for a NULL list (DuckDB's
        // x = ANY(l || ['z']) takes a NULL l as empty; BigQuery's IN UNNEST of NULL has no rows):
        // CEL fails on a null list (conformance SPEC.md, "NULL lists in a concatenation").
        if (!top && !_dialect.PushesNegationDown && !_dialect.ListMembershipPropagatesNull
            && collection.Kind == CelExprKind.Call && collection.Call().Function == ADD && IsListType(collectionType)
            && ConcatenationMembershipTest(collection) is { } concatTest)
        {
            _str.Append("CASE WHEN ");
            concatTest();
            _str.Append(" THEN ");
            WriteIn(expr, top: true);
            _str.Append(" END");
            return;
        }

        // Check if the collection is a JSON array field
        if (ShouldUseJSONPath(collection))
        {
            WriteJsonListGuarded(elem, collection, top, () => VisitInJSONArray(elem, collection));
            return;
        }

        // Check if the collection is a regular array field
        if (IsListType(collectionType))
        {
            // Check for JSON array in schema
            TableAndField? tf = GetTableAndFieldFromSelectChain(collection);
            if (tf != null)
            {
                FieldSchema? fieldSchema = FindFieldSchema(tf.Table, tf.Field);
                if (fieldSchema != null && (fieldSchema.IsJson || fieldSchema.IsJsonb))
                {
                    VisitInJSONArray(elem, collection);
                    return;
                }
            }

            // Regular array: elem = ANY(array). A JSON value, which is NULL where the document
            // lacks the key, goes through WriteJsonValueMembership (conformance SPEC.md, "A JSON
            // value in a list"). A dyn one sought in a list of numbers is a number (SPEC.md,
            // "JSON numbers").
            if (IsJsonValueAccess(elem))
            {
                bool number = !IsJsonNumber(elem) && IsNumericType(collectionType?.ElemType);
                _dialect.WriteJsonValueMembership(_str,
                        number ? () => WriteAsJsonNumber(elem) : () => VisitInElement(elem),
                        () => Visit(collection));
                return;
            }
            // A NULL column is CEL's null, which is in no list, where its membership is NULL;
            // away from the top that matters (conformance SPEC.md, "NULL columns").
            if (!top && !_dialect.PushesNegationDown && !_dialect.ArrayMembershipIsNullSafe
                && collection.Kind == CelExprKind.List && IsNullableColumn(elem))
            {
                _str.Append("CASE WHEN ");
                Visit(elem);
                _str.Append(" IS NULL THEN FALSE ELSE ");
                _dialect.WriteArrayMembership(_str, () => VisitInElement(elem), SourceArgument(collection, () => Visit(collection)));
                _str.Append(" END");
                return;
            }
            _dialect.WriteArrayMembership(_str,
                    () => VisitInElement(elem),
                    SourceArgument(collection, () => VisitMembershipList(collection)));
            return;
        }

        // Map: check key existence via ? operator or similar
        if (IsMapType(collectionType))
        {
            if (!_dialect.SupportsJsonKeyPresence)
            {
                throw UnsupportedFeature("a key of a map is not supported by the " + _dialect.Name.Value() + " dialect");
            }
            // For maps, "key in map" becomes: map ? 'key'
            if (ShouldUseJSONPath(collection) || IsJSONObjectFieldAccess(collection))
            {
                _dialect.WriteJsonExistence(_str, true, GetStringValue(elem), () => Visit(collection));
                return;
            }
        }

        // Inline list: elem IN (val1, val2, ...)
        if (collection.Kind == CelExprKind.List)
        {
            CelListNode list = collection.List();
            IReadOnlyList<CelExprNode> elements = list.Elements;
            if (elements.Count == 0)
            {
                _str.Append("FALSE");
                return;
            }
            VisitInElement(elem);
            _str.Append(" IN (");
            for (int i = 0; i < elements.Count; i++)
            {
                if (i > 0) _str.Append(", ");
                Visit(elements[i]);
            }
            _str.Append(')');
            return;
        }

        // Default: use = ANY()
        _dialect.WriteArrayMembership(_str,
                () => VisitInElement(elem),
                SourceArgument(collection, () => Visit(collection)));
    }

    /// <summary>
    /// Whether <paramref name="collection"/> is a JSON value whose membership is a <c>CASE</c> on
    /// its JSON type (<see cref="IDialect.WriteJsonDynMembership"/>): false for a <c>dyn</c> value
    /// (a <c>dyn</c> variable, a JSON column, a key or list index of a JSON value, a loop element
    /// of a JSON list or a key of one), which may be a list or an object; true for a <c>map</c>
    /// held in JSON (<c>page</c>), an object or NULL; null for anything else. Told by the CEL type
    /// and the syntax tree alone.
    /// </summary>
    private bool? DynMembershipMapOnly(CelExprNode collection)
    {
        if (collection.Kind == CelExprKind.Select && collection.Select().TestOnly) return null;
        CelTypeRef? type = GetType(collection);
        if (type?.Kind != CelTypeKind.Dyn && !IsMapType(type)) return null;
        if (!IsJsonValueNode(collection)) return null;
        return type?.Kind != CelTypeKind.Dyn;
    }

    /// <summary>
    /// Writes <c>elem in collection</c>, <paramref name="elem"/> a string literal (a placeholder
    /// in the parameterized conversion) and <paramref name="collection"/> a JSON value of
    /// <see cref="DynMembershipMapOnly"/>: the value read as JSON, <c>X</c>, the list form in it,
    /// and the key test on it, put together by the dialect. The key is a value, never a step of
    /// a path. Away from the top the list form is <c>COALESCE(..., FALSE)</c> where the dialect's
    /// membership is NULL for a list holding a null (<see cref="IDialect.CoalescesJsonListMembership"/>).
    /// </summary>
    private void WriteDynMembership(CelExprNode elem, CelExprNode collection, bool top, bool mapOnly)
    {
        // The element of a comprehension over a JSON list may be a string holding JSON text,
        // which Spark reads as a list or an object (conformance SPEC.md, "has() on a loop
        // element"); SQLite tests the element's json_each type.
        string? element = collection.Kind == CelExprKind.Ident && IsJSONElementVar(collection.Ident().Name)
            ? collection.Ident().Name : null;
        if (element != null && !_dialect.SupportsJsonElementKeyPresence)
        {
            throw UnsupportedFeature("membership in the element of a comprehension over a JSON list is not "
                + "supported by the " + _dialect.Name.Value() + " dialect (a string element holding JSON text "
                + "cannot be told from a list or an object)");
        }
        // What is sought (conformance SPEC.md, "JSON lists", "A value sought that is not a
        // string literal"): a NULL column is CEL's null, in a list holding a JSON null and in
        // no map's keys; a JSON value that is missing, and any other expression that is NULL,
        // is a failure, and the membership stays NULL; a number is in no map's keys. The
        // columns of the dialect's subquery have names no CEL identifier can be, so a column
        // the value names is never taken for one of them (SPEC.md, "Columns of a loop source").
        bool constant = IsStringLiteral(elem);
        bool jsonValue = IsJsonValueAccess(elem);
        CelTypeKind? elemKind = GetType(elem)?.Kind;
        JsonSought sought = constant ? JsonSought.Literal
            : IsNumberLiteral(elem) ? JsonSought.Number
            : jsonValue ? JsonSought.JsonValue
            : elemKind is CelTypeKind.Int or CelTypeKind.Uint or CelTypeKind.Double ? JsonSought.NumberValue
            : elemKind is CelTypeKind.Bool ? JsonSought.BoolValue
            : IsNullableColumn(elem) ? JsonSought.Column
            : JsonSought.Expression;
        // A typed value that is neither a column nor a literal may fail, and its NULL is a
        // failure, never CEL's null: the whole membership is NULL there.
        bool failingTyped = sought is JsonSought.NumberValue or JsonSought.BoolValue
            && elem.Kind != CelExprKind.Constant && !IsNullableColumn(elem);
        SqlWriter writeKey = () => VisitInElement(elem);
        var path = new List<string>();
        // collection is a child of the in node, at _depth + 1.
        CelExprNode root = CollectJsonKeyPath(collection, path, _depth + 1);
        long savedOperandId = _comparisonOperandId;
        bool savedOperandBare = _comparisonOperandBare;
        if (sought == JsonSought.Number)
        {
            // The value is compared with a number, and on DuckDB written as an operand of a
            // comparison, in parentheses: json_type((tree->'labels')) (json/json_number_in_dyn_value).
            _comparisonOperandId = collection.Id;
            _comparisonOperandBare = false;
        }
        bool isJsonb = IsJsonbSource(root);
        SqlWriter writeRoot = path.Count == 0 ? () => Visit(collection) : VisitJsonRoot(root, _depth + path.Count);
        SqlWriter writeJson = SourceArgument(collection, path.Count == 0
            ? () => Visit(collection)
            : () =>
            {
                // Written in place of Visit(collection), so the node is entered here.
                _depth++;
                try
                {
                    CheckLimits();
                    WriteJsonAccess(collection, () => VisitJSONSelect(collection, false));
                }
                finally
                {
                    _depth--;
                }
            });
        string jsonFunc = GetJSONArrayFunction(isJsonb, true);
        SqlWriter listForm = sought switch
        {
            JsonSought.Literal => () => _dialect.WriteJsonArrayMembership(_str, jsonFunc, () => VisitInElement(elem), writeJson),
            JsonSought.Column or JsonSought.Number or JsonSought.NumberValue or JsonSought.BoolValue
                => () => _dialect.WriteJsonListMembershipTyped(_str, isJsonb, sought, () => VisitInElement(elem), writeJson),
            JsonSought.JsonValue when _dialect.JsonValueMembershipInJsonLists => () => _dialect.WriteJsonValueMembership(_str, () => VisitInElement(elem), writeJson),
            _ => () => _dialect.WriteJsonArrayMembershipOfExpression(_str, jsonFunc, () => VisitInElement(elem), writeJson),
        };
        // The typed forms of a column and a number are never NULL for a list holding a null.
        bool coalesce = !top && _dialect.CoalescesJsonListMembership
            && sought is not (JsonSought.Column or JsonSought.Number or JsonSought.NumberValue or JsonSought.BoolValue);
        if (sought == JsonSought.Expression && (coalesce || _dialect.JsonListMembershipOfNullIsTrueForNull))
        {
            // An expression that may fail is NULL where CEL fails, and the membership must be
            // NULL there, at the top too: MySQL's JSON_OVERLAPS(JSON_ARRAY(NULL), X) is true for a
            // list holding a JSON null, and COALESCE(..., FALSE) would make it false.
            SqlWriter form = listForm;
            bool inner = coalesce;
            listForm = () =>
            {
                _str.Append("CASE WHEN ");
                VisitInElement(elem);
                _str.Append(" IS NOT NULL THEN ");
                if (inner) _str.Append("COALESCE(");
                form();
                if (inner) _str.Append(", FALSE)");
                _str.Append(" END");
            };
            coalesce = false;
        }
        else if (coalesce && jsonValue)
        {
            // COALESCE(..., FALSE) is for a list holding a null, not for a value sought that is
            // missing, where CEL fails: CASE WHEN v IS NOT NULL THEN COALESCE(...) END.
            SqlWriter form = listForm;
            listForm = () =>
            {
                _str.Append("CASE WHEN ");
                VisitInElement(elem);
                _str.Append(" IS NOT NULL THEN COALESCE(");
                form();
                _str.Append(", FALSE) END");
            };
            coalesce = false;
        }
        try
        {
            if (failingTyped)
            {
                _str.Append("CASE WHEN ");
                VisitInElement(elem);
                _str.Append(" IS NOT NULL THEN ");
            }
            _dialect.WriteJsonDynMembership(_str, isJsonb, writeRoot, path, writeJson, listForm,
                writeKey, mapOnly, coalesce, element, sought, top);
            if (failingTyped) _str.Append(" END");
        }
        finally
        {
            _comparisonOperandId = savedOperandId;
            _comparisonOperandBare = savedOperandBare;
        }
    }

    /// <summary>Whether <paramref name="expr"/> is <c>elem in collection</c> written by <see cref="WriteDynMembership"/>.</summary>
    private bool IsDynMembership(CelExprNode expr) =>
        expr.Kind == CelExprKind.Call && expr.Call().Function is IN or OLD_IN && expr.Call().Args.Count == 2
            && IsDynMembershipValue(expr.Call().Args[0]) && !IsEmptyList(expr.Call().Args[1])
            && DynMembershipMapOnly(expr.Call().Args[1]) is not null;

    /// <summary>
    /// Whether <paramref name="elem"/> is a value sought by <see cref="WriteDynMembership"/>: a
    /// string literal, or any other expression of CEL type string, or a dyn JSON value: the
    /// CASE follows the type of the JSON value sought in, whatever the value sought.
    /// </summary>
    private bool IsDynMembershipValue(CelExprNode elem) =>
        IsStringLiteral(elem) || IsStringType(GetType(elem)) || IsNumberLiteral(elem)
            || GetType(elem)?.Kind is CelTypeKind.Int or CelTypeKind.Uint or CelTypeKind.Double or CelTypeKind.Bool
            || (IsJsonValueAccess(elem) && GetType(elem)?.Kind == CelTypeKind.Dyn);

    /// <summary>
    /// Handles IN for JSON arrays: elem = ANY(ARRAY(SELECT jsonb_array_elements_text(...)))
    /// </summary>
    private void VisitInJSONArray(CelExprNode elem, CelExprNode collection)
    {
        // A list of numbers whose element type is declared is a native array of that type,
        // where the dialect has one: an int compared with the text of each element fails on
        // PostgreSQL (conformance SPEC.md, "JSON lists", JSON lists of numbers).
        if (_dialect.SupportsNativeArrays && IsJsonNumberList(collection))
        {
            _dialect.WriteArrayMembership(_str, () => VisitInElement(elem), () => WriteJsonListAsNativeArray(collection));
            return;
        }
        // A JSON value sought in a list held in JSON is NULL where it is missing. MySQL's
        // JSON_OVERLAPS(JSON_ARRAY(v), list) is false there, and v MEMBER OF(list) NULL
        // (conformance SPEC.md, "Missing keys and JSON null").
        if (_dialect.JsonValueMembershipInJsonLists && IsJsonValueAccess(elem))
        {
            _dialect.WriteJsonValueMembership(_str, () => VisitInElement(elem), SourceArgument(collection, () => VisitJSONArray(collection)));
            return;
        }
        TableAndField? tf = GetTableAndFieldFromSelectChain(collection);
        if (tf != null)
        {
            FieldSchema? fieldSchema = FindFieldSchema(tf.Table, tf.Field);
            if (fieldSchema != null)
            {
                bool isJSONB = fieldSchema.IsJsonb;
                string jsonFunc = GetJSONArrayFunction(isJSONB, true);
                // An array inside a JSON column is reached as JSON, not as text.
                if (IsStringLiteral(elem) || elem.Kind == CelExprKind.Constant || IsJsonValueAccess(elem))
                    _dialect.WriteJsonArrayMembership(_str, jsonFunc, () => VisitInElement(elem), SourceArgument(collection, () => VisitJSONArray(collection)));
                else
                    _dialect.WriteJsonArrayMembershipOfExpression(_str, jsonFunc, () => VisitInElement(elem), SourceArgument(collection, () => VisitJSONArray(collection)), nullIsFalse: true);
                return;
            }
        }

        // If no schema found, try nested JSON access
        if (IsNestedJSONAccess(collection))
        {
            // The list is read as JSON at every step, a dyn value included, as a list-typed one
            // is (conformance SPEC.md, "JSON key chains": tree->'a'->'labels', not ->>).
            if (IsStringLiteral(elem) || elem.Kind == CelExprKind.Constant || IsJsonValueAccess(elem))
                _dialect.WriteNestedJsonArrayMembership(_str, () => VisitInElement(elem), SourceArgument(collection, () => VisitJSONArray(collection)));
            else
                _dialect.WriteJsonArrayMembershipOfExpression(_str, GetJSONArrayFunction(true, true), () => VisitInElement(elem), SourceArgument(collection, () => VisitJSONArray(collection)), nested: true, nullIsFalse: true);
            return;
        }

        // Fallback to standard array membership
        _dialect.WriteArrayMembership(_str,
                () => VisitInElement(elem),
                SourceArgument(collection, () => Visit(collection)));
    }

    // ========================================================================
    // Missing keys and JSON null (conformance SPEC.md, "Missing keys and JSON null")
    // ========================================================================
    //
    // A key that a JSON value lacks is an error in CEL, and the SQL must not select the row; a
    // JSON null is a value, null, which CEL compares as any other. In SQL both are most often
    // NULL. At the top of a condition (_nextAtTop) FALSE and NULL select the same rows, so a
    // condition keeps its plain form there. Elsewhere, under NOT, as the condition of a CASE,
    // as a value in a select list, it must be TRUE, FALSE and NULL exactly where CEL gives
    // true, false and an error.

    private ConversionException UnsupportedJsonNull() =>
        UnsupportedFeature("== or in of a JSON value away from the top of a condition, or != of one, is not "
            + "supported by the " + _dialect.Name.Value() + " dialect (a JSON null cannot be told from a missing key)");

    /// <summary>
    /// Whether <paramref name="expr"/> is a JSON value whose CEL type is <c>dyn</c>: a field of a
    /// JSON column (<c>product.metadata.brand</c>) or of an element of a JSON list
    /// (<c>v.color</c>), which may be JSON null. A value of a <c>map&lt;K, V&gt;</c> variable has
    /// the type <c>V</c>, and is not one.
    /// </summary>
    private bool IsDynJsonValue(CelExprNode expr) =>
        IsJsonValueAccess(expr) && GetType(expr)?.Kind == CelTypeKind.Dyn;

    /// <summary>
    /// Whether <paramref name="expr"/> is a dyn value one or more keys into a JSON value read
    /// where a list is meant (<c>size()</c>), as a comprehension reads its range
    /// (<see cref="IsJSONArrayRange"/>).
    /// </summary>
    /// <summary>
    /// Whether <paramref name="expr"/> is a JSON variable that holds a list: a variable named to
    /// <c>WithJsonVariables</c> whose CEL type is <c>dyn</c> or a list, not hidden by an iteration
    /// variable. It is read as a list under a key is, with the column in place of the path
    /// (conformance SPEC.md, "JSON lists", A JSON list that is a variable, suite v0.23.0):
    /// <c>'z' = ANY(ARRAY(SELECT jsonb_array_elements_text(labels)))</c>, guarded below a
    /// <c>NOT</c>, a comprehension over it ranging as over any JSON list.
    /// </summary>
    private bool IsJsonVariableList(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Ident)
        {
            return false;
        }
        string name = expr.Ident().Name;
        if (!_jsonVariables.Contains(name) || _comprehensionVars.Contains(name))
        {
            return false;
        }
        CelTypeRef? type = GetType(expr);
        return type?.Kind == CelTypeKind.Dyn || IsListType(type);
    }

    private bool IsDynJsonList(CelExprNode expr) =>
        expr.Kind == CelExprKind.Select && !expr.Select().TestOnly && ShouldUseJSONPath(expr)
        && GetType(expr)?.Kind == CelTypeKind.Dyn;

    /// <summary>
    /// Whether <paramref name="expr"/> is a list read from a JSON key, one or more keys into a
    /// JSON value (<c>doc.labels</c>, <c>product.metadata.specs.finishes</c>), which is NULL where
    /// a key is missing. A list that is a column is not.
    /// </summary>
    private bool IsJsonKeyList(CelExprNode expr)
    {
        if (IsJsonVariableList(expr))
        {
            return true;
        }
        if (expr.Kind != CelExprKind.Select || expr.Select().TestOnly || !ShouldUseJSONPath(expr))
        {
            return false;
        }
        CelTypeRef? type = GetType(expr);
        return IsListType(type) || type?.Kind == CelTypeKind.Dyn;
    }

    /// <summary>
    /// Writes <c>CASE WHEN &lt;value is JSON null&gt; THEN &lt;then&gt; ELSE &lt;comparison&gt; END</c>,
    /// the comparison written by <paramref name="writeComparison"/>: <paramref name="then"/> is
    /// <c>FALSE</c> for <c>==</c> and <c>in</c>, and <c>TRUE</c> for <c>!=</c>. The comparison is
    /// not at the start of a condition (DuckDB parenthesizes its JSON access). A dialect that
    /// cannot tell a JSON null from a missing key (OpenSearch) fails in
    /// <see cref="IDialect.WriteJsonNullTest"/>.
    /// </summary>
    private void WriteJsonNullTested(CelExprNode value, string then, Action writeComparison, Action? writePresent = null)
    {
        _str.Append("CASE WHEN ");
        WriteJsonNullTest(value);
        if (writePresent != null)
        {
            long savedPresentGroupStart = _groupStartId;
            _groupStartId = -1;
            writePresent();
            _groupStartId = savedPresentGroupStart;
        }
        _str.Append(" THEN ").Append(then).Append(" ELSE ");
        long savedGroupStart = _groupStartId;
        _groupStartId = -1;
        writeComparison();
        _groupStartId = savedGroupStart;
        _str.Append(" END");
    }

    /// <summary>
    /// Writes <see cref="IDialect.WriteJsonNullTest"/> for the JSON value <paramref name="value"/>:
    /// a chain of fields below a JSON column, variable or element, or a key of a JSON map.
    /// </summary>
    private void WriteJsonNullTest(CelExprNode value, bool nullWhenMissing = false)
    {
        var path = new List<string>();
        CelExprNode b = value;
        if (b.Kind == CelExprKind.Call && b.Call().Function == INDEX && IsJsonListIndex(b))
        {
            // An element of a JSON list whose type says nothing of its elements: the index is
            // a path step like a key (conformance SPEC.md, "Missing keys and JSON null", suite
            // v0.24.0), the keys above it as VisitCallListIndex reads them.
            CelExprNode index = b.Call().Args[1];
            CelExprNode listRoot = CollectJsonKeyPath(b.Call().Args[0], path, _depth + 2);
            string last = JsonIndexStepOf(index, _depth + 1);
            // json or jsonb by the list's own source, the root of its key path: a schema field
            // resolves from its column, whatever index lies between (product.aliases is json,
            // and so is product.attributes["labels"]). value is a child of the node being
            // written, the index call one level below it, and the key steps below that.
            bool listJsonb = IsJsonbSource(listRoot);
            SqlWriter writeList = VisitJsonRoot(listRoot, _depth + 1 + path.Count);
            var full = new List<string>(path) { last };
            if (full.Exists(DialectBase.IsJsonNullIndexStep))
            {
                ValidateUnwritten(writeList, full);
                _dialect.WriteJsonNullTestOfValue(_str, listJsonb, () => _dialect.WriteJsonNothingRead(_str));
                return;
            }
            if (DialectBase.HasJsonComputedIndexStep(full))
            {
                _dialect.WriteJsonIndexNullTest(_str, listJsonb, writeList, full, nullWhenMissing);
                return;
            }
            long idx = long.Parse(last, NumberStyles.None, CultureInfo.InvariantCulture);
            if (nullWhenMissing)
            {
                _dialect.WriteJsonListIndexNullTestNullWhenMissing(_str, listJsonb, writeList, path, idx);
            }
            else
            {
                _dialect.WriteJsonListIndexNullTest(_str, listJsonb, writeList, path, idx);
            }
            return;
        }
        CelExprNode root = CollectJsonKeyPath(b, path, _depth + 1);
        // json or jsonb by the root of the key path (product.attributes["specs"].k is json).
        bool jsonb = IsJsonbSource(root);
        SqlWriter writeRoot = VisitJsonRoot(root, _depth + path.Count);
        if (path.Exists(DialectBase.IsJsonNullIndexStep))
        {
            ValidateUnwritten(writeRoot, path);
            _dialect.WriteJsonNullTestOfValue(_str, jsonb, () => _dialect.WriteJsonNothingRead(_str));
            return;
        }
        if (nullWhenMissing)
        {
            _dialect.WriteJsonNullTestNullWhenMissing(_str, jsonb, writeRoot, path);
        }
        else
        {
            _dialect.WriteJsonNullTest(_str, jsonb, writeRoot, path);
        }
    }

    /// <summary>
    /// Writes membership in <paramref name="list"/>, a list held in JSON, by
    /// <paramref name="write"/>. Away from the top a list read from a JSON key is guarded,
    /// <c>CASE WHEN [&lt;elem&gt; IS NOT NULL AND] &lt;list&gt; IS NOT NULL THEN ... END</c>, the
    /// element tested where it is a JSON value that may be missing, unless the dialect's
    /// membership is NULL there already (<see cref="IDialect.JsonListMembershipPropagatesNull"/>):
    /// membership over the no rows of a NULL list is false. Where the dialect's membership is
    /// NULL for a list that holds a null and not the value
    /// (<see cref="IDialect.CoalescesJsonListMembership"/>), the guarded form is
    /// <c>COALESCE(&lt;membership&gt;, FALSE)</c>, guarded even where the membership is NULL for a
    /// NULL list, since the <c>COALESCE</c> would make that FALSE (conformance SPEC.md, "NULL
    /// columns").
    /// </summary>
    private void WriteJsonListGuarded(CelExprNode elem, CelExprNode list, bool top, Action write)
    {
        bool coalesce = _dialect.CoalescesJsonListMembership;
        if (top || (_dialect.JsonListMembershipPropagatesNull && !coalesce) || !IsJsonKeyList(list))
        {
            write();
            return;
        }
        if (coalesce)
        {
            Action inner = write;
            write = () =>
            {
                _str.Append("COALESCE(");
                inner();
                _str.Append(", FALSE)");
            };
        }
        _str.Append("CASE WHEN ");
        if (IsJsonValueAccess(elem))
        {
            Visit(elem);
            _str.Append(" IS NOT NULL AND ");
        }
        VisitJSONArray(list);
        _str.Append(" IS NOT NULL THEN ");
        write();
        _str.Append(" END");
    }

    /// <summary>
    /// Writes what <paramref name="write"/> writes, guarded where <paramref name="guard"/> is set
    /// by <c>CASE WHEN &lt;list&gt; IS NOT NULL THEN ... END</c>, so that it is NULL where
    /// <paramref name="list"/>, a list read from a JSON key, is missing.
    /// </summary>
    private void WriteJsonListGuard(CelExprNode list, bool guard, Action write)
    {
        if (!guard)
        {
            write();
            return;
        }
        _str.Append("CASE WHEN ");
        VisitJSONArray(list);
        _str.Append(" IS NOT NULL THEN ");
        write();
        _str.Append(" END");
    }

    /// <summary>
    /// Writes, away from the top, the literal false that <see cref="FoldEmptyLists"/> put in
    /// place of <c>elem in []</c>, where <c>elem</c> is a JSON value that may be missing:
    /// <c>CASE WHEN &lt;elem&gt; IS NOT NULL THEN FALSE END</c>, NULL where CEL fails on it. A dyn
    /// <c>elem</c> may be JSON null, for which <c>null in []</c> is false, and is tested for it
    /// first, as <c>in</c> is. Returns false, having written nothing, for any other literal.
    /// </summary>
    private bool WriteFoldedJsonValueIn(CelExprNode literal)
    {
        if (_dialect.PushesNegationDown
            || !_foldedInElements.TryGetValue(literal.Id, out CelExprNode? elem) || !IsJsonValueAccess(elem))
        {
            return false;
        }
        void Guard()
        {
            _str.Append("CASE WHEN ");
            Visit(elem);
            _str.Append(" IS NOT NULL THEN FALSE END");
        }
        if (IsDynJsonValue(elem))
        {
            WriteJsonNullTested(elem, "FALSE", Guard);
        }
        else
        {
            Guard();
        }
        return true;
    }

    /// <summary>
    /// Whether the operand of <c>!</c> is written as a <c>CASE</c> or an any-of that <c>NOT</c>
    /// takes in parentheses: a membership of a JSON value in the empty list, or an
    /// <c>all()</c> or <c>exists()</c> that <see cref="ComprehensionFormOf"/> guards or writes as
    /// an any-of away from the top. Comparisons and membership tests are parenthesized anyway.
    /// </summary>
    private bool NotOperandIsCase(CelExprNode arg)
    {
        if (IsBoolLiteral(arg))
        {
            return _foldedInElements.TryGetValue(arg.Id, out CelExprNode? elem) && IsJsonValueAccess(elem);
        }
        if (arg.Kind != CelExprKind.Comprehension)
        {
            return false;
        }
        CelComprehensionNode comp = arg.Comprehension();
        ComprehensionKind kind = IdentifyComprehension(comp);
        ComprehensionForm form = ComprehensionFormOf(comp, kind, top: false);
        if (_dialect.WritesComprehensionsAsHigherOrderFunctions)
        {
            // Only exists_one() takes a guard or a CASE as a higher-order function
            // (WriteHigherOrderComprehension).
            return kind == ComprehensionKind.EXISTS_ONE && (form.Guarded || HigherOrderExistsOneIsGuarded(comp));
        }
        // exists_one()'s any-of is a scalar subquery, in parentheses already.
        return form.Guarded || (form.AnyOf && kind != ComprehensionKind.EXISTS_ONE);
    }

    // ========================================================================
    // NULL columns (conformance SPEC.md, "NULL columns", "NULL list columns" and
    // "Comparisons with true and false")
    // ========================================================================
    //
    // A NULL column is CEL's null, and so is an element of a list of scalars that is NULL:
    // null == "a" is false, null != "a" true and null in ["a"] false, where SQL's =, != and IN
    // give NULL. At the top of a condition FALSE and NULL select the same rows, so == and in
    // keep their plain forms there; != gives NULL where CEL gives true, and is null-safe
    // wherever it is. A NULL list column is CEL's null too, on which every operation fails.

    /// <summary>
    /// Whether <paramref name="expr"/> is a value whose NULL is CEL's <c>null</c>: a column,
    /// which is a variable of the environment or a column of a row-typed variable that is not
    /// held in JSON (<c>product.name</c>), or the iteration variable of a comprehension over a
    /// list of scalars (an element). A JSON value, a list, a map or a row is not one, nor is
    /// any other expression, which is NULL only where CEL fails.
    /// </summary>
    private bool IsNullableColumn(CelExprNode expr)
    {
        CelTypeRef? type = GetType(expr);
        if (type == null || type.Kind is CelTypeKind.Unknown or CelTypeKind.List or CelTypeKind.Map
            or CelTypeKind.Struct or CelTypeKind.Null)
        {
            return false;
        }
        if (expr.Kind == CelExprKind.Ident)
        {
            string name = expr.Ident().Name;
            if (_comprehensionVars.Contains(name))
            {
                // An element of a list of scalars; the elements of a list of objects, whose
                // fields are read, are JSON values.
                return !IsJSONElementVar(name);
            }
            return type.Kind != CelTypeKind.Dyn && !_jsonVariables.Contains(name);
        }
        if (expr.Kind != CelExprKind.Select)
        {
            return false;
        }
        CelSelectNode sel = expr.Select();
        CelExprNode operand = sel.Operand;
        if (sel.TestOnly || type.Kind == CelTypeKind.Dyn || operand.Kind != CelExprKind.Ident
            || _comprehensionVars.Contains(operand.Ident().Name) || ShouldUseJSONPath(expr)
            || GetType(operand)?.Kind != CelTypeKind.Struct)
        {
            return false;
        }
        // Without a schema the field's checked type, a scalar, says it is a column; a schema
        // may say it is held in JSON.
        FieldSchema? field = FindFieldSchema(operand.Ident().Name, sel.Field);
        return field == null || (!field.IsJson && !field.IsJsonb && !field.Repeated);
    }

    /// <summary>
    /// Whether <paramref name="expr"/>, an operand of <c>==</c> or <c>!=</c> whose other operand
    /// is a nullable column, makes the comparison one that must be null-safe: a literal other
    /// than <c>null</c> and a boolean (which have forms of their own), which the parameterized
    /// conversion binds, or another nullable column.
    /// </summary>
    private bool IsNullSafeOperand(CelExprNode expr) =>
        expr.Kind == CelExprKind.Constant ? !IsNullLiteral(expr) && !IsBoolLiteral(expr) : IsNullableColumn(expr);

    /// <summary>
    /// Whether <c>==</c> or <c>!=</c> of <paramref name="lhs"/> and <paramref name="rhs"/> compares
    /// a nullable column with a literal, a parameter or another nullable column.
    /// </summary>
    private bool IsNullSafeComparison(CelExprNode lhs, CelExprNode rhs) =>
        IsNullableColumn(lhs) ? IsNullSafeOperand(rhs) || IsElementBesideExpression(lhs, rhs)
            : IsNullableColumn(rhs) ? IsNullSafeOperand(lhs) || IsElementBesideExpression(rhs, lhs)
            : IsListElementBesideValue(lhs, rhs) || IsListElementBesideValue(rhs, lhs);

    /// <summary>
    /// Where comprehensions are higher-order functions (Spark), whether
    /// <paramref name="element"/> is the element of a comprehension whose elements are lists
    /// (<c>[["a", "b"], ["x"]].exists(l, ...)</c>) and <paramref name="other"/> anything but the
    /// null or a boolean literal: a list-valued element is compared null-safely as a scalar one
    /// is, <c>l &lt;=&gt; string_list</c> (conformance SPEC.md, "Comprehensions on Spark").
    /// </summary>
    private bool IsListElementBesideValue(CelExprNode element, CelExprNode other) =>
        IsHigherOrderElement(element) && IsListType(GetType(element)) && !IsNullLiteral(other) && !IsBoolLiteral(other);

    /// <summary>
    /// Whether <paramref name="expr"/> is the element of a comprehension around it where
    /// comprehensions are higher-order functions (Spark): an iteration variable, not one whose
    /// elements are JSON objects whose fields the comprehension reads.
    /// </summary>
    private bool IsHigherOrderElement(CelExprNode expr) =>
        _dialect.WritesComprehensionsAsHigherOrderFunctions && expr.Kind == CelExprKind.Ident
        && _comprehensionVars.Contains(expr.Ident().Name) && !IsJSONElementVar(expr.Ident().Name);

    /// <summary>
    /// The writer of the failure test <c>F(e)</c> of the operand <c>e</c> that an element
    /// (<see cref="IsHigherOrderElement"/>) is compared with by <paramref name="comparison"/> on
    /// Spark, or null where <c>e</c> needs none or neither operand is such an element
    /// (<see cref="FailureTest"/>).
    /// </summary>
    private Action? ElementFailureTest(CelExprNode comparison, CelExprNode lhs, CelExprNode rhs)
    {
        if (IsHigherOrderElement(lhs))
        {
            return FailureTest(comparison, rhs);
        }
        return IsHigherOrderElement(rhs) ? FailureTest(comparison, lhs) : null;
    }

    /// <summary>
    /// The failure test <c>F(e)</c> of conformance SPEC.md's "Comprehensions on Spark": a
    /// condition TRUE where CEL evaluates <c>e</c> without error and NULL where it fails, read
    /// from the form of <c>e</c>. Null for a literal (a parameter in the parameterized
    /// conversion), a variable of the environment or an element, or a field of a row-typed
    /// variable (<see cref="HasNoFailureTest"/>); for a conditional <c>c ? a : b</c>,
    /// <c>c IS NOT NULL</c> where neither branch has a test, otherwise
    /// <c>CASE c WHEN TRUE THEN F(a) WHEN FALSE THEN F(b) END</c> with <c>TRUE</c> for a branch
    /// that has none; for a field of a row that is an element (<see cref="IsFieldOfRowElement"/>),
    /// <c>r IS NOT NULL</c> of the row it is read from, as CEL fails on a field of a null row but
    /// a NULL field of a row that is present is CEL's <c>null</c>; for anything else
    /// <c>e IS NOT NULL</c>. <c>e</c> is written as an operand of <paramref name="comparison"/>
    /// is, its parameters bound again. The recursion follows the branches of conditionals only,
    /// each once.
    /// </summary>
    private Action? FailureTest(CelExprNode comparison, CelExprNode e)
    {
        if (HasNoFailureTest(e))
        {
            return null;
        }
        if (IsFieldOfRowElement(e))
        {
            CelExprNode row = e.Select().Operand;
            return () =>
            {
                Visit(row);
                _str.Append(" IS NOT NULL");
            };
        }
        if (e.Kind != CelExprKind.Call || e.Call().Function != CONDITIONAL)
        {
            return () =>
            {
                VisitMaybeNested(comparison, e);
                _str.Append(" IS NOT NULL");
            };
        }
        CelExprNode condition = e.Call().Args[0];
        Action? testA = FailureTest(comparison, e.Call().Args[1]);
        Action? testB = FailureTest(comparison, e.Call().Args[2]);
        return () =>
        {
            // The conditional counts one level toward the depth limit, as visiting it would.
            _depth++;
            try
            {
                CheckLimits();
                if (testA == null && testB == null)
                {
                    bool parens = !HasNoFailureTest(condition);
                    if (parens) _str.Append('(');
                    VisitPredicate(condition);
                    if (parens) _str.Append(')');
                    _str.Append(" IS NOT NULL");
                    return;
                }
                _str.Append("CASE ");
                VisitPredicate(condition);
                _str.Append(" WHEN TRUE THEN ");
                if (testA == null) _str.Append("TRUE"); else testA();
                _str.Append(" WHEN FALSE THEN ");
                if (testB == null) _str.Append("TRUE"); else testB();
                _str.Append(" END");
            }
            finally
            {
                _depth--;
            }
        };
    }

    /// <summary>
    /// Whether <paramref name="e"/> needs no failure test (<see cref="FailureTest"/>): it does
    /// not fail in CEL, and its NULL is CEL's <c>null</c>. A literal, a variable of the
    /// environment or an element, or a field of a row-typed variable (<c>product.name</c>) that
    /// is not a step into JSON. A field of a row that is an element of a list of rows is not:
    /// the row may be NULL (<see cref="IsFieldOfRowElement"/>).
    /// </summary>
    private bool HasNoFailureTest(CelExprNode e)
    {
        switch (e.Kind)
        {
            case CelExprKind.Constant:
            case CelExprKind.Ident:
                return true;
            case CelExprKind.Select:
                return IsFieldOfRow(e) && !_comprehensionVars.Contains(e.Select().Operand.Ident().Name);
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether <paramref name="e"/> is a field of a native row (not a JSON object whose fields
    /// are JSON access) named by an identifier: a row-typed variable or an element of a list of
    /// rows.
    /// </summary>
    private bool IsFieldOfRow(CelExprNode e)
    {
        if (e.Kind != CelExprKind.Select)
        {
            return false;
        }
        CelSelectNode sel = e.Select();
        return !sel.TestOnly && !ShouldUseJSONPath(e) && sel.Operand.Kind == CelExprKind.Ident
            && !IsJSONElementVar(sel.Operand.Ident().Name)
            && GetType(sel.Operand)?.Kind == CelTypeKind.Struct;
    }

    /// <summary>
    /// Whether <paramref name="e"/> is a field of a row that is the element of a comprehension
    /// over a list of rows (<c>r.name</c>, <c>r</c> in <c>recs</c>): the row may be NULL, where
    /// CEL fails, so its failure test is <c>r IS NOT NULL</c> (conformance SPEC.md,
    /// "Comprehensions on Spark").
    /// </summary>
    private bool IsFieldOfRowElement(CelExprNode e) =>
        IsFieldOfRow(e) && _comprehensionVars.Contains(e.Select().Operand.Ident().Name);

    /// <summary>
    /// Where comprehensions are higher-order functions (Spark), whether <paramref name="column"/>,
    /// a nullable column, is the element of a comprehension and <paramref name="other"/> an
    /// expression that is not a literal: Spark's <c>exists()</c> is NULL where its predicate is
    /// NULL on an element, so the element is compared null-safely whatever the other operand is
    /// (<c>l &lt;=&gt; concat(product.name, '!')</c>; conformance SPEC.md, "Comprehensions on
    /// Spark").
    /// </summary>
    private bool IsElementBesideExpression(CelExprNode column, CelExprNode other) =>
        _dialect.WritesComprehensionsAsHigherOrderFunctions
        && column.Kind == CelExprKind.Ident && _comprehensionVars.Contains(column.Ident().Name)
        && other.Kind != CelExprKind.Constant;

    /// <summary>
    /// Writes <c>x == v</c> or <c>x != v</c>, <c>x</c> or <c>v</c> a nullable column, so that a
    /// NULL column compares as CEL's <c>null</c>: through
    /// <see cref="IDialect.WriteNullSafeComparison"/> (<c>x IS DISTINCT FROM v</c>,
    /// <c>NOT (x &lt;=&gt; v)</c>, <c>x IS NOT v</c>). Where the dialect pushes a negation down
    /// (OpenSearch), <c>x != v</c> is <c>NOT x = v</c>, a <c>must_not</c> query that selects a
    /// document with no <c>x</c>, as CEL's <c>null != v</c> is true; <c>x == v</c> is plain
    /// except in a conditional, which runs as a script, where <c>x = v</c> is NULL for a missing
    /// <c>x</c>: there it is <c>x IS NOT NULL AND x = v</c>. Returns false, having written
    /// nothing, where <c>x == v</c> keeps its plain form.
    /// </summary>
    private bool WriteNullSafeComparison(CelExprNode expr, bool isEquals)
    {
        CelExprNode lhs = expr.Call().Args[0];
        CelExprNode rhs = expr.Call().Args[1];
        if (!_dialect.PushesNegationDown)
        {
            _dialect.WriteNullSafeComparison(_str, !isEquals,
                () => VisitMaybeNested(expr, lhs), () => VisitMaybeNested(expr, rhs));
            return true;
        }
        if (!isEquals)
        {
            _str.Append("NOT ");
        }
        else if (_searchValueDepth > 1)
        {
            // Inside a conditional (VisitCall has counted the comparison itself).
            foreach (CelExprNode operand in new[] { lhs, rhs })
            {
                if (IsNullableColumn(operand))
                {
                    Visit(operand);
                    _str.Append(" IS NOT NULL AND ");
                }
            }
        }
        else
        {
            return false;
        }
        VisitMaybeNested(expr, lhs);
        _str.Append(" = ");
        VisitMaybeNested(expr, rhs);
        return true;
    }

    /// <summary>
    /// Writes <c>e == b</c> or <c>e != b</c>, <c>b</c> a boolean literal and <c>e</c> a boolean
    /// expression that is not a column, a literal or a JSON value. Such an <c>e</c> is NULL only
    /// where CEL fails, and <c>IS</c> gives a value for NULL: <c>e IS NOT TRUE</c> and
    /// <c>NOT (e IS FALSE)</c> are true there. So <c>e != b</c> is <c>(e) != B</c> wherever it
    /// is, and <c>e == b</c> <c>(e) = B</c> away from the top; at the top <c>e IS B</c> selects
    /// the same rows and is kept. Where the dialect pushes a negation down (OpenSearch) the
    /// literal is in lower case. Returns false, having written nothing, where the comparison
    /// keeps its form (conformance SPEC.md, "Comparisons with true and false").
    /// </summary>
    private bool WriteBoolLiteralComparison(CelExprNode expr, bool isEquals, bool top)
    {
        CelExprNode lhs = expr.Call().Args[0];
        CelExprNode rhs = expr.Call().Args[1];
        if (!IsBoolLiteral(rhs) || IsBoolLiteral(lhs) || IsBooleanField(lhs) || IsJsonValueAccess(lhs)
            || (isEquals && top))
        {
            return false;
        }
        // (e) is a group of its own: on DuckDB a JSON access that begins it is bare.
        _str.Append('(');
        long savedGroupStart = _groupStartId;
        _groupStartId = lhs.Id;
        Visit(lhs);
        _groupStartId = savedGroupStart;
        _str.Append(isEquals ? ") = " : ") != ");
        bool value = rhs.Constant().BooleanValue;
        _str.Append(_dialect.PushesNegationDown ? (value ? "true" : "false") : (value ? "TRUE" : "FALSE"));
        return true;
    }

    /// <summary>
    /// Whether <paramref name="expr"/> is a list column: a variable of the environment declared
    /// as a list, not a JSON variable nor an iteration variable. A NULL one is CEL's
    /// <c>null</c>, on which every operation fails (conformance SPEC.md, "NULL list columns").
    /// </summary>
    private bool IsListColumn(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Ident)
        {
            return false;
        }
        string name = expr.Ident().Name;
        return !_comprehensionVars.Contains(name) && !_jsonVariables.Contains(name) && IsListType(GetType(expr));
    }

    /// <summary>
    /// The list <paramref name="expr"/> is computed from, where it is <c>map()</c> or
    /// <c>filter()</c> of a list, followed through a chain of them
    /// (<c>l.filter(x, p).map(y, e)</c> is computed from <c>l</c>); otherwise null.
    /// </summary>
    private CelExprNode? MapOrFilterSource(CelExprNode expr)
    {
        CelExprNode? source = null;
        while (expr.Kind == CelExprKind.Comprehension
            && IdentifyComprehension(expr.Comprehension()) is ComprehensionKind.MAP or ComprehensionKind.FILTER)
        {
            expr = expr.Comprehension().IterRange;
            source = expr;
        }
        return source;
    }

    /// <summary>
    /// Whether <paramref name="source"/> may be NULL where CEL fails, so that the size of
    /// <c>map()</c>/<c>filter()</c> of it is guarded and its NULL test (<see cref="NullTest"/>)
    /// is <c>&lt;source&gt; IS NOT NULL</c>: a list read from a JSON key, a split, or a list column
    /// that may be NULL (<see cref="IsNullableListColumn"/>).
    /// </summary>
    private bool GuardsNullableList(CelExprNode source)
    {
        // A list read from a JSON key, NULL where the key is missing, and a split, whose string
        // may be NULL, may be NULL on every dialect: BigQuery stores no NULL array, but a JSON
        // value or a string may be NULL, and UNNEST of NULL gives no rows (suite v0.21.0).
        return IsJsonKeyList(source)
            || (source.Kind == CelExprKind.Call && source.Call().Function == SPLIT)
            || IsNullableListColumn(source);
    }

    /// <summary>
    /// Whether <paramref name="list"/> is a list column that may be NULL, whatever declares it
    /// (conformance SPEC.md, "NULL list columns"): a repeated JSON field of a row-typed variable
    /// (<see cref="IsRepeatedJsonField"/>), which may be NULL on every dialect, BigQuery included;
    /// or, where the dialect's lists may be NULL (<see cref="IDialect.ListColumnsMayBeNull"/>), a
    /// list column (<see cref="IsListColumn"/>) or a native list field of a row-typed variable
    /// (<see cref="IsNativeListField"/>, <c>product.sizes</c>).
    /// </summary>
    private bool IsNullableListColumn(CelExprNode list) =>
        IsRepeatedJsonField(list)
        || (_dialect.ListColumnsMayBeNull && (IsListColumn(list) || IsNativeListField(list)));

    /// <summary>
    /// The NULL test (<see cref="NullTest"/>) that guards membership in the concatenation
    /// <paramref name="collection"/> away from the top, where <c>IN UNNEST</c> or <c>= ANY</c> of
    /// a NULL list is false. A list column has no test where the dialect stores no NULL list
    /// (BigQuery), so there only the conditions are tested:
    /// <c>CASE adult WHEN TRUE THEN (age &gt; 30) IS NOT NULL WHEN FALSE THEN TRUE END</c>
    /// (conformance SPEC.md, "NULL lists in a concatenation",
    /// <c>arrays/concatenation_nested_conditional_membership_negated</c>).
    /// </summary>
    private Action? ConcatenationMembershipTest(CelExprNode collection) => NullTest(collection);

    /// <summary>
    /// Whether <paramref name="list"/> is a repeated JSON field of a row-typed variable
    /// (<c>product.notes</c>, <c>product.items</c>): a JSON column the schema declares repeated.
    /// </summary>
    private bool IsRepeatedJsonField(CelExprNode list) =>
        list.Kind == CelExprKind.Select && !list.Select().TestOnly && !ShouldUseJSONPath(list)
        && IsSchemaJSONValue(list) && IsJSONArrayField(list);

    /// <summary>
    /// Whether <paramref name="list"/> is a list-typed field of a row-typed variable that is not
    /// held in JSON (<c>product.sizes</c>).
    /// </summary>
    private bool IsNativeListField(CelExprNode list)
    {
        if (list.Kind != CelExprKind.Select || list.Select().TestOnly || !IsListType(GetType(list)))
        {
            return false;
        }
        CelExprNode operand = list.Select().Operand;
        return operand.Kind == CelExprKind.Ident
            && !_comprehensionVars.Contains(operand.Ident().Name)
            && GetType(operand)?.Kind == CelTypeKind.Struct
            && !ShouldUseJSONPath(list) && !IsSchemaJSONValue(list);
    }

    /// <summary>
    /// Writes <c>size(c ? a : b)</c> as <c>CASE c WHEN TRUE THEN size(a) WHEN FALSE THEN size(b)
    /// END</c>, each size as on its own, so that a NULL list in a branch gives NULL and a
    /// <c>filter()</c> in a branch is guarded there (conformance SPEC.md, "NULL list columns").
    /// <c>c</c> is written as the condition of a conditional is (<see cref="VisitCallConditional"/>).
    /// The conditional counts one level toward the depth limit, as visiting it would.
    /// </summary>
    private void WriteConditionalSize(CelExprNode conditional)
    {
        CelCallNode call = conditional.Call();
        bool value = _dialect.ExistsAsFieldPredicate;
        _depth++;
        if (value) _searchValueDepth++;
        try
        {
            CheckLimits();
            _str.Append("CASE ");
            VisitPredicate(call.Args[0]);
            _str.Append(" WHEN TRUE THEN ");
            WriteSize(call.Args[1]);
            _str.Append(" WHEN FALSE THEN ");
            WriteSize(call.Args[2]);
            _str.Append(" END");
        }
        finally
        {
            if (value) _searchValueDepth--;
            _depth--;
        }
    }

    /// <summary>
    /// Whether a comprehension or (<paramref name="membership"/>) a membership test over
    /// <paramref name="range"/> is guarded, <c>CASE WHEN &lt;column&gt; IS NOT NULL THEN ... END</c>,
    /// as <paramref name="range"/> is a list column that may be NULL
    /// (<see cref="IsNullableListColumn"/>). A membership test is not guarded where the
    /// dialect's membership is NULL for a NULL list already
    /// (<see cref="IDialect.ListMembershipPropagatesNull"/>; for a repeated JSON field,
    /// <see cref="IDialect.JsonColumnMembershipNeedsGuard"/>).
    /// </summary>
    private bool GuardsListColumn(CelExprNode range, bool membership)
    {
        if (IsRepeatedJsonField(range))
        {
            return !membership || _dialect.JsonColumnMembershipNeedsGuard;
        }
        return IsNullableListColumn(range) && !(membership && _dialect.ListMembershipPropagatesNull);
    }

    /// <summary>
    /// Writes what <paramref name="write"/> writes, in <c>CASE WHEN &lt;column&gt; IS NOT NULL
    /// THEN ... END</c> where <paramref name="guard"/> is set, so that it is NULL where the list
    /// column <paramref name="column"/> is.
    /// </summary>
    private void WriteListColumnGuarded(CelExprNode column, bool guard, Action write)
    {
        if (!guard)
        {
            write();
            return;
        }
        _str.Append("CASE WHEN ");
        Visit(column);
        _str.Append(" IS NOT NULL THEN ");
        write();
        _str.Append(" END");
    }

    /// <summary>
    /// Writes <c>x in []</c>, <c>x</c> a field of an iteration variable, which
    /// <see cref="FoldEmptyLists"/> leaves in place. It is false, written as the literal false
    /// is, at the top of the condition; away from it, where <c>x</c> is a JSON value that may
    /// be missing, it is <c>CASE WHEN x IS NOT NULL THEN FALSE END</c>, NULL where CEL fails on
    /// <c>x</c> (conformance SPEC.md, "Empty lists"). <see cref="VisitCallIn"/> has tested a dyn
    /// <c>x</c> for JSON null already.
    /// </summary>
    private void WriteEmptyListMembership(CelExprNode elem, bool top)
    {
        if (!top && !_dialect.PushesNegationDown && IsJsonValueAccess(elem))
        {
            _str.Append("CASE WHEN ");
            Visit(elem);
            _str.Append(" IS NOT NULL THEN FALSE END");
            return;
        }
        _dialect.WriteConstantCondition(_str, false);
    }

    // ========================================================================
    // VisitCallFunc - Named Function Calls
    // ========================================================================

    /// <summary>Dispatches named function calls (contains, startsWith, size, int, string, etc.)</summary>
    private void VisitCallFunc(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        string fun = call.Function;

        switch (fun)
        {
            case CONTAINS: CallContains(expr); break;
            case STARTS_WITH: CallStartsWith(expr); break;
            case ENDS_WITH: CallEndsWith(expr); break;
            case MATCHES: CallMatches(expr); break;
            case SIZE: CallSize(expr); break;
            case LOWER_ASCII: CallLowerAscii(expr); break;
            case UPPER_ASCII: CallUpperAscii(expr); break;
            case TRIM: CallTrim(expr); break;
            case CHAR_AT: CallCharAt(expr); break;
            case INDEX_OF: CallIndexOf(expr); break;
            case LAST_INDEX_OF: CallLastIndexOf(expr); break;
            case SUBSTRING: CallSubstring(expr); break;
            case REPLACE: CallReplace(expr); break;
            case REVERSE: CallReverse(expr); break;
            case SPLIT: CallSplit(expr); break;
            case JOIN: CallJoin(expr); break;
            case FORMAT: CallFormat(expr); break;
            case TYPE_CONVERT_BOOL:
            case TYPE_CONVERT_BYTES:
            case TYPE_CONVERT_DOUBLE:
            case TYPE_CONVERT_INT:
            case TYPE_CONVERT_STRING:
            case TYPE_CONVERT_UINT: CallCasting(expr); break;
            case TYPE_CONVERT_DURATION: CallDuration(expr); break;
            case TYPE_CONVERT_TIMESTAMP: CallTimestampFromString(expr); break;
            case SQL_DATE:
            case SQL_TIME:
            case SQL_DATETIME:
            case SQL_CURRENT_DATE:
            case SQL_CURRENT_DATETIME: CallSqlDateTime(expr); break;
            case SQL_INTERVAL: CallInterval(expr); break;
            case TIME_GET_FULL_YEAR:
            case TIME_GET_MONTH:
            case TIME_GET_DATE:
            case TIME_GET_HOURS:
            case TIME_GET_MINUTES:
            case TIME_GET_SECONDS:
            case TIME_GET_MILLISECONDS:
            case TIME_GET_DAY_OF_YEAR:
            case TIME_GET_DAY_OF_MONTH:
            case TIME_GET_DAY_OF_WEEK: CallExtractFromTimestamp(expr); break;
            default:
                throw ConversionException.Of(
                    ErrorMessages.UnsupportedExpression,
                    "unsupported function: " + fun);
        }
    }

    // ========================================================================
    // String Functions
    // ========================================================================

    /// <summary>Converts str.contains(substr) to POSITION(substr IN str) &gt; 0.</summary>
    /// <remarks><paramref name="negated"/> (only where the dialect pushes negation down) writes its negation.</remarks>
    private void CallContains(CelExprNode expr, bool negated = false)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "contains() requires a target");
        CelExprNode needle = call.Args[0];

        if (negated)
        {
            _dialect.WriteNegatedContains(_str, () => Visit(target), () => Visit(needle));
            return;
        }
        _dialect.WriteContains(_str,
                () => Visit(target),
                () => Visit(needle));
    }

    /// <summary>
    /// Writes <c>startsWith()</c> (<paramref name="prefix"/>) or <c>endsWith()</c> with the
    /// dialect's own form where it does not use <c>LIKE</c> (<see cref="IDialect.AffixMatchUsesLike"/>).
    /// The affix is taken as it is: a literal is written by <see cref="IDialect.WriteStringLiteral"/>,
    /// inline also in parameterized mode, as a <c>LIKE</c> pattern is.
    /// </summary>
    private void WriteAffixMatch(CelExprNode target, CelExprNode affix, bool prefix, bool negated)
    {
        SqlWriter writeAffix = IsStringLiteral(affix)
            ? () => _dialect.WriteStringLiteral(_str, affix.Constant().StringValue)
            : () => Visit(affix);
        if (prefix)
        {
            _dialect.WriteStartsWith(_str, () => Visit(target), writeAffix, negated);
        }
        else
        {
            _dialect.WriteEndsWith(_str, () => Visit(target), writeAffix, negated);
        }
    }

    /// <summary>Fails for a negated <c>LIKE</c> affix match: no dialect that pushes negation down uses one.</summary>
    private void RefuseNegatedLikeAffix(string name) =>
        throw UnsupportedFeature("a negated " + name + "() is not supported by the " + _dialect.Name.Value()
            + " dialect, which pushes NOT down but writes it with LIKE");

    /// <summary>Converts str.startsWith(prefix) to str LIKE 'prefix%' ESCAPE.</summary>
    private void CallStartsWith(CelExprNode expr, bool negated = false)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "startsWith() requires a target");
        CelExprNode prefix = call.Args[0];

        if (!_dialect.AffixMatchUsesLike)
        {
            WriteAffixMatch(target, prefix, true, negated);
            return;
        }
        if (negated)
        {
            RefuseNegatedLikeAffix("startsWith");
        }

        if (IsStringLiteral(prefix))
        {
            string pattern = EscapeLikePattern(prefix.Constant().StringValue);
            Visit(target);
            _str.Append(" LIKE ");
            _dialect.WriteStringLiteral(_str, pattern + "%");
            _dialect.WriteLikeEscape(_str);
        }
        else
        {
            // A prefix that is not a literal: its wildcards are escaped in SQL.
            Visit(target);
            _str.Append(" LIKE ");
            _dialect.WriteLikePatternConcat(_str,
                    () => WriteEscapedLikeValue(prefix),
                    () => _dialect.WriteStringLiteral(_str, "%"));
            _dialect.WriteLikeEscape(_str);
        }
    }

    /// <summary>Converts str.endsWith(suffix) to str LIKE '%suffix' ESCAPE.</summary>
    private void CallEndsWith(CelExprNode expr, bool negated = false)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "endsWith() requires a target");
        CelExprNode suffix = call.Args[0];

        if (!_dialect.AffixMatchUsesLike)
        {
            WriteAffixMatch(target, suffix, false, negated);
            return;
        }
        if (negated)
        {
            RefuseNegatedLikeAffix("endsWith");
        }

        if (IsStringLiteral(suffix))
        {
            string pattern = EscapeLikePattern(suffix.Constant().StringValue);
            Visit(target);
            _str.Append(" LIKE ");
            _dialect.WriteStringLiteral(_str, "%" + pattern);
            _dialect.WriteLikeEscape(_str);
        }
        else
        {
            // A suffix that is not a literal: its wildcards are escaped in SQL, as for
            // startsWith(). (RIGHT() does not exist on SQLite.)
            Visit(target);
            _str.Append(" LIKE ");
            _dialect.WriteLikePatternConcat(_str,
                    () => _dialect.WriteStringLiteral(_str, "%"),
                    () => WriteEscapedLikeValue(suffix));
            _dialect.WriteLikeEscape(_str);
        }
    }

    /// <summary>
    /// Writes a string expression with the LIKE wildcards in its value escaped, in SQL:
    /// <c>REPLACE(REPLACE(REPLACE(x, '\', '\\'), '%', '\%'), '_', '\_')</c>, each literal
    /// written by the dialect. The counterpart of <see cref="EscapeLikePattern"/> for a value
    /// that is not a literal.
    /// </summary>
    private void WriteEscapedLikeValue(CelExprNode value)
    {
        _str.Append("REPLACE(REPLACE(REPLACE(");
        Visit(value);
        foreach ((string from, string to) in new[] { ("\\", "\\\\"), ("%", "\\%"), ("_", "\\_") })
        {
            _str.Append(", ");
            _dialect.WriteStringLiteral(_str, from);
            _str.Append(", ");
            _dialect.WriteStringLiteral(_str, to);
            _str.Append(')');
        }
    }

    /// <summary>
    /// Converts str.matches(regex), or the function form matches(str, regex), to the
    /// dialect-specific regex match. <paramref name="negated"/> (only where the dialect pushes
    /// negation down) writes its negation.
    /// </summary>
    private void CallMatches(CelExprNode expr, bool negated = false)
    {
        CelCallNode call = expr.Call();
        CelExprNode target;
        CelExprNode pattern;
        if (call.Target != null && call.Args.Count == 1)
        {
            target = call.Target;
            pattern = call.Args[0];
        }
        else if (call.Target == null && call.Args.Count == 2)
        {
            target = call.Args[0];
            pattern = call.Args[1];
        }
        else
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    "matches() takes a string and a pattern: s.matches(re) or matches(s, re)");
        }

        if (!_dialect.SupportsRegex)
        {
            throw ConversionException.Of(
                    ErrorMessages.UnsupportedExpression,
                    "regex matching is not supported by dialect " + _dialect.Name);
        }

        if (IsStringLiteral(pattern))
        {
            string re2Pattern = pattern.Constant().StringValue;
            RegexResult result = _dialect.ConvertRegex(re2Pattern);
            if (negated)
            {
                _dialect.WriteNegatedRegexMatch(_str, () => Visit(target), result.Pattern, result.CaseInsensitive);
            }
            else
            {
                _dialect.WriteRegexMatch(_str, () => Visit(target), result.Pattern, result.CaseInsensitive);
            }
        }
        else if (negated)
        {
            _dialect.WriteNegatedRegexMatchDynamic(_str, () => Visit(target), () => Visit(pattern));
        }
        else
        {
            // A pattern that is not a literal (a column, say) goes to the engine unchanged.
            _dialect.WriteRegexMatchDynamic(_str, () => Visit(target), () => Visit(pattern));
        }
    }

    /// <summary>Converts size(x) or x.size() to LENGTH(x) for strings or ARRAY_LENGTH for arrays.</summary>
    private void CallSize(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target;
        if (call.Target != null)
        {
            target = call.Target;
        }
        else if (call.Args.Count != 0)
        {
            target = call.Args[0];
        }
        else
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments, "size() requires an argument");
        }
        WriteSize(target);
    }

    /// <summary>
    /// Writes <c>size(target)</c> (conformance SPEC.md, "NULL list columns"): <c>size([])</c> is
    /// <c>0</c>; <c>size(c ? a : b)</c> is the conditional of the two sizes, each written as on
    /// its own (<see cref="WriteConditionalSize"/>); <c>size(a + b)</c> of two lists has no
    /// <c>COALESCE</c>; <c>size()</c> of <c>map()</c>/<c>filter()</c> of a list that may be NULL
    /// is guarded (<see cref="GuardsNullableList"/>).
    /// </summary>
    private void WriteSize(CelExprNode written)
    {
        // An empty literal operand of a concatenation is left out (SPEC.md, "NULL lists in a
        // concatenation"): size(l + []) is size(l).
        CelExprNode target = WithoutEmptyListOperands(written);
        CelTypeRef? targetType = GetType(target);

        if (target.Kind == CelExprKind.List && target.List().Elements.Count == 0)
        {
            // The length of an empty literal list is the number 0, on every dialect: PostgreSQL
            // cannot type ARRAY[], and OpenSearch has no array length.
            _str.Append('0');
            return;
        }
        if (IsListType(targetType) && target.Kind == CelExprKind.Call && target.Call().Function == CONDITIONAL)
        {
            WriteConditionalSize(target);
            return;
        }

        // JSON array size: a column the schema marks as a repeated JSON column, or a list
        // inside a JSON column or variable, which is read as JSON, not as text.
        // A dyn value under a JSON column is taken to be a list, as membership and
        // comprehensions over it take it: its size is the length of the JSON array, read as
        // JSON (conformance SPEC.md, "JSON lists", size()).
        if ((IsSchemaJSONValue(target) && IsJSONArrayField(target))
            || (IsListType(targetType) && ShouldUseJSONPath(target))
            || IsDynJsonList(target)
            || (targetType?.Kind == CelTypeKind.Dyn && IsJsonListIndex(target)))
        {
            _dialect.WriteJsonArrayLength(_str, IsJsonbSource(target), () => VisitJSONArray(target));
            return;
        }

        // The size of a split(): NULL for a NULL string, as CEL fails on null.split(), so no
        // COALESCE(..., 0) (conformance SPEC.md, "Splitting a string"; strings/split_size).
        if (IsListType(targetType) && target.Kind == CelExprKind.Call && target.Call().Function == SPLIT)
        {
            _dialect.WriteSplitLength(_str, () => Visit(target));
            return;
        }

        // Array size
        if (target.Kind == CelExprKind.Comprehension && _dialect.WritesComprehensionsAsHigherOrderFunctions)
        {
            // transform() or filter() of a NULL list is NULL, and so is its size, as CEL fails
            // (conformance SPEC.md, "Comprehensions on Spark"): no COALESCE.
            _dialect.WriteSplitLength(_str, () => Visit(target));
            return;
        }
        if (IsListType(targetType))
        {
            int dimension = GetArrayDimension(target);
            // The length of a list column is NULL for a NULL column, as CEL fails on
            // size(null) (conformance SPEC.md, "NULL list columns").
            if (dimension == 1 && IsListColumn(target))
            {
                // A list of lists counts its inner lists (SPEC.md, "Lists of lists").
                if (IsListType(targetType!.ElemType))
                {
                    _dialect.WriteNestedListLength(_str, () => Visit(target));
                }
                else
                {
                    _dialect.WriteListLength(_str, () => Visit(target));
                }
                return;
            }
            // size() of map()/filter() of a list that may be NULL: the subquery over a NULL
            // list gives an empty list, whose length is 0, where CEL fails. So it is NULL
            // there, CASE WHEN T(source) THEN <size> END, the source found through any chain of
            // map()/filter(), T its NULL test (NullTest), which a computed list has too
            // (conformance SPEC.md, "NULL list columns", "NULL lists in a concatenation").
            CelExprNode? source = MapOrFilterSource(target);
            Action? sourceTest = source == null ? null : NullTest(source);
            if (sourceTest != null)
            {
                _str.Append("CASE WHEN ");
                sourceTest();
                _str.Append(" THEN ");
                _dialect.WriteArrayLength(_str, dimension, () => Visit(target));
                _str.Append(" END");
                return;
            }
            if (target.Kind == CelExprKind.Call && target.Call().Function == ADD)
            {
                // The length of a concatenation, NULL where a list is: no COALESCE, which made
                // two NULL lists 0 (conformance SPEC.md, "NULL list columns").
                _dialect.WriteConcatenationLength(_str, GetType(target)?.ElemType?.Kind == CelTypeKind.List,
                    () => Visit(target));
                return;
            }
            _dialect.WriteArrayLength(_str, dimension, () => Visit(target));
            return;
        }

        // Map size
        if (IsMapType(targetType))
        {
            // For maps/JSON objects: use json_object_keys count
            _str.Append("(SELECT COUNT(*) FROM jsonb_object_keys(");
            Visit(target);
            _str.Append("))");
            return;
        }

        // Byte length, chosen by the checked type. A bytes literal here has nothing else to
        // give it a type, so it is written as a binary value by itself.
        if (targetType != null && targetType.Kind == CelTypeKind.Bytes)
        {
            if (target.Kind == CelExprKind.Constant && target.Constant().Kind == CelConstantKind.BytesValue)
            {
                byte[] bytes = target.Constant().BytesValue;
                _dialect.WriteBytesLength(_str, () => WriteBytesConstant(bytes, typed: true));
            }
            else
            {
                _dialect.WriteBytesLength(_str, () => Visit(target));
            }
            return;
        }

        // String length, in characters
        _dialect.WriteStringLength(_str, () => Visit(target));
    }

    /// <summary>Converts str.lowerAscii() to LOWER(str).</summary>
    private void CallLowerAscii(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "lowerAscii() requires a target");
        _str.Append("LOWER(");
        Visit(target);
        _str.Append(')');
    }

    /// <summary>Converts str.upperAscii() to UPPER(str).</summary>
    private void CallUpperAscii(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "upperAscii() requires a target");
        _str.Append("UPPER(");
        Visit(target);
        _str.Append(')');
    }

    /// <summary>Converts str.trim() to TRIM(str).</summary>
    private void CallTrim(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "trim() requires a target");
        _str.Append("TRIM(");
        Visit(target);
        _str.Append(')');
    }

    /// <summary>Converts str.charAt(idx) to SUBSTRING(str, idx+1, 1).</summary>
    private void CallCharAt(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "charAt() requires a target");
        CelExprNode index = call.Args[0];

        _str.Append("SUBSTRING(");
        Visit(target);
        _str.Append(", ");
        if (index.Kind == CelExprKind.Constant && index.Constant().Kind == CelConstantKind.Int64Value)
        {
            _str.Append(index.Constant().Int64Value + 1);
        }
        else
        {
            _dialect.WriteSubstringIntArg(_str, () => Visit(index), grouped: false);
            _str.Append(" + 1");
        }
        _str.Append(", 1)");
    }

    /// <summary>
    /// Converts str.indexOf(substr) to a CASE WHEN POSITION expression.
    /// Returns -1 if not found, otherwise the 0-based index.
    /// </summary>
    private void CallIndexOf(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "indexOf() requires a target");
        CelExprNode needle = call.Args[0];

        if (call.Args.Count == 1)
        {
            // indexOf(substr) with no offset
            _str.Append("CASE WHEN ");
            _dialect.WriteStringPosition(_str, () => Visit(needle), () => Visit(target));
            _str.Append(" > 0 THEN ");
            _dialect.WriteStringPosition(_str, () => Visit(needle), () => Visit(target));
            _str.Append(" - 1 ELSE -1 END");
        }
        else
        {
            // indexOf(substr, offset) (conformance SPEC.md, "indexOf with an offset"): search
            // SUBSTRING(s, offset + 1) and add the offset back. A literal offset is folded
            // into the position, SUBSTRING(s, 4) for 3, as substring() folds a literal start;
            // long.MaxValue, whose + 1 does not fit, is left to SQL.
            CelExprNode offset = call.Args[1];
            CheckNonNegativeOffset(offset, "indexOf");
            bool foldOffset = offset.Kind == CelExprKind.Constant
                    && offset.Constant().Kind == CelConstantKind.Int64Value
                    && offset.Constant().Int64Value < long.MaxValue;
            void WriteRest()
            {
                _str.Append("SUBSTRING(");
                Visit(target);
                _str.Append(", ");
                if (foldOffset)
                {
                    _str.Append(offset.Constant().Int64Value + 1);
                }
                else
                {
                    _dialect.WriteSubstringIntArg(_str, () => Visit(offset), grouped: false);
                    _str.Append(" + 1");
                }
                _str.Append(')');
            }
            _str.Append("CASE WHEN ");
            _dialect.WriteStringPosition(_str, () => Visit(needle), WriteRest);
            _str.Append(" > 0 THEN ");
            _dialect.WriteStringPosition(_str, () => Visit(needle), WriteRest);
            _str.Append(" + ");
            bool literalOffset = offset.Kind == CelExprKind.Constant
                    && offset.Constant().Kind == CelConstantKind.Int64Value;
            if (!literalOffset && _dialect.CastsIndexOfOffsetSum)
            {
                _dialect.WriteSubstringIntArg(_str, () => Visit(offset), grouped: false);
            }
            else
            {
                Visit(offset);
            }
            _str.Append(" - 1 ELSE -1 END");
        }
    }

    /// <summary>
    /// Converts str.lastIndexOf(substr) and str.lastIndexOf(substr, offset) using REVERSE and
    /// POSITION: the position of the reversed substring in the reversed string, counted back
    /// from the end.
    /// </summary>
    /// <remarks>
    /// With an offset the result is the last match that <em>starts</em> at or before the
    /// offset (conformance SPEC.md, "<c>lastIndexOf</c> with an offset"). That is the last
    /// match in the prefix that ends where a match starting at the offset would end,
    /// <c>p = SUBSTRING(s, 1, offset + LENGTH(sub))</c>, so a match that starts at the offset
    /// and runs past it counts; an offset at or past the end of the string gives -1 (the
    /// <c>LENGTH(s) &gt; offset</c> test), and a literal negative offset, which CEL rejects,
    /// fails to convert:
    /// <code>
    /// CASE WHEN LENGTH(s) &gt; offset AND POSITION(REVERSE(sub) IN REVERSE(p)) &gt; 0
    ///   THEN LENGTH(p) - POSITION(REVERSE(sub) IN REVERSE(p)) - LENGTH(sub) + 1 ELSE -1 END
    /// </code>
    /// </remarks>
    private void CallLastIndexOf(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "lastIndexOf() requires a target");
        CelExprNode needle = call.Args[0];

        if (call.Args.Count == 1)
        {
            // lastIndexOf(substr) with no offset
            void WritePos() => _dialect.WriteStringPosition(_str,
                    () => _dialect.WriteReverse(_str, () => Visit(needle)),
                    () => _dialect.WriteReverse(_str, () => Visit(target)));
            _str.Append("CASE WHEN ");
            WritePos();
            _str.Append(" > 0 THEN ");
            _dialect.WriteStringLength(_str, () => Visit(target));
            _str.Append(" - ");
            WritePos();
            _str.Append(" - ");
            _dialect.WriteStringLength(_str, () => Visit(needle));
            _str.Append(" + 1 ELSE -1 END");
        }
        else
        {
            CelExprNode offset = call.Args[1];
            CheckNonNegativeOffset(offset, "lastIndexOf");
            void WritePrefix()
            {
                _str.Append("SUBSTRING(");
                Visit(target);
                _str.Append(", 1, ");
                _dialect.WriteSubstringIntArg(_str, () => Visit(offset), grouped: false);
                _str.Append(" + ");
                _dialect.WriteStringLength(_str, () => Visit(needle));
                _str.Append(')');
            }
            void WritePos() => _dialect.WriteStringPosition(_str,
                    () => _dialect.WriteReverse(_str, () => Visit(needle)),
                    () => _dialect.WriteReverse(_str, WritePrefix));
            _str.Append("CASE WHEN ");
            _dialect.WriteStringLength(_str, () => Visit(target));
            _str.Append(" > ");
            Visit(offset);
            _str.Append(" AND ");
            WritePos();
            _str.Append(" > 0 THEN ");
            _dialect.WriteStringLength(_str, WritePrefix);
            _str.Append(" - ");
            WritePos();
            _str.Append(" - ");
            _dialect.WriteStringLength(_str, () => Visit(needle));
            _str.Append(" + 1 ELSE -1 END");
        }
    }

    /// <summary>
    /// Rejects a literal negative offset of <c>indexOf()</c> or <c>lastIndexOf()</c>, on which
    /// CEL fails ("index out of range"), with <see cref="ErrorMessages.InvalidArguments"/>
    /// rather than emitting SQL that selects rows.
    /// </summary>
    private static void CheckNonNegativeOffset(CelExprNode offset, string function)
    {
        if (offset.Kind == CelExprKind.Constant && offset.Constant().Kind == CelConstantKind.Int64Value
                && offset.Constant().Int64Value < 0)
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    $"{function}() offset {offset.Constant().Int64Value} is negative");
        }
    }

    /// <summary>
    /// Converts str.substring(start) or str.substring(start, end) to SUBSTRING.
    /// CEL uses 0-based indexing; SQL uses 1-based.
    /// </summary>
    private void CallSubstring(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "substring() requires a target");
        CelExprNode start = call.Args[0];

        _str.Append("SUBSTRING(");
        Visit(target);
        _str.Append(", ");

        if (start.Kind == CelExprKind.Constant && start.Constant().Kind == CelConstantKind.Int64Value)
        {
            _str.Append(start.Constant().Int64Value + 1);
        }
        else
        {
            _dialect.WriteSubstringIntArg(_str, () => Visit(start), grouped: false);
            _str.Append(" + 1");
        }

        if (call.Args.Count > 1)
        {
            CelExprNode end = call.Args[1];
            _str.Append(", ");
            // Length = end - start (conformance SPEC.md, "SUBSTRING arguments"). Two literals
            // are folded; a literal start is subtracted as a number; any other start is
            // subtracted whole, LENGTH(name) - (LENGTH(name) - 2), not LENGTH(name) - LENGTH(name) - 2.
            bool startLiteral = start.Kind == CelExprKind.Constant && start.Constant().Kind == CelConstantKind.Int64Value;
            if (startLiteral && end.Kind == CelExprKind.Constant && end.Constant().Kind == CelConstantKind.Int64Value)
            {
                _str.Append(end.Constant().Int64Value - start.Constant().Int64Value);
            }
            else
            {
                _dialect.WriteSubstringIntArg(_str, () => Visit(end), grouped: false);
                _str.Append(" - ");
                if (startLiteral)
                {
                    _str.Append(start.Constant().Int64Value);
                }
                else
                {
                    _dialect.WriteSubstringIntArg(_str, () => Visit(start), grouped: true);
                }
            }
        }

        _str.Append(')');
    }

    /// <summary>Converts str.replace(old, new) to REPLACE(str, old, new).</summary>
    private void CallReplace(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "replace() requires a target");

        if (call.Args.Count < 2)
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    "replace() requires two arguments (old, new)");
        }

        CelExprNode oldStr = call.Args[0];
        CelExprNode newStr = call.Args[1];

        // Check for optional maxReplacements argument
        if (call.Args.Count > 2)
        {
            CelExprNode maxReplacements = call.Args[2];
            if (maxReplacements.Kind == CelExprKind.Constant
                    && maxReplacements.Constant().Kind == CelConstantKind.Int64Value
                    && maxReplacements.Constant().Int64Value == -1)
            {
                // -1 means replace all, which is the default
                _str.Append("REPLACE(");
                Visit(target);
                _str.Append(", ");
                Visit(oldStr);
                _str.Append(", ");
                Visit(newStr);
                _str.Append(')');
                return;
            }
            // Limited replacement not easily supported in SQL, fall through to REPLACE
        }

        _str.Append("REPLACE(");
        Visit(target);
        _str.Append(", ");
        Visit(oldStr);
        _str.Append(", ");
        Visit(newStr);
        _str.Append(')');
    }

    /// <summary>Converts str.reverse() to REVERSE(str).</summary>
    private void CallReverse(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target;
        if (call.Target != null)
        {
            target = call.Target;
        }
        else if (call.Args.Count != 0)
        {
            target = call.Args[0];
        }
        else
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments, "reverse() requires a target");
        }

        _dialect.WriteReverse(_str, () => Visit(target));
    }

    /// <summary>
    /// Converts <c>str.split(delim)</c> through <see cref="IDialect.WriteSplit"/> and
    /// <c>str.split(delim, n)</c> by the limit (conformance SPEC.md, "Splitting a string", "A
    /// limit"): the limit decides the form, so it must be an integer literal, written as a
    /// number and never bound; anything else throws <see cref="ErrorMessages.UnsupportedExpression"/>.
    /// A negative limit is no limit (<see cref="IDialect.WriteSplit"/>); 0 and more go to
    /// <see cref="IDialect.WriteSplitWithLimit"/>.
    /// </summary>
    private void CallSplit(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "split() requires a target");
        CelExprNode delim = call.Args[0];
        long limitVal = -1;

        if (call.Args.Count > 1)
        {
            CelExprNode limit = call.Args[1];
            if (limit.Kind != CelExprKind.Constant || limit.Constant().Kind != CelConstantKind.Int64Value)
            {
                throw ConversionException.Of(ErrorMessages.UnsupportedExpression,
                        "the limit of split() must be an integer literal");
            }
            limitVal = limit.Constant().Int64Value;
        }

        SqlWriter writeDelim = () => Visit(delim);
        // A dialect whose split reads the delimiter as a regular expression (Spark) gets a
        // literal delimiter quoted, inline or as the bound value, and cannot take one that is
        // not a literal (conformance SPEC.md, "Splitting a string", "The delimiter on Spark").
        // A limit of 0 or 1 does not write the delimiter.
        if (_dialect.SplitDelimiterIsRegex && (limitVal < 0 || limitVal >= 2))
        {
            if (delim.Kind != CelExprKind.Constant || delim.Constant().Kind != CelConstantKind.StringValue)
            {
                throw ConversionException.Of(ErrorMessages.UnsupportedDialectFeature,
                        "split() with a delimiter that is not a string literal is not supported in this dialect");
            }
            string quoted = _dialect.QuoteSplitDelimiter(delim.Constant().StringValue);
            writeDelim = () => WriteStringValue(quoted);
        }

        if (limitVal >= 0)
        {
            _dialect.WriteSplitWithLimit(_str, () => Visit(target), writeDelim, limitVal);
            return;
        }

        _dialect.WriteSplit(_str, () => Visit(target), writeDelim);
    }

    /// <summary>Converts list.join() or list.join(delim) to ARRAY_TO_STRING.</summary>
    private void CallJoin(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments, "join() requires a target");

        if (call.Args.Count == 0)
        {
            _dialect.WriteJoin(_str, () => Visit(target), null!);
        }
        else
        {
            CelExprNode delim = call.Args[0];
            _dialect.WriteJoin(_str, () => Visit(target), () => Visit(delim));
        }
    }

    /// <summary>
    /// Converts <c>"fmt".format([args...])</c> to the dialect's format function.
    /// Mirrors upstream cel2sql: format string must be a constant, args must be a
    /// list literal, only %s/%d/%f are supported, length is bounded.
    /// </summary>
    private void CallFormat(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode formatExpr;
        CelExprNode argsExpr;
        if (call.Target != null)
        {
            // Member form: "fmt".format(argsList) — exactly one argument expected.
            formatExpr = call.Target;
            if (call.Args.Count != 1)
            {
                throw ConversionException.Of(ErrorMessages.InvalidArguments,
                        "format() requires exactly one argument list, got " + call.Args.Count);
            }
            argsExpr = call.Args[0];
        }
        else if (call.Args.Count == 2)
        {
            // Free form: format(fmt, argsList) — exactly two arguments expected.
            formatExpr = call.Args[0];
            argsExpr = call.Args[1];
        }
        else
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    "format() requires a format string and exactly one arguments list");
        }

        if (!IsStringLiteral(formatExpr))
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedExpression,
                    "format() requires a constant format string");
        }
        string formatString = formatExpr.Constant().StringValue;
        if (formatString.Length > MAX_FORMAT_STRING_LENGTH)
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    "format() format string exceeds maximum length of " + MAX_FORMAT_STRING_LENGTH);
        }

        // Validate that every '%' begins a supported specifier (%%, %s, %d, %f).
        int placeholderCount = CountAndValidateSpecifiers(formatString);

        if (argsExpr.Kind != CelExprKind.List)
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedExpression,
                    "format() requires a constant list of arguments");
        }
        IReadOnlyList<CelExprNode> argElements = argsExpr.List().Elements;
        if (argElements.Count != placeholderCount)
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    "format() argument count mismatch: format has " + placeholderCount
                            + " placeholders but got " + argElements.Count + " arguments");
        }

        var writers = new List<SqlWriter>(argElements.Count);
        foreach (CelExprNode arg in argElements)
        {
            CelExprNode captured = arg;
            writers.Add(() => Visit(captured));
        }
        _dialect.WriteFormat(_str, formatString, writers);
    }

    private static int CountAndValidateSpecifiers(string fmt)
    {
        int count = 0;
        for (int i = 0; i < fmt.Length; i++)
        {
            char c = fmt[i];
            if (c != '%') continue;
            if (i + 1 >= fmt.Length)
            {
                throw ConversionException.Of(ErrorMessages.InvalidArguments,
                        "format() format string ends with '%'");
            }
            char next = fmt[i + 1];
            if (next == '%')
            {
                i++;  // literal percent
                continue;
            }
            if (next != 's' && next != 'd' && next != 'f')
            {
                throw ConversionException.Of(ErrorMessages.InvalidArguments,
                        "format() unsupported specifier '%" + next + "': only %s, %d, %f are allowed");
            }
            count++;
            i++;
        }
        return count;
    }

    // ========================================================================
    // Type Casting Functions
    // ========================================================================

    /// <summary>
    /// Converts int(x), string(x), double(x), etc. to CAST(x AS TYPE).
    /// Special handling, chosen by the checked type of the argument:
    /// int(timestamp) -> EXTRACT(EPOCH FROM x); int(bool) and string(bool) -> the dialect's
    /// boolean conversions, because a plain cast is rejected or gives '1'/'0' on some dialects.
    /// </summary>
    private void CallCasting(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        string fun = call.Function;
        CelExprNode arg = call.Args[0];

        CelTypeRef? argType = GetType(arg);
        bool argIsBool = argType != null && argType.Kind == CelTypeKind.Bool;

        if (TYPE_CONVERT_INT == fun || TYPE_CONVERT_UINT == fun)
        {
            // Special case: int(timestamp) -> extract epoch
            if (IsTimestampType(argType))
            {
                _dialect.WriteEpochExtract(_str, () => Visit(arg));
                return;
            }
            if (argIsBool)
            {
                _dialect.WriteBoolToIntCast(_str, fun, () => Visit(arg));
                return;
            }
        }
        if (TYPE_CONVERT_STRING == fun && argIsBool)
        {
            // A boolean literal cannot be NULL; anything else can. The argument may be written
            // twice (WHEN x ... WHEN NOT x), so a logical AND or OR is parenthesised:
            // NOT a OR b is not NOT (a OR b). NOT binds looser than a comparison.
            bool wrap = arg.Kind == CelExprKind.Call
                && arg.Call().Function is LOGICAL_AND or LOGICAL_OR;
            _dialect.WriteBoolToStringCast(
                _str,
                () =>
                {
                    if (wrap) _str.Append('(');
                    Visit(arg);
                    if (wrap) _str.Append(')');
                },
                canBeNull: !IsBoolLiteral(arg));
            return;
        }

        _str.Append("CAST(");
        Visit(arg);
        _str.Append(" AS ");
        _dialect.WriteTypeName(_str, fun);
        _str.Append(')');
    }

    // ========================================================================
    // Duration Functions
    // ========================================================================

    /// <summary>
    /// Converts duration("10s") to INTERVAL 10 SECOND.
    /// Parses Go-style duration strings: h, m, s, ms, us, ns.
    /// </summary>
    private void CallDuration(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode arg = call.Args[0];

        if (!IsStringLiteral(arg))
        {
            throw ConversionException.Of(ErrorMessages.InvalidDuration,
                    "duration() requires a string literal argument");
        }

        string durStr = arg.Constant().StringValue;
        DurationComponents dc = ParseDurationString(durStr);
        long resolution = _dialect.DurationResolutionNanos;
        if (dc.Nanos % resolution != 0)
        {
            // INTERVAL '0 MICROSECOND' would add nothing, and SQLite adds '+0.0015 seconds' as
            // 2 milliseconds (conformance SPEC.md, "Durations finer than a dialect keeps").
            throw UnsupportedFeature("duration(\"" + durStr + "\") is finer than the "
                + _dialect.Name.Value() + " dialect keeps: it must be a whole number of "
                + (resolution == 1_000L ? "microseconds" : "milliseconds"));
        }

        _dialect.WriteDuration(_str, dc.Value, dc.Unit);
    }

    /// <summary>
    /// Parsed duration components: <c>Value</c> in the largest <c>Unit</c> that divides the
    /// duration, of <c>Nanos</c> nanoseconds, evenly.
    /// </summary>
    private readonly record struct DurationComponents(long Value, string Unit, long Nanos);

    /// <summary>
    /// Parses a Go-style duration string like "10s", "1h30m", "500ms".
    /// Converts to the largest unit that divides evenly.
    /// </summary>
    private DurationComponents ParseDurationString(string durStr)
    {
        if (string.IsNullOrEmpty(durStr))
        {
            throw ConversionException.Of(ErrorMessages.InvalidDuration,
                    "empty duration string");
        }

        // Handle negative durations
        bool negative = false;
        string input = durStr;
        if (input.StartsWith("-"))
        {
            negative = true;
            input = input.Substring(1);
        }

        long totalNanos = 0;
        bool found = false;

        foreach (Match match in DURATION_UNIT_PATTERN.Matches(input))
        {
            found = true;
            long val = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            string unit = match.Groups[2].Value;
            switch (unit)
            {
                case "h": totalNanos += val * 3_600_000_000_000L; break;
                case "m": totalNanos += val * 60_000_000_000L; break;
                case "s": totalNanos += val * 1_000_000_000L; break;
                case "ms": totalNanos += val * 1_000_000L; break;
                case "us": totalNanos += val * 1_000L; break;
                case "ns": totalNanos += val; break;
            }
        }

        if (!found)
        {
            throw ConversionException.Of(ErrorMessages.InvalidDuration,
                    "cannot parse duration: " + durStr);
        }

        if (negative)
        {
            totalNanos = -totalNanos;
        }

        // Find the best unit
        if (totalNanos % 3_600_000_000_000L == 0)
        {
            return new DurationComponents(totalNanos / 3_600_000_000_000L, "HOUR", totalNanos);
        }
        if (totalNanos % 60_000_000_000L == 0)
        {
            return new DurationComponents(totalNanos / 60_000_000_000L, "MINUTE", totalNanos);
        }
        if (totalNanos % 1_000_000_000L == 0)
        {
            return new DurationComponents(totalNanos / 1_000_000_000L, "SECOND", totalNanos);
        }
        if (totalNanos % 1_000_000L == 0)
        {
            return new DurationComponents(totalNanos / 1_000_000L, "MILLISECOND", totalNanos);
        }
        // Not a whole number of microseconds: CallDuration refuses it on every dialect.
        return new DurationComponents(totalNanos / 1_000L, "MICROSECOND", totalNanos);
    }

    // ========================================================================
    // Timestamp Functions
    // ========================================================================

    /// <summary>
    /// Converts timestamp("2024-01-01T00:00:00Z") to CAST(expr AS TIMESTAMP WITH TIME ZONE), and
    /// timestamp(datetime, zone) of a <see cref="SqlTypes.DateTime"/> to the dialect's
    /// conversion of a local date and time in that zone (<c>(x AT TIME ZONE z)</c>).
    /// </summary>
    private void CallTimestampFromString(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        CelExprNode arg = call.Args[0];

        if (call.Args.Count == 2 && SqlTypes.IsDateOrTime(GetType(arg)))
        {
            CelExprNode zone = call.Args[1];
            _dialect.WriteSqlDateTimeFunction(_str, SqlDateTimeFunction.TimestampFromDateTime,
                new SqlWriter[] { () => Visit(arg), () => Visit(zone) });
            return;
        }
        if (call.Args.Count != 1)
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    "timestamp() takes one argument, or a datetime and a time zone");
        }
        // A string literal goes to WriteTimestampLiteral with its text: on MySQL and SQLite the
        // form depends on its fraction of a second (conformance SPEC.md, "Timestamp literals").
        if (arg.Kind == CelExprKind.Constant && arg.Constant().Kind == CelConstantKind.StringValue)
        {
            _dialect.WriteTimestampLiteral(_str, arg.Constant().StringValue, () => Visit(arg));
            return;
        }
        if (IsTimestampType(GetType(arg)))
        {
            // timestamp(ts) of a timestamp is ts, written alone on every dialect: a cast is not
            // the identity everywhere, as MySQL's CAST(x AS DATETIME) rounds the fraction and
            // SQLite's datetime(x) drops it (conformance SPEC.md, "Timestamp literals"). The
            // call grouped its argument, so an operator keeps that grouping in parentheses, as
            // the Go library does: created_at - timestamp(updated_at + d) is
            // created_at - (updated_at + d).
            bool grouped = arg.Kind == CelExprKind.Call && arg.Call().Function != INDEX
                && IsBinaryOrTernaryOperator(arg.Call().Function);
            if (!grouped)
            {
                Visit(arg);
                return;
            }
            _str.Append('(');
            long savedGroupStart = _groupStartId;
            _groupStartId = arg.Id;
            Visit(arg);
            _groupStartId = savedGroupStart;
            _str.Append(')');
            return;
        }
        // timestamp(n) of an int: n seconds after the Unix epoch (conformance SPEC.md,
        // "Timestamps from numbers"), not the cast of a string.
        if (GetType(arg)?.Kind == CelTypeKind.Int)
        {
            _dialect.WriteTimestampFromSeconds(_str, () => VisitUnixSeconds(arg));
            return;
        }
        _dialect.WriteTimestampCast(_str, () => Visit(arg));
    }

    /// <summary>
    /// Converts a function of the SQL date and time types (<see cref="SqlTypes"/>):
    /// <c>date(s)</c>, <c>date(y, m, d)</c>, <c>time(s)</c>, <c>datetime(s)</c>,
    /// <c>datetime(d, t)</c>, <c>current_date()</c> and <c>current_datetime(z)</c>, through
    /// <see cref="IDialect.WriteSqlDateTimeFunction"/>. A function of the same name that does not
    /// give one of those types is not translated.
    /// </summary>
    private void CallSqlDateTime(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        IReadOnlyList<CelExprNode> args = call.Args;
        SqlDateTimeFunction? function = call.Target != null || !SqlTypes.IsDateOrTime(GetType(expr))
            ? null
            : (call.Function, args.Count) switch
            {
                (SQL_DATE, 1) => SqlDateTimeFunction.Date,
                (SQL_DATE, 3) => SqlDateTimeFunction.DateFromParts,
                (SQL_TIME, 1) => SqlDateTimeFunction.Time,
                (SQL_DATETIME, 1) => SqlDateTimeFunction.DateTime,
                (SQL_DATETIME, 2) => SqlDateTimeFunction.DateTimeFromDateAndTime,
                (SQL_CURRENT_DATE, 0) => SqlDateTimeFunction.CurrentDate,
                (SQL_CURRENT_DATETIME, 1) => SqlDateTimeFunction.CurrentDateTime,
                _ => null,
            };
        if (function == null)
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedExpression,
                    "unsupported function: " + call.Function);
        }
        _dialect.WriteSqlDateTimeFunction(_str, function.Value,
            args.Select(a => (SqlWriter)(() => Visit(a))).ToList());
    }

    /// <summary>
    /// Converts <c>interval(n, UNIT)</c> (<see cref="SqlTypes.Interval"/>) to the dialect's
    /// interval. <c>UNIT</c> must be one of the date part constants (<see cref="SqlTypes.DateParts"/>),
    /// which is written into the SQL as it is. The quantity <c>n</c> is visited as any value
    /// is, so a literal is bound in the parameterized conversion, and the dialect writes the
    /// form a literal of either sign, an expression or a parameter needs (conformance SPEC.md,
    /// "Intervals").
    /// </summary>
    private void CallInterval(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        if (call.Target != null || call.Args.Count != 2 || !SqlTypes.IsInterval(GetType(expr)))
        {
            throw ConversionException.Of(ErrorMessages.UnsupportedExpression,
                    "unsupported function: " + call.Function);
        }
        CelExprNode count = call.Args[0];
        CelExprNode part = call.Args[1];
        if (part.Kind != CelExprKind.Ident || !SqlTypes.IsDatePart(GetType(part))
            || !SqlTypes.DateParts.Contains(part.Ident().Name))
        {
            throw ConversionException.Of(ErrorMessages.InvalidArguments,
                    "interval() takes a date part constant: " + string.Join(", ", SqlTypes.DateParts));
        }
        string unit = part.Ident().Name;
        _dialect.WriteInterval(_str, () => Visit(count), unit);
    }

    /// <summary>
    /// Converts a date, time, datetime or timestamp plus or minus an interval: the infix
    /// operator, written as any arithmetic is, or the dialect's own form
    /// (<see cref="IDialect.DateIntervalArithmeticIsInfix"/>).
    /// </summary>
    private void CallDateIntervalOperation(CelExprNode expr, string op)
    {
        CelCallNode call = expr.Call();
        CelExprNode value = call.Args[0];
        CelExprNode interval = call.Args[1];
        CelTypeRef? type = GetType(value);
        string dateType = IsTimestampType(type) ? "TIMESTAMP" : type!.Name!;
        if (dateType == SqlTypes.TimeName ? _dialect.TimeIntervalArithmeticIsInfix : _dialect.DateIntervalArithmeticIsInfix)
        {
            VisitCallBinary(expr);
            return;
        }
        _dialect.WriteDateIntervalArithmetic(_str, op, dateType, () => Visit(value), () => Visit(interval));
    }

    /// <summary>
    /// Converts timestamp +/- duration to dialect timestamp arithmetic. A sum or difference of
    /// durations moves the timestamp by each in turn, with the sign each has in the whole
    /// (<see cref="DurationSteps"/>; conformance SPEC.md, "Durations"): <c>x - (d1 + d2)</c> is
    /// <c>x - d1 - d2</c>, and the calls nest where the dialect writes a function,
    /// <c>TIMESTAMP_SUB(TIMESTAMP_SUB(x, d1), d2)</c>. A duration literal is a move by
    /// <see cref="IDialect.WriteTimestampArithmetic"/>; any other duration, such as a
    /// conditional, by <see cref="IDialect.WriteTimestampMoveByValue"/>, in parentheses if it is
    /// an operator expression.
    /// </summary>
    private void CallTimestampOperation(CelExprNode timestamp, CelExprNode duration, string op)
    {
        var steps = new List<DurationStep>();
        DurationSteps(duration, op, _depth, steps);
        SqlWriter moved = () => Visit(timestamp);
        foreach (DurationStep step in steps)
        {
            SqlWriter writeBase = moved;
            SqlWriter writeDuration = () => AtDepth(step.Depth, () => VisitGrouped(step.Duration));
            moved = IsDurationLiteral(step.Duration)
                ? () => _dialect.WriteTimestampArithmetic(_str, step.Op, writeBase, writeDuration)
                : () => _dialect.WriteTimestampMoveByValue(_str, step.Op, writeBase, writeDuration);
        }
        moved();
    }

    /// <summary>
    /// A duration a timestamp is moved by, with its sign in the whole, visited at
    /// <see cref="Depth"/> (the depth of its parent node, which <see cref="Visit"/> counts one
    /// more than).
    /// </summary>
    private readonly record struct DurationStep(string Op, CelExprNode Duration, int Depth);

    /// <summary>
    /// Adds to <paramref name="output"/> the durations that <paramref name="duration"/>, at the
    /// depth <paramref name="at"/> of its parent, moves a timestamp by with <paramref name="op"/>:
    /// a sum or difference of two durations gives those of each operand in turn, the right
    /// operand of a difference with the other sign; anything else is one step. Each sum entered
    /// counts one level toward the depth limit and runs the checks of <see cref="Visit"/>
    /// (<see cref="CheckLimits"/>), as visiting it would, so the recursion is bounded.
    /// </summary>
    private void DurationSteps(CelExprNode duration, string op, int at, List<DurationStep> output)
    {
        if (!IsDurationSum(duration))
        {
            output.Add(new DurationStep(op, duration, at));
            return;
        }
        AtDepth(at + 1, CheckLimits);
        CelCallNode call = duration.Call();
        DurationSteps(call.Args[0], op, at + 1, output);
        string rhsOp = call.Function == SUBTRACT ? (op == "+" ? "-" : "+") : op;
        DurationSteps(call.Args[1], rhsOp, at + 1, output);
    }

    /// <summary>Whether <paramref name="expr"/> is <c>d1 + d2</c> or <c>d1 - d2</c> of two durations.</summary>
    private bool IsDurationSum(CelExprNode expr) =>
        expr.Kind == CelExprKind.Call && expr.Call().Target == null && expr.Call().Args.Count == 2
        && expr.Call().Function is ADD or SUBTRACT
        && IsDurationType(GetType(expr.Call().Args[0])) && IsDurationType(GetType(expr.Call().Args[1]));

    /// <summary>Whether <paramref name="expr"/> is <c>duration(s)</c> of a string literal.</summary>
    private static bool IsDurationLiteral(CelExprNode expr) =>
        expr.Kind == CelExprKind.Call && expr.Call().Function == "duration" && expr.Call().Target == null
        && expr.Call().Args.Count == 1 && IsStringLiteral(expr.Call().Args[0]);

    /// <summary>Visits <paramref name="expr"/>, in parentheses if it is an operator expression (a group of its own).</summary>
    private void VisitGrouped(CelExprNode expr)
    {
        if (!IsComplexOperator(expr))
        {
            Visit(expr);
            return;
        }
        _str.Append('(');
        long savedGroupStart = _groupStartId;
        _groupStartId = expr.Id;
        Visit(expr);
        _groupStartId = savedGroupStart;
        _str.Append(')');
    }

    /// <summary>Converts getFullYear(), getMonth(), etc. to EXTRACT(PART FROM expr).</summary>
    private void CallExtractFromTimestamp(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        string fun = call.Function;
        CelExprNode target = call.Target
                ?? throw ConversionException.Of(ErrorMessages.InvalidArguments,
                        fun + "() requires a target");

        string part = MapTimeFunctionToPart(fun);

        if (IsDurationType(GetType(target)))
        {
            WriteDurationTotal(target, part);
            return;
        }

        // Check for timezone argument
        if (call.Args.Count != 0)
        {
            CelExprNode tz = call.Args[0];
            _dialect.WriteExtract(_str, part, () => Visit(target), () => Visit(tz));
        }
        else
        {
            _dialect.WriteExtract(_str, part, () => Visit(target), null!);
        }

        // CEL counts months, days of the month (getDayOfMonth, not getDate) and days of the
        // year from zero; SQL counts them from one.
        if (IsZeroBasedTimeFunction(fun))
        {
            _str.Append(" - 1");
        }
    }

    /// <summary>
    /// Writes <c>getHours()</c>, <c>getMinutes()</c>, <c>getSeconds()</c> or
    /// <c>getMilliseconds()</c> of a duration: the whole number of the unit in it, truncated
    /// toward zero, by <see cref="IDialect.WriteDurationTotal"/> (conformance SPEC.md, "Duration
    /// accessors"). It reads a duration as a value, and fails where the dialect has none
    /// (<see cref="IDialect.HasIntervalValues"/>).
    /// </summary>
    private void WriteDurationTotal(CelExprNode duration, string part)
    {
        if (!_dialect.HasIntervalValues)
        {
            throw UnsupportedFeature("an accessor of a duration is not supported by the "
                + _dialect.Name.Value() + " dialect, which has no duration value");
        }
        bool compound = duration.Kind == CelExprKind.Call && duration.Call().Function != INDEX
            && IsBinaryOrTernaryOperator(duration.Call().Function);
        _dialect.WriteDurationTotal(_str, part, () => Visit(duration), compound);
    }

    /// <summary>The accessors whose CEL result is one less than the SQL field.</summary>
    private static bool IsZeroBasedTimeFunction(string fun) =>
        fun is TIME_GET_MONTH or TIME_GET_DAY_OF_MONTH or TIME_GET_DAY_OF_YEAR;

    /// <summary>
    /// True when <paramref name="expr"/> is a timestamp accessor that is written with an
    /// operator at its top level (<c>EXTRACT(MONTH FROM x) - 1</c>), so that it must be
    /// parenthesised where it is an operand of arithmetic.
    /// </summary>
    private bool IsTimeAccessorWithTopLevelOperator(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call) return false;
        CelCallNode call = expr.Call();
        if (call.Target == null) return false;
        switch (call.Function)
        {
            case TIME_GET_FULL_YEAR:
            case TIME_GET_MONTH:
            case TIME_GET_DATE:
            case TIME_GET_HOURS:
            case TIME_GET_MINUTES:
            case TIME_GET_SECONDS:
            case TIME_GET_MILLISECONDS:
            case TIME_GET_DAY_OF_YEAR:
            case TIME_GET_DAY_OF_MONTH:
            case TIME_GET_DAY_OF_WEEK:
                if (IsDurationType(GetType(call.Target)))
                {
                    return _dialect.DurationTotalHasTopLevelOperator;
                }
                return IsZeroBasedTimeFunction(call.Function)
                    || _dialect.ExtractHasTopLevelOperator(MapTimeFunctionToPart(call.Function));
            default:
                return false;
        }
    }

    /// <summary>True for the arithmetic operators, binary and unary.</summary>
    private static bool IsArithmeticOperator(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call) return false;
        return expr.Call().Function is ADD or SUBTRACT or MULTIPLY or DIVIDE or MODULO or NEGATE;
    }

    /// <summary>Maps CEL time function names to SQL EXTRACT parts.</summary>
    private static string MapTimeFunctionToPart(string fun)
    {
        return fun switch
        {
            TIME_GET_FULL_YEAR => "YEAR",
            TIME_GET_MONTH => "MONTH",
            TIME_GET_DATE or TIME_GET_DAY_OF_MONTH => "DAY",
            TIME_GET_HOURS => "HOUR",
            TIME_GET_MINUTES => "MINUTE",
            TIME_GET_SECONDS => "SECOND",
            TIME_GET_MILLISECONDS => "MILLISECOND",
            TIME_GET_DAY_OF_YEAR => "DOY",
            TIME_GET_DAY_OF_WEEK => "DOW",
            _ => throw ConversionException.Of(
                    ErrorMessages.InvalidTimestampOp,
                    "unsupported time function: " + fun),
        };
    }

    // ========================================================================
    // VisitList - List (Array) Literals
    // ========================================================================

    /// <summary>Converts a CEL list literal [a, b, c] to SQL ARRAY[a, b, c].</summary>
    private void VisitList(CelExprNode expr)
    {
        CelListNode list = expr.List();
        IReadOnlyList<CelExprNode> elements = list.Elements;

        if (elements.Count == 0)
        {
            // Empty list: need to check type for typed empty array
            CelTypeRef? type = GetType(expr);
            if (IsListType(type) && type!.Kind == CelTypeKind.List && type.HasElemType)
            {
                string elemTypeName = CelTypeToSqlTypeName(type.ElemType);
                _dialect.WriteEmptyTypedArray(_str, elemTypeName);
            }
            else
            {
                _dialect.WriteArrayLiteralOpen(_str);
                _dialect.WriteArrayLiteralClose(_str);
            }
            return;
        }

        _dialect.WriteArrayLiteralOpen(_str);
        for (int i = 0; i < elements.Count; i++)
        {
            if (i > 0)
            {
                _str.Append(", ");
            }
            Visit(elements[i]);
        }
        _dialect.WriteArrayLiteralClose(_str);
    }

    /// <summary>Maps a CelType to a SQL type name for empty array creation.</summary>
    private static string CelTypeToSqlTypeName(CelTypeRef? type)
    {
        if (type == null) return "TEXT";
        return type.Kind switch
        {
            CelTypeKind.Bool => "BOOLEAN",
            CelTypeKind.Int => "BIGINT",
            CelTypeKind.Uint => "BIGINT",
            CelTypeKind.Double => "DOUBLE PRECISION",
            CelTypeKind.String => "TEXT",
            CelTypeKind.Bytes => "BYTEA",
            CelTypeKind.Timestamp => "TIMESTAMP WITH TIME ZONE",
            _ => "TEXT",
        };
    }

    // ========================================================================
    // VisitStruct - Struct (Message) Literals
    // ========================================================================

    /// <summary>Converts a struct/message literal to SQL ROW(...).</summary>
    private void VisitStruct(CelExprNode expr)
    {
        CelStructNode s = expr.Struct();
        VisitStructMsg(s);
    }

    /// <summary>Writes a struct message as SQL ROW(field1, field2, ...).</summary>
    private void VisitStructMsg(CelStructNode s)
    {
        _dialect.WriteStructOpen(_str);
        IReadOnlyList<CelStructEntry> entries = s.Entries;
        for (int i = 0; i < entries.Count; i++)
        {
            if (i > 0)
            {
                _str.Append(", ");
            }
            Visit(entries[i].Value);
        }
        _dialect.WriteStructClose(_str);
    }

    // ========================================================================
    // VisitStructMap - Map Literals
    // ========================================================================

    /// <summary>
    /// Converts a map literal {k1: v1, k2: v2} to a SQL expression.
    /// For PostgreSQL, this generates jsonb_build_object(k1, v1, k2, v2).
    /// </summary>
    private void VisitStructMap(CelExprNode expr)
    {
        CelMapNode m = expr.Map();
        IReadOnlyList<CelMapEntry> entries = m.Entries;

        if (entries.Count == 0)
        {
            _str.Append("'{}'::jsonb");
            return;
        }

        _str.Append("jsonb_build_object(");
        for (int i = 0; i < entries.Count; i++)
        {
            if (i > 0)
            {
                _str.Append(", ");
            }
            Visit(entries[i].Key);
            _str.Append(", ");
            Visit(entries[i].Value);
        }
        _str.Append(')');
    }

    // ========================================================================
    // VisitComprehension - Comprehensions (all, exists, exists_one, map, filter)
    // ========================================================================

    /// <summary>
    /// Visits a comprehension expression. Identifies the comprehension pattern and
    /// dispatches to the appropriate handler.
    /// </summary>
    /// <remarks>
    /// <paramref name="negated"/> (only where the dialect pushes negation down) writes the
    /// negation of an <c>exists()</c> that the dialect writes as a field predicate.
    /// </remarks>
    private void VisitComprehension(CelExprNode expr, bool negated = false)
    {
        // Read before anything is visited, which overwrites them.
        bool top = _exprAtTop;
        bool underNot = _exprUnderNot;
        EnterComprehension();
        try
        {
            CelComprehensionNode comp = expr.Comprehension();
            ComprehensionKind kind = IdentifyComprehension(comp);

            // Before any dialect's form, OpenSearch's included (ValidateBoundIterVar).
            ValidateBoundIterVar(expr);
            if (_dialect.ExistsAsFieldPredicate)
            {
                if (kind != ComprehensionKind.EXISTS)
                {
                    throw UnsupportedComprehension(kind.ToString().ToLowerInvariant()
                        + "() has no form without a subquery");
                }
                if (!_dialect.SupportsJsonElementComparison && IsJSONArrayRange(comp.IterRange) && ReadsElementAsJson(comp))
                {
                    // An element of a JSON list compared with a value that is not a string, or
                    // indexed (conformance SPEC.md, "Loop elements compared with a value").
                    throw UnsupportedFeature("a loop element of a JSON list compared with a value is not supported by the "
                        + _dialect.Name.Value() + " dialect");
                }
                WriteExistsAsFieldPredicate(comp, negated, top);
                return;
            }
            if (negated)
            {
                throw UnsupportedComprehension("a negated comprehension");
            }
            if (_dialect.WritesComprehensionsAsHigherOrderFunctions)
            {
                WithElementMode(comp, () => WriteHigherOrderComprehension(comp, kind, top, underNot));
                return;
            }

            // all() and exists() over a list read from a JSON key are guarded, and over a list
            // of objects whose predicate reads a field of the element written as an any-of: all()
            // wherever it is, exists() away from the top (conformance SPEC.md, "Missing keys and
            // JSON null"). The form is worked out before the element is bound.
            ComprehensionForm form = ComprehensionFormOf(comp, kind, top);
            // In the positions the suite asserts (FALSE NOT IN at the top, TRUE IN directly
            // under NOT) and inside the CASE of a guard, an any-of runs as written everywhere.
            bool compare = !form.Guarded && (kind == ComprehensionKind.ALL ? !top : !underNot);

            WriteComprehensionGuarded(comp.IterRange, form, () => WithElementMode(comp, () =>
            {
                if (!_dialect.SupportsSubqueryExpressions
                    && kind is ComprehensionKind.EXISTS_ONE or ComprehensionKind.MAP or ComprehensionKind.FILTER)
                {
                    throw ConversionException.Of(
                        ErrorMessages.UnsupportedDialectFeature,
                        kind.ToString().ToLowerInvariant() + " comprehension requires a subquery expression, which the "
                        + _dialect.Name.Value() + " dialect does not support");
                }
                switch (kind)
                {
                    case ComprehensionKind.ALL: VisitComprehensionAll(comp, form.AnyOf, compare); break;
                    case ComprehensionKind.EXISTS: VisitComprehensionExists(comp, form.AnyOf, compare); break;
                    case ComprehensionKind.EXISTS_ONE: VisitComprehensionExistsOne(comp, form.AnyOf); break;
                    case ComprehensionKind.MAP: VisitComprehensionMap(comp); break;
                    case ComprehensionKind.FILTER: VisitComprehensionFilter(comp); break;
                    default:
                        throw ConversionException.Of(
                            ErrorMessages.UnsupportedComprehension,
                            "unsupported comprehension pattern");
                }
            }));
        }
        finally
        {
            _comprehensionDepth--;
        }
    }

    // ========================================================================
    // exists() without a subquery (IDialect.ExistsAsFieldPredicate)
    // ========================================================================

    private ConversionException UnsupportedComprehension(string what) =>
        UnsupportedFeature(what + " is not supported by the " + _dialect.Name.Value() + " dialect");

    /// <summary>What the elements of a list are, for <see cref="WriteExistsAsFieldPredicate"/>.</summary>
    private enum ElementKind { Scalar, Object, Unknown }

    /// <summary>
    /// One comparison of the element of a comprehension, or of a field path of it
    /// (<paramref name="Keys"/>), with a constant; <paramref name="Function"/> is the operator
    /// with the element on the left.
    /// </summary>
    private sealed record ElementComparison(string Function, IReadOnlyList<string> Keys, CelExprNode Constant);

    /// <summary>
    /// Writes <c>exists()</c> as a predicate on the list itself (conformance SPEC.md,
    /// "OpenSearch", "Comprehensions"):
    /// <list type="bullet">
    /// <item>over a list literal, the <c>OR</c> of the predicate with each element in place of
    /// the variable, in parentheses;</item>
    /// <item>over a list of scalars (a field), one comparison of the element with a constant:
    /// that comparison on the field, the field on the left; <c>NOT</c> before it when
    /// <paramref name="negated"/>;</item>
    /// <item>over a list of objects (a field), one comparison of a field of the element with a
    /// constant: that comparison on <see cref="IDialect.WriteNestedField"/>.</item>
    /// </list>
    /// A list held in JSON compared with a number is a JSON number
    /// (<see cref="IDialect.WriteJsonNumber"/>). Anything else fails with "Unsupported dialect feature".
    /// </summary>
    private void WriteExistsAsFieldPredicate(CelComprehensionNode comp, bool negated, bool top)
    {
        CelExprNode range = comp.IterRange;
        string iterVar = comp.IterVar;
        CelExprNode predicate = ExtractComprehensionPredicate(comp.LoopCondition, comp.LoopStep);
        if (ContainsComprehension(predicate))
        {
            throw UnsupportedComprehension("a comprehension inside another");
        }
        if (negated && IsJsonKeyList(range))
        {
            // A list read from a JSON key, missing or empty, has no values either way, and the
            // must_not of NOT selects both, where CEL fails on a missing one (conformance
            // SPEC.md, "Missing keys and JSON null").
            throw UnsupportedComprehension("a negated exists() over a list read from a JSON key "
                + "(a missing list cannot be told from an empty one)");
        }
        if (range.Kind == CelExprKind.List)
        {
            if (negated)
            {
                throw UnsupportedComprehension("a negated exists() over a list literal");
            }
            IReadOnlyList<CelExprNode> elements = range.List().Elements;
            if (elements.Count == 0)
            {
                throw UnsupportedComprehension("exists() over an empty list");
            }
            _str.Append('(');
            for (int i = 0; i < elements.Count; i++)
            {
                if (i > 0) _str.Append(" OR ");
                // Each is an operand of OR, at the top where the exists() is.
                _nextAtTop = top;
                VisitPredicate(predicate.SubstituteIdent(iterVar, elements[i]));
                _nextAtTop = false;
            }
            _str.Append(')');
            return;
        }
        if (_searchValueDepth > 0)
        {
            // Over a list held in a field, exists() is a query on a multi-valued or nested
            // field, and has no value in the script that a conditional or a comparison runs as
            // (conformance SPEC.md, "Conditionals").
            throw UnsupportedComprehension("exists() over a list held in a field used as a value "
                + "(the condition of a conditional or an operand of a comparison)");
        }
        ElementComparison? comparison = GetElementComparison(iterVar, predicate);
        if (comparison == null || !IsFieldPath(range))
        {
            throw UnsupportedComprehension("exists() other than one comparison of the element, or of a field of "
                + "it, with a constant over a field");
        }
        // The element's keys are written in one go, never visited, but each is a node of the
        // syntax tree below the comparison and counts toward the depth limit, as on the other
        // dialects (conformance SPEC.md, "Limits", "Steps of a chain").
        if (_depth + 1 + comparison.Keys.Count + 1 > _maxDepth)
        {
            throw ConversionException.Of(ErrorMessages.ConversionFailed,
                "maximum recursion depth " + _maxDepth + " exceeded");
        }
        ElementKind kind = GetElementKind(range);
        SqlWriter writeField;
        if (comparison.Keys.Count == 0)
        {
            if (kind == ElementKind.Object)
            {
                throw UnsupportedComprehension("exists() comparing an object element as a whole");
            }
            writeField = () => Visit(range);
            if (negated)
            {
                // The must_not of NOT selects a document with no values, whose list may be
                // empty (exists() false), missing from the JSON document or a NULL column (CEL
                // fails) (conformance SPEC.md, "Missing keys and JSON null", "NULL list columns").
                throw UnsupportedComprehension("a negated exists() over a list of scalars "
                    + "(a NULL or missing list cannot be told from an empty one)");
            }
        }
        else
        {
            if (kind == ElementKind.Scalar)
            {
                throw UnsupportedComprehension("exists() reading a field of a scalar element");
            }
            if (negated)
            {
                // The must_not of NOT selects a document with an element that lacks the field.
                throw UnsupportedComprehension("a negated exists() over a list of objects");
            }
            foreach (string key in comparison.Keys)
            {
                _dialect.ValidateJsonKey(key);
            }
            SqlWriter writePath = () =>
            {
                Visit(range);
                foreach (string key in comparison.Keys)
                {
                    _str.Append('.').Append(key);
                }
            };
            writeField = () => _dialect.WriteNestedField(_str, writePath, () => Visit(range));
        }
        CelExprNode constant = comparison.Constant;
        bool number = constant.Constant().Kind != CelConstantKind.StringValue;
        if (number && IsJSONArrayRange(range))
        {
            _dialect.WriteJsonNumber(_str, writeField);
        }
        else
        {
            writeField();
        }
        _str.Append(' ').Append(REVERSE_BINARY_OP_MAP[comparison.Function]).Append(' ');
        Visit(constant);
    }

    /// <summary>
    /// For a predicate that is one comparison (<c>== &lt; &lt;= &gt; &gt;=</c>) of the element
    /// <paramref name="iterVar"/>, or of a field path of it, with a string or number literal:
    /// the operator with the element on the left (<c>5 &lt; x</c> is <c>x &gt; 5</c>), the keys
    /// and the literal. Null for anything else.
    /// </summary>
    private static ElementComparison? GetElementComparison(string iterVar, CelExprNode predicate)
    {
        if (predicate.Kind != CelExprKind.Call || predicate.Call().Args.Count != 2)
        {
            return null;
        }
        string fun = predicate.Call().Function;
        if (!MIRRORED_COMPARISONS.TryGetValue(fun, out string? mirrored))
        {
            return null;
        }
        CelExprNode lhs = predicate.Call().Args[0];
        CelExprNode rhs = predicate.Call().Args[1];
        List<string>? keys = ElementKeys(lhs, iterVar);
        if (keys != null && IsNumberOrStringLiteral(rhs))
        {
            return new ElementComparison(fun, keys, rhs);
        }
        keys = ElementKeys(rhs, iterVar);
        if (keys != null && IsNumberOrStringLiteral(lhs))
        {
            return new ElementComparison(mirrored, keys, lhs);
        }
        return null;
    }

    /// <summary>
    /// No keys for the variable itself, its keys for <c>iterVar.a.b</c>, else null. A key read
    /// by a string index (<c>iterVar["a"]</c>) is the field of that name (conformance SPEC.md,
    /// "JSON key chains").
    /// </summary>
    private static List<string>? ElementKeys(CelExprNode expr, string iterVar)
    {
        var keys = new List<string>();
        CelExprNode cur = expr;
        while (IsChainStep(cur))
        {
            keys.Add(cur.Kind == CelExprKind.Select ? cur.Select().Field : cur.Call().Args[1].Constant().StringValue);
            cur = ChainOperand(cur);
        }
        keys.Reverse();
        return cur.Kind == CelExprKind.Ident && cur.Ident().Name == iterVar ? keys : null;
    }

    /// <summary>Whether <paramref name="expr"/> is an identifier, or a chain of field selections on one: a field.</summary>
    private bool IsFieldPath(CelExprNode expr)
    {
        CelExprNode cur = expr;
        while (cur.Kind == CelExprKind.Select && !cur.Select().TestOnly)
        {
            cur = cur.Select().Operand;
        }
        return cur.Kind == CelExprKind.Ident && !_comprehensionVars.Contains(cur.Ident().Name);
    }

    /// <summary>
    /// What the elements of the list <paramref name="range"/> are: from its CEL element type (a
    /// struct or a map is an object, a primitive a scalar), then for a column from its schema
    /// (<c>ElementType</c> json, jsonb or nested, or a nested schema, is an object; another
    /// <c>ElementType</c> a scalar), and <see cref="ElementKind.Unknown"/> where nothing says, as
    /// for a list in JSON, typed <c>dyn</c>. A map is no list: its <c>exists()</c> ranges over keys.
    /// </summary>
    private ElementKind GetElementKind(CelExprNode range)
    {
        CelTypeRef? type = GetType(range);
        if (type != null && type.Kind == CelTypeKind.Map)
        {
            throw UnsupportedComprehension("exists() over the keys of a map");
        }
        if (type is { HasElemType: true })
        {
            switch (type.ElemType!.Kind)
            {
                case CelTypeKind.Struct:
                case CelTypeKind.Map:
                    return ElementKind.Object;
                case CelTypeKind.Bool:
                case CelTypeKind.Int:
                case CelTypeKind.Uint:
                case CelTypeKind.Double:
                case CelTypeKind.String:
                case CelTypeKind.Bytes:
                case CelTypeKind.Timestamp:
                case CelTypeKind.Duration:
                    return ElementKind.Scalar;
            }
        }
        if (!ShouldUseJSONPath(range))
        {
            TableAndField? tf = GetTableAndFieldFromSelectChain(range);
            bool column = range.Kind == CelExprKind.Ident
                || (range.Kind == CelExprKind.Select && range.Select().Operand.Kind == CelExprKind.Ident);
            FieldSchema? fieldSchema = column && tf != null ? FindFieldSchema(tf.Table, tf.Field) : null;
            if (fieldSchema != null && fieldSchema.Repeated)
            {
                string elementType = (fieldSchema.ElementType ?? "").Trim().ToLowerInvariant();
                if (fieldSchema.Schema.Count > 0 || elementType is "json" or "jsonb" or "nested")
                {
                    return ElementKind.Object;
                }
                if (elementType.Length > 0)
                {
                    return ElementKind.Scalar;
                }
            }
        }
        return ElementKind.Unknown;
    }

    /// <summary>Whether <paramref name="expr"/> holds a comprehension anywhere in it.</summary>
    private static bool ContainsComprehension(CelExprNode expr) => expr.Kind switch
    {
        CelExprKind.Comprehension => true,
        CelExprKind.Select => ContainsComprehension(expr.Select().Operand),
        CelExprKind.Call => (expr.Call().Target is { } t && ContainsComprehension(t))
            || expr.Call().Args.Any(ContainsComprehension),
        CelExprKind.List => expr.List().Elements.Any(ContainsComprehension),
        CelExprKind.Map => expr.Map().Entries.Any(e => ContainsComprehension(e.Key) || ContainsComprehension(e.Value)),
        CelExprKind.Struct => expr.Struct().Entries.Any(e => ContainsComprehension(e.Value)),
        _ => false,
    };

    /// <summary>
    /// Checks the iteration variable of the comprehension <paramref name="expr"/> where the
    /// comprehension binds it: its CEL name meets the dialect's alias limit and the rules for a
    /// field name (characters, reserved words), whether or not the body reads it and whether or
    /// not the dialect's SQL writes it. On PostgreSQL a name past 63 bytes is refused rather
    /// than truncated, and OpenSearch's expansion of <c>exists()</c> over a literal list,
    /// <c>(1 = 1 OR 1 = 1)</c>, holds no name but still refuses <c>month</c> (conformance
    /// SPEC.md, "Limits", Identifier length; suites v0.28.0 and v0.29.0), and over an empty list
    /// before <see cref="FoldEmptyLists"/> writes the constant (suite v0.30.0). Where
    /// <see cref="RenameCaseFoldedIterVars"/> renamed the variable, its generated name is the
    /// one checked: it is valid wherever the CEL name is, since the CEL name differs only in
    /// case from a name the expression reads, which is checked where it is read.
    /// </summary>
    private void ValidateBoundIterVar(CelExprNode expr) =>
        _dialect.ValidateLoopVariableName(expr.Comprehension().IterVar);

    /// <summary>
    /// Counts one more level of comprehension nesting, and fails with
    /// <see cref="ErrorMessages.ComprehensionDepthExceeded"/> beyond
    /// <see cref="MAX_COMPREHENSION_DEPTH"/>. The caller decrements when it leaves the level.
    /// </summary>
    private void EnterComprehension()
    {
        _comprehensionDepth++;
        if (_comprehensionDepth > MAX_COMPREHENSION_DEPTH)
        {
            _comprehensionDepth--;
            throw ConversionException.Of(
                    ErrorMessages.ComprehensionDepthExceeded,
                    "comprehension nesting depth " + (_comprehensionDepth + 1) + " exceeds maximum of " + MAX_COMPREHENSION_DEPTH);
        }
    }

    /// <summary>
    /// The identifiers of JSON loop elements used as a string: an operand of a comparison with a
    /// string, or the target of a string function. Such an element is written as its text
    /// (<see cref="IDialect.WriteJsonElementText"/>): <c>r = 'x'</c> compares a jsonb value with
    /// a text that is not JSON on PostgreSQL.
    /// </summary>
    private readonly HashSet<long> _elementTextUses = new();

    /// <summary>
    /// Records in <see cref="_elementTextUses"/> each use of <paramref name="iterVar"/> as a string
    /// in <paramref name="expr"/>, a loop step; a nested comprehension that binds the same name
    /// hides it. One walk.
    /// </summary>
    private void MarkElementTextUses(CelExprNode expr, string iterVar)
    {
        var stack = new Stack<CelExprNode>();
        stack.Push(expr);
        bool IsElement(CelExprNode n) => n.Kind == CelExprKind.Ident && n.Ident().Name == iterVar;
        while (stack.Count != 0)
        {
            CelExprNode e = stack.Pop();
            switch (e.Kind)
            {
                case CelExprKind.Select:
                    stack.Push(e.Select().Operand);
                    break;
                case CelExprKind.Call:
                {
                    CelCallNode call = e.Call();
                    if (call.Function is "_==_" or "_!=_" or "_<_" or "_<=_" or "_>_" or "_>=_" && call.Args.Count == 2)
                    {
                        for (int i = 0; i < 2; i++)
                        {
                            if (IsElement(call.Args[i]) && IsStringType(GetType(call.Args[1 - i]))) _elementTextUses.Add(call.Args[i].Id);
                        }
                    }
                    else if (call.Target != null && IsElement(call.Target)
                        && call.Function is "startsWith" or "endsWith" or "contains" or "matches")
                    {
                        _elementTextUses.Add(call.Target.Id);
                    }
                    if (call.Target != null) stack.Push(call.Target);
                    foreach (CelExprNode a in call.Args) stack.Push(a);
                    break;
                }
                case CelExprKind.List:
                    foreach (CelExprNode a in e.List().Elements) stack.Push(a);
                    break;
                case CelExprKind.Map:
                    foreach (var entry in e.Map().Entries) { stack.Push(entry.Key); stack.Push(entry.Value); }
                    break;
                case CelExprKind.Comprehension:
                {
                    CelComprehensionNode c = e.Comprehension();
                    stack.Push(c.IterRange);
                    if (c.IterVar != iterVar && c.AccuVar != iterVar)
                    {
                        stack.Push(c.AccuInit);
                        stack.Push(c.LoopCondition);
                        stack.Push(c.LoopStep);
                        stack.Push(c.Result);
                    }
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Writes a comprehension with its element variable recorded in <see cref="_jsonElementVars"/>
    /// when its elements are JSON values, and not recorded otherwise (an outer variable of the
    /// same name is hidden), then restores what was recorded before.
    /// </summary>
    private void WithElementMode(CelComprehensionNode comp, Action body)
    {
        string iterVar = comp.IterVar;
        bool had = _jsonElementVars.TryGetValue(iterVar, out bool before);
        bool hadDerived = _derivedTableVars.Contains(iterVar);
        if (IsDerivedTableRange(comp.IterRange)) _derivedTableVars.Add(iterVar);
        else _derivedTableVars.Remove(iterVar);
        bool? jsonb = JsonElementsOf(comp);
        if (jsonb.HasValue)
        {
            _jsonElementVars[iterVar] = jsonb.Value;
            MarkElementTextUses(comp.LoopStep, iterVar);
        }
        else
        {
            _jsonElementVars.Remove(iterVar);
        }
        try
        {
            body();
        }
        finally
        {
            if (had)
            {
                _jsonElementVars[iterVar] = before;
            }
            else
            {
                _jsonElementVars.Remove(iterVar);
            }
            if (hadDerived) _derivedTableVars.Add(iterVar);
            else _derivedTableVars.Remove(iterVar);
        }
    }

    /// <summary>
    /// Whether a comprehension over <paramref name="range"/> reads it as the derived table
    /// <see cref="WriteComprehensionSource"/> writes for a map() or filter() where the dialect
    /// needs one.
    /// </summary>
    private bool IsDerivedTableRange(CelExprNode range) =>
        _dialect.ComprehensionOverListComprehensionNeedsDerivedTable && !IsJSONArrayRange(range)
            && range.Kind == CelExprKind.Comprehension
            && IdentifyComprehension(range.Comprehension()) is ComprehensionKind.MAP or ComprehensionKind.FILTER;

    /// <summary>
    /// Whether the elements of a comprehension are JSON values: it ranges over an array held in
    /// JSON and reads a field of its element (<c>items.exists(i, has(i.sku.code))</c>), so the
    /// elements are objects. Returns whether the array is jsonb, or null when the elements are
    /// not JSON values; elements compared as they are, such as strings, are taken as text.
    /// </summary>
    private bool? JsonElementsOf(CelComprehensionNode comp)
    {
        CelExprNode range = comp.IterRange;
        if (!IsJSONArrayRange(range) || !(SelectsFieldOf(comp.LoopStep, comp.IterVar) || ReadsElementAsJson(comp)))
        {
            return null;
        }
        return IsJsonbSource(range);
    }

    // ReadsElementAsJson by the id of the loop step.
    private readonly Dictionary<long, bool> _readsElementAsJson = new();

    /// <summary>
    /// Whether the element of <paramref name="comp"/>, a comprehension over a <c>dyn</c> JSON
    /// list, is read as JSON (conformance SPEC.md, "JSON key chains", "Loop elements compared
    /// with a value"): it is compared or ordered with a value that is not a string (a number, a
    /// bool, null), or indexed, or the predicate seeks a value in a dyn variable. An element
    /// compared with strings alone is read as text. A nested comprehension that binds the
    /// same name hides it. Kept by the id of the loop step.
    /// </summary>
    private bool ReadsElementAsJson(CelComprehensionNode comp)
    {
        if (_readsElementAsJson.TryGetValue(comp.LoopStep.Id, out bool known)) return known;
        CelTypeRef? rangeType = GetType(comp.IterRange);
        bool dyn = rangeType?.Kind == CelTypeKind.Dyn || (rangeType?.Kind == CelTypeKind.List && rangeType.ElemType?.Kind == CelTypeKind.Dyn);
        string iterVar = comp.IterVar;
        bool IsElement(CelExprNode n) => n.Kind == CelExprKind.Ident && n.Ident().Name == iterVar;
        bool json = false;
        var stack = new Stack<CelExprNode>();
        stack.Push(comp.LoopStep);
        while (dyn && !json && stack.Count != 0)
        {
            CelExprNode e = stack.Pop();
            switch (e.Kind)
            {
                case CelExprKind.Select:
                    stack.Push(e.Select().Operand);
                    break;
                case CelExprKind.Call:
                {
                    CelCallNode call = e.Call();
                    if (call.Args.Count == 2 && call.Function is EQUALS or NOT_EQUALS or LESS or LESS_EQUALS
                        or GREATER or GREATER_EQUALS)
                    {
                        for (int i = 0; i < 2; i++)
                        {
                            if (IsElement(call.Args[i]) && GetType(call.Args[1 - i])?.Kind is CelTypeKind.Int
                                or CelTypeKind.Uint or CelTypeKind.Double or CelTypeKind.Bool or CelTypeKind.Null)
                            {
                                json = true;
                            }
                        }
                    }
                    else if (call.Function == INDEX && call.Args.Count == 2 && IsElement(call.Args[0]))
                    {
                        json = true;
                    }
                    else if (call.Function is IN or OLD_IN && call.Args.Count == 2 && call.Args[1].Kind == CelExprKind.Ident
                        && GetType(call.Args[1])?.Kind == CelTypeKind.Dyn)
                    {
                        // Membership in a dyn variable, the element or another, whose form is the
                        // CASE on its JSON type (key_chains/loop_tree_exists_column_named_value).
                        json = true;
                    }
                    if (call.Target != null) stack.Push(call.Target);
                    foreach (CelExprNode a in call.Args) stack.Push(a);
                    break;
                }
                case CelExprKind.List:
                    foreach (CelExprNode a in e.List().Elements) stack.Push(a);
                    break;
                case CelExprKind.Map:
                    foreach (var entry in e.Map().Entries) { stack.Push(entry.Key); stack.Push(entry.Value); }
                    break;
                case CelExprKind.Struct:
                    foreach (var entry in e.Struct().Entries) stack.Push(entry.Value);
                    break;
                case CelExprKind.Comprehension:
                {
                    CelComprehensionNode c = e.Comprehension();
                    stack.Push(c.IterRange);
                    if (c.IterVar != iterVar && c.AccuVar != iterVar)
                    {
                        stack.Push(c.AccuInit);
                        stack.Push(c.LoopCondition);
                        stack.Push(c.LoopStep);
                        stack.Push(c.Result);
                    }
                    break;
                }
            }
        }
        bool result = dyn && json;
        _readsElementAsJson[comp.LoopStep.Id] = result;
        return result;
    }

    /// <summary>
    /// Writes <paramref name="expr"/>, a comparison of a loop element read as JSON, of CEL type
    /// <c>dyn</c>, with a string, a number, a bool or null, and returns true; returns false,
    /// writing nothing, for any other comparison (conformance SPEC.md, "Loop elements compared
    /// with a value"). In CEL a comparison with a value of another type is false, and an
    /// ordering with one fails, so the comparison is made where the element's JSON type is the
    /// other value's: <c>CASE WHEN &lt;type&gt; THEN &lt;comparison&gt; ELSE FALSE END</c> for
    /// <c>==</c>, <c>ELSE TRUE</c> for <c>!=</c>, and no <c>ELSE</c>, NULL, for an ordering;
    /// <c>r == null</c> is the test of a JSON null.
    /// </summary>
    /// <summary>
    /// Writes a comparison of a literal index of a loop element read as JSON (<c>r[0]</c>) with
    /// a number, a bool or null, and returns true; returns false, writing nothing, otherwise.
    /// As for the element itself the comparison is made where the JSON value read is of the
    /// other value's type, inside the test that the element is an array:
    /// <c>CASE WHEN jsonb_typeof(r) = 'array' THEN CASE WHEN jsonb_typeof(r-&gt;0) = 'number'
    /// THEN (r-&gt;&gt;0)::numeric = 1 ELSE FALSE END END</c>, <c>ELSE TRUE</c> for <c>!=</c> and no
    /// <c>ELSE</c> for an ordering. A comparison with a string keeps the text read
    /// (conformance SPEC.md, "Loop elements compared with a value"; key_chains/loop_element_index_equals).
    /// </summary>
    private bool TryWriteJsonElementIndexComparison(string fun, CelExprNode lhs, CelExprNode rhs, Func<CelExprNode, bool> isJsonElement)
    {
        bool IsElementIndex(CelExprNode n) => n.Kind == CelExprKind.Call && n.Call().Function == INDEX
            && n.Call().Args.Count == 2 && isJsonElement(n.Call().Args[0])
            && n.Call().Args[1].Kind == CelExprKind.Constant && LiteralIndexOf(n.Call().Args[1]) is not null;
        bool indexLeft = IsElementIndex(lhs);
        if (!indexLeft && !IsElementIndex(rhs)) return false;
        CelExprNode indexed = indexLeft ? lhs : rhs;
        CelExprNode other = indexLeft ? rhs : lhs;
        bool equality = fun is EQUALS or NOT_EQUALS;
        JsonElementKind? kind;
        if (IsNullLiteral(other))
        {
            if (!equality) return false;
            kind = null;
        }
        else
        {
            switch (GetType(other)?.Kind)
            {
                case CelTypeKind.Int or CelTypeKind.Uint or CelTypeKind.Double: kind = JsonElementKind.Number; break;
                case CelTypeKind.Bool: kind = JsonElementKind.Bool; break;
                default: return false;
            }
        }
        string name = indexed.Call().Args[0].Ident().Name;
        long index = LiteralIndexOf(indexed.Call().Args[1])!.Value;
        _dialect.ValidateLoopVariableName(name);
        if (!_dialect.SupportsJsonElementComparison)
        {
            throw UnsupportedFeature("an index into a loop element of a JSON list is not supported by the "
                + _dialect.Name.Value() + " dialect (its elements are read as text of any JSON type)");
        }
        bool isJsonb = _jsonElementVars[name];
        _jsonAccessSteps += 2;
        _str.Append("CASE WHEN ");
        _dialect.WriteJsonElementIsArray(_str, isJsonb, name);
        _str.Append(" THEN ");
        if (kind == null)
        {
            if (fun == NOT_EQUALS) _str.Append("NOT (");
            _dialect.WriteJsonElementIndexIsType(_str, isJsonb, name, index, null);
            _str.Append(fun == NOT_EQUALS ? ") END" : " END");
            return true;
        }
        string sqlOp = REVERSE_BINARY_OP_MAP[fun];
        _str.Append("CASE WHEN ");
        _dialect.WriteJsonElementIndexIsType(_str, isJsonb, name, index, kind);
        _str.Append(" THEN ");
        if (indexLeft)
        {
            _dialect.WriteJsonElementIndexAs(_str, isJsonb, name, index, kind.Value);
            _str.Append(' ').Append(sqlOp).Append(' ');
            Visit(other);
        }
        else
        {
            Visit(other);
            _str.Append(' ').Append(sqlOp).Append(' ');
            _dialect.WriteJsonElementIndexAs(_str, isJsonb, name, index, kind.Value);
        }
        _str.Append(fun switch { EQUALS => " ELSE FALSE END END", NOT_EQUALS => " ELSE TRUE END END", _ => " END END" });
        return true;
    }

    /// <summary>A literal int or uint index from 0 to int.MaxValue, or null.</summary>
    private static long? LiteralIndexOf(CelExprNode index)
    {
        if (index.Kind != CelExprKind.Constant) return null;
        var c = index.Constant();
        if (c.Kind == CelConstantKind.Int64Value && c.Int64Value is >= 0 and <= int.MaxValue) return c.Int64Value;
        if (c.Kind == CelConstantKind.Uint64Value && c.Uint64Value <= int.MaxValue) return (long)c.Uint64Value;
        return null;
    }

    private bool TryWriteJsonElementComparison(CelExprNode expr)
    {
        CelCallNode call = expr.Call();
        if (call.Args.Count != 2) return false;
        string fun = call.Function;
        CelExprNode lhs = call.Args[0];
        CelExprNode rhs = call.Args[1];
        bool IsJsonElement(CelExprNode n) => n.Kind == CelExprKind.Ident && IsJSONElementVar(n.Ident().Name)
            && GetType(n)?.Kind == CelTypeKind.Dyn;
        if (TryWriteJsonElementIndexComparison(fun, lhs, rhs, IsJsonElement)) return true;
        bool elementLeft = IsJsonElement(lhs);
        if (!elementLeft && !IsJsonElement(rhs)) return false;
        CelExprNode element = elementLeft ? lhs : rhs;
        CelExprNode other = elementLeft ? rhs : lhs;
        bool equality = fun is EQUALS or NOT_EQUALS;
        JsonElementKind kind;
        if (IsNullLiteral(other) && equality)
        {
            kind = default;
        }
        else
        {
            switch (GetType(other)?.Kind)
            {
                case CelTypeKind.String: kind = JsonElementKind.String; break;
                case CelTypeKind.Int or CelTypeKind.Uint or CelTypeKind.Double: kind = JsonElementKind.Number; break;
                case CelTypeKind.Bool: kind = JsonElementKind.Bool; break;
                default: return false;
            }
        }
        string name = element.Ident().Name;
        _dialect.ValidateLoopVariableName(name);
        if (!_dialect.SupportsJsonElementComparison)
        {
            throw UnsupportedFeature("a loop element of a JSON list compared with a value is not supported by the "
                + _dialect.Name.Value() + " dialect (its elements are read as text of any JSON type)");
        }
        bool isJsonb = _jsonElementVars[name];
        if (IsNullLiteral(other))
        {
            _dialect.WriteJsonElementNullTest(_str, isJsonb, name, negated: fun == NOT_EQUALS);
            return true;
        }
        string sqlOp = REVERSE_BINARY_OP_MAP[fun];
        _str.Append("CASE WHEN ");
        _dialect.WriteJsonElementIsType(_str, isJsonb, name, kind);
        _str.Append(" THEN ");
        if (!(kind == JsonElementKind.Bool && equality && IsBoolLiteral(other)
            && _dialect.WriteJsonElementBoolLiteralComparison(_str, isJsonb, name, other.Constant().BooleanValue, fun == EQUALS)))
        {
            if (elementLeft)
            {
                _dialect.WriteJsonElementAs(_str, isJsonb, name, kind);
                _str.Append(' ').Append(sqlOp).Append(' ');
                Visit(other);
            }
            else
            {
                Visit(other);
                _str.Append(' ').Append(sqlOp).Append(' ');
                _dialect.WriteJsonElementAs(_str, isJsonb, name, kind);
            }
        }
        _str.Append(fun switch { EQUALS => " ELSE FALSE END", NOT_EQUALS => " ELSE TRUE END", _ => " END" });
        return true;
    }

    /// <summary>
    /// Whether <paramref name="expr"/> selects a field of the variable <paramref name="name"/>,
    /// <c>name.f</c> or by a string index <c>name["f"]</c>, anywhere in it.
    /// </summary>
    private bool SelectsFieldOf(CelExprNode expr, string name)
    {
        switch (expr.Kind)
        {
            case CelExprKind.Select:
            {
                CelExprNode operand = expr.Select().Operand;
                if (operand.Kind == CelExprKind.Ident && operand.Ident().Name == name)
                {
                    return true;
                }
                return SelectsFieldOf(operand, name);
            }
            case CelExprKind.Call:
            {
                CelCallNode call = expr.Call();
                if (call.Function == INDEX && call.Args.Count == 2 && IsStringLiteral(call.Args[1])
                    && call.Args[0].Kind == CelExprKind.Ident && call.Args[0].Ident().Name == name)
                {
                    return true;
                }
                // Membership in the element itself, of type dyn (a list or an object): the
                // element is a JSON value, whose membership is the dyn CASE.
                if (call.Function is IN or OLD_IN && call.Args.Count == 2 && call.Args[1].Kind == CelExprKind.Ident
                    && call.Args[1].Ident().Name == name && GetType(call.Args[1])?.Kind == CelTypeKind.Dyn)
                {
                    return true;
                }
                if (call.Target != null && SelectsFieldOf(call.Target, name))
                {
                    return true;
                }
                return call.Args.Any(a => SelectsFieldOf(a, name));
            }
            case CelExprKind.List:
                return expr.List().Elements.Any(e => SelectsFieldOf(e, name));
            case CelExprKind.Map:
                return expr.Map().Entries.Any(e => SelectsFieldOf(e.Key, name) || SelectsFieldOf(e.Value, name));
            case CelExprKind.Comprehension:
            {
                CelComprehensionNode c = expr.Comprehension();
                return SelectsFieldOf(c.IterRange, name) || SelectsFieldOf(c.LoopStep, name)
                    || SelectsFieldOf(c.LoopCondition, name) || SelectsFieldOf(c.Result, name);
            }
            default:
                return false;
        }
    }

    /// <summary>
    /// Writes the predicate of a comprehension, the condition of the <c>WHERE</c> of its
    /// subquery, with <paramref name="iterVar"/> in scope. That condition is a whole expression:
    /// nothing precedes its first token, so on DuckDB a JSON access that begins it is left bare,
    /// <c>... AS _t(v) WHERE v-&gt;&gt;'color' = 'red'</c>.
    /// </summary>
    private void VisitConditionWithElement(string iterVar, CelExprNode predicate, bool atTop = true)
    {
        long savedGroupStart = _groupStartId;
        _groupStartId = predicate.Id;
        try
        {
            // The WHERE of a subquery is a top of its own (conformance SPEC.md, "Missing keys
            // and JSON null"); all() writes its predicate under NOT, which is not.
            WithIterVar(iterVar, () =>
            {
                _nextAtTop = atTop;
                VisitPredicate(predicate);
                _nextAtTop = false;
            });
        }
        finally
        {
            _groupStartId = savedGroupStart;
        }
    }

    // Whether a free name of the expression is written as a column named as one of the
    // columns of the dialect's loop source (SourceArgument); worked out on first use.
    private bool? _freeSourceColumnNames;

    // Whether a free name of the expression is written as a column named value, ignoring
    // ASCII case, which the column value of a derived table (MySQL's map() or filter() source)
    // would capture; worked out on first use.
    private bool? _freeValueColumn;

    /// <summary>
    /// Whether the column of the derived table of a map() or filter() takes a private name:
    /// the expression reads an outer column named <c>value</c>, which a bare name inside the
    /// comprehension over the derived table would find as the derived table's column.
    /// </summary>
    private bool DerivedTableColumnIsPrivate =>
        _freeValueColumn ??= _freeIdents.Any(n => string.Equals(SqlColumnNameOf(n), "value", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// <paramref name="write"/>, the writer of <paramref name="node"/> as the argument of a
    /// loop source, marked (<see cref="SourceColumnArgument"/>) where the dialect reads such an
    /// argument as a constraint on the source's own columns
    /// (<see cref="IDialect.LoopSourceArgumentsReadOwnColumns"/>, SQLite's <c>json_each</c>) and
    /// <paramref name="node"/> reads a column of the outer row, not qualified, named as one of
    /// them (conformance SPEC.md, "Columns of a loop source"). Told from the syntax tree:
    /// an identifier that no comprehension binds is written as its column name (the alias of
    /// <see cref="ConvertOptions.WithColumnAliases"/>, or the name). Only an expression with
    /// such a free name anywhere is walked, so the conversion stays linear otherwise.
    /// </summary>
    private SqlWriter SourceArgument(CelExprNode node, SqlWriter write)
    {
        if (!_dialect.LoopSourceArgumentsReadOwnColumns) return write;
        _freeSourceColumnNames ??= _freeIdents.Any(n => SourceColumnArgument.IsJsonEachColumnName(SqlColumnNameOf(n)));
        if (_freeSourceColumnNames != true) return write;
        return ReadsSourceColumnName(node, new List<string>()) ? SourceColumnArgument.Mark(write) : write;
    }

    /// <summary>The name the SQL reads for the variable <paramref name="name"/>: its column alias, or the name.</summary>
    private string SqlColumnNameOf(string name) =>
        _columnAliases.TryGetValue(name, out var alias) && alias != null ? alias : name;

    /// <summary>Whether <paramref name="expr"/> reads a free name written as a column named as one of json_each's.</summary>
    private bool ReadsSourceColumnName(CelExprNode expr, List<string> bound)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expr.Kind)
        {
            case CelExprKind.Ident:
            {
                string name = expr.Ident().Name;
                return !bound.Contains(name) && !_comprehensionVars.Contains(name)
                    && SourceColumnArgument.IsJsonEachColumnName(SqlColumnNameOf(name));
            }
            case CelExprKind.Select:
                return ReadsSourceColumnName(expr.Select().Operand, bound);
            case CelExprKind.Call:
            {
                CelCallNode call = expr.Call();
                if (call.Target != null && ReadsSourceColumnName(call.Target, bound)) return true;
                foreach (CelExprNode arg in call.Args)
                {
                    if (ReadsSourceColumnName(arg, bound)) return true;
                }
                return false;
            }
            case CelExprKind.List:
                foreach (CelExprNode e in expr.List().Elements)
                {
                    if (ReadsSourceColumnName(e, bound)) return true;
                }
                return false;
            case CelExprKind.Comprehension:
            {
                CelComprehensionNode comp = expr.Comprehension();
                if (ReadsSourceColumnName(comp.IterRange, bound) || ReadsSourceColumnName(comp.AccuInit, bound)) return true;
                bound.Add(comp.IterVar);
                bound.Add(comp.AccuVar);
                try
                {
                    return ReadsSourceColumnName(comp.LoopCondition, bound) || ReadsSourceColumnName(comp.LoopStep, bound)
                        || ReadsSourceColumnName(comp.Result, bound);
                }
                finally
                {
                    bound.RemoveAt(bound.Count - 1);
                    bound.RemoveAt(bound.Count - 1);
                }
            }
            case CelExprKind.Struct:
                foreach (var e in expr.Struct().Entries)
                {
                    if (ReadsSourceColumnName(e.Value, bound)) return true;
                }
                return false;
            case CelExprKind.Map:
                foreach (var e in expr.Map().Entries)
                {
                    if (ReadsSourceColumnName(e.Key, bound) || ReadsSourceColumnName(e.Value, bound)) return true;
                }
                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Writes the element of the comprehension over <paramref name="iterVar"/>: the column of
    /// a derived table (<see cref="IDialect.WriteDerivedTableElement"/>) or of the dialect's
    /// loop source (<see cref="IDialect.WriteComprehensionElement"/>).
    /// </summary>
    private void WriteElementOf(string iterVar)
    {
        if (_derivedTableVars.Contains(iterVar)) _dialect.WriteDerivedTableElement(_str, iterVar, DerivedTableColumnIsPrivate);
        else _dialect.WriteComprehensionElement(_str, iterVar);
    }

    /// <summary>Visits <paramref name="body"/> with <paramref name="iterVar"/> in scope as a comprehension element.</summary>
    private void WithIterVar(string iterVar, Action body)
    {
        _comprehensionVars.Add(iterVar);
        try
        {
            body();
        }
        finally
        {
            _comprehensionVars.RemoveAt(_comprehensionVars.Count - 1);
        }
    }

    /// <summary>
    /// Writes the source of a comprehension with its alias. A list held in JSON is unnested as
    /// a JSON array (<see cref="IDialect.WriteJsonArrayComprehensionSource"/>); the result of
    /// map() or filter() is a derived table where the dialect needs one
    /// (<see cref="IDialect.ComprehensionOverListComprehensionNeedsDerivedTable"/>); anything
    /// else goes to <see cref="IDialect.WriteComprehensionSource"/>.
    /// </summary>
    /// <summary>
    /// Whether <paramref name="name"/>, the name of an iteration variable, is also the name of a
    /// variable of the environment (a JSON variable, a row-typed variable with a schema, a
    /// variable the expression reads elsewhere, or any variable the compiling environment
    /// declares or <see cref="ConvertOptions.WithVariables"/> names, whether the expression reads
    /// it or not), or the column name <see cref="ConvertOptions.WithColumnAliases"/> gives a
    /// variable (suite v0.28.0), or of the iteration variable of a
    /// comprehension around it (conformance SPEC.md, "JSON lists", suite v0.24.0).
    /// <para>
    /// The names are compared without regard to ASCII case (<see cref="AsciiCase"/>; suite
    /// v0.25.0, "Names that differ only in case"): PostgreSQL folds an unquoted name to lower
    /// case, so an iteration variable <c>AGE</c> finds the column <c>age</c>, and <c>x</c> the
    /// column of an outer range aliased <c>X</c>. Where the caller names no variables (neither
    /// the compiling environment nor <see cref="ConvertOptions.WithVariables"/>), only the names
    /// the expression itself uses and its enclosing iteration variables count; neither the
    /// tables of <see cref="ConvertOptions.WithSchemas"/> nor the JSON variables of
    /// <see cref="ConvertOptions.WithJsonVariables"/> do, so that the SQL depends only on the
    /// expression and the schemas it reads (SPEC.md, "Environments", Variable names).
    /// </para>
    /// </summary>
    private bool ShadowsVariable(string name)
    {
        if (_takenVariableNames == null)
        {
            var taken = new HashSet<string>(AsciiCase.IgnoreCase);
            taken.UnionWith(_freeIdents);
            taken.UnionWith(_ast.VariableNames);
            taken.UnionWith(_declaredVariables);
            // The column of a variable under WithColumnAliases is the name the SQL reads, so an
            // iteration variable with that name hides it too: AS name(name) where nick is the
            // column name (conformance SPEC.md, "Environments", Column aliases;
            // json/loop_variable_shadows_column_alias, suite v0.28.0).
            foreach (string alias in _columnAliases.Values)
            {
                if (alias != null) taken.Add(alias);
            }
            _takenVariableNames = taken;
        }
        if (_takenVariableNames.Contains(name))
        {
            return true;
        }
        foreach (string v in _comprehensionVars)
        {
            if (AsciiCase.Equal(v, name))
            {
                return true;
            }
        }
        return false;
    }

    // The names ShadowsVariable counts besides the enclosing iteration variables, compared
    // without regard to ASCII case; built on first use.
    private HashSet<string>? _takenVariableNames;

    private void WriteComprehensionSource(CelExprNode iterRange, string iterVar)
    {
        if (IsJSONArrayRange(iterRange))
        {
            // The array is read as JSON (or as JSON text, where the dialect asks for that), and
            // its elements as text unless they are JSON values (JsonElementsOf).
            bool elementsAreJson = _jsonElementVars.TryGetValue(iterVar, out bool elementsJsonb);
            // Where the alias names only the row (PostgreSQL's jsonb_array_elements_text(...) AS
            // r, whose column is value), a bare name in the predicate would find the source's
            // column value before a column of the outer row, and an iteration variable with the
            // name of a variable that variable's column; the alias names the column too, always,
            // AS r(r) (conformance SPEC.md, "Columns of a loop source", suite v0.35.0).
            string alias = _dialect.JsonArrayElementsAliasNamesRowOnly
                ? iterVar + "(" + iterVar + ")" : iterVar;
            _dialect.WriteJsonArrayComprehensionSource(_str,
                    elementsAreJson ? elementsJsonb : IsJsonbSource(iterRange),
                    asText: !elementsAreJson,
                    SourceArgument(iterRange, () => VisitJSONArray(iterRange)),
                    SourceArgument(iterRange, () => VisitJSONArray(iterRange, asText: true)),
                    alias);
            return;
        }
        if (_dialect.ComprehensionOverListComprehensionNeedsDerivedTable
            && iterRange.Kind == CelExprKind.Comprehension)
        {
            CelComprehensionNode inner = iterRange.Comprehension();
            ComprehensionKind kind = IdentifyComprehension(inner);
            if (kind == ComprehensionKind.MAP || kind == ComprehensionKind.FILTER)
            {
                EnterComprehension();
                try
                {
                    ValidateBoundIterVar(iterRange);
                    // (SELECT <element or transform> AS value FROM <source> [WHERE <predicate>]) AS iterVar
                    WithElementMode(inner, () =>
                    {
                        _str.Append("(SELECT ");
                        if (kind == ComprehensionKind.MAP)
                        {
                            WithIterVar(inner.IterVar, () => Visit(ExtractMapTransform(inner.LoopStep, inner.AccuVar)));
                        }
                        else
                        {
                            WriteElementOf(inner.IterVar);
                        }
                        _str.Append(" AS ");
                        _dialect.WriteDerivedTableColumn(_str, DerivedTableColumnIsPrivate);
                        _str.Append(" FROM ");
                        WriteComprehensionSource(inner.IterRange, inner.IterVar);
                        if (kind == ComprehensionKind.FILTER)
                        {
                            _str.Append(" WHERE ");
                            VisitConditionWithElement(inner.IterVar, ExtractFilterPredicate(inner.LoopStep));
                        }
                        _str.Append(')');
                    });
                    _str.Append(" AS ").Append(iterVar);
                }
                finally
                {
                    _comprehensionDepth--;
                }
                return;
            }
        }
        _dialect.WriteComprehensionSource(_str, SourceArgument(iterRange, () => Visit(iterRange)), iterVar);
    }

    /// <summary>
    /// Whether a JSON array source is jsonb on PostgreSQL: a JSON variable is
    /// (<see cref="ConvertOptions.WithJsonVariables"/>), a schema field as declared.
    /// </summary>
    private bool IsJsonbSource(CelExprNode expr)
    {
        string? root = GetRootIdentName(expr);
        if (root != null && IsJSONElementVar(root))
        {
            return _jsonElementVars[root];
        }
        TableAndField? tf = ColumnOfPath(expr);
        if (tf != null)
        {
            FieldSchema? fieldSchema = FindFieldSchema(tf.Table, tf.Field);
            if (fieldSchema != null) return fieldSchema.IsJsonb;
        }
        return true;
    }

    /// <summary>
    /// The column a path of keys and list indexes starts from (<c>product.tree_json</c> in
    /// <c>product.tree_json.rows[0].a.labels</c>), as <see cref="GetTableAndFieldFromSelectChain"/>
    /// gives it for a path of fields alone; one walk down the path.
    /// </summary>
    private TableAndField? ColumnOfPath(CelExprNode expr)
    {
        CelExprNode cur = expr;
        while (IsPathStep(cur))
        {
            if (cur.Kind == CelExprKind.Select && cur.Select().Operand.Kind == CelExprKind.Ident)
            {
                return new TableAndField(cur.Select().Operand.Ident().Name, cur.Select().Field);
            }
            cur = ChainOperand(cur);
        }
        return cur.Kind == CelExprKind.Ident ? new TableAndField("", cur.Ident().Name) : null;
    }

    /// <summary>Enumeration of comprehension kinds.</summary>
    private enum ComprehensionKind
    {
        ALL, EXISTS, EXISTS_ONE, MAP, FILTER, UNKNOWN
    }

    /// <summary>
    /// Identifies the type of comprehension by examining its structure.
    /// Based on the Go cel2sql comprehension pattern matching.
    /// </summary>
    private ComprehensionKind IdentifyComprehension(CelComprehensionNode comp)
    {
        // all: accuInit = true, loopCondition = @not_strictly_false(accuVar) && step, result = accuVar
        // exists: accuInit = false, loopCondition = @not_strictly_false(!accuVar) && step, result = accuVar
        // exists_one: accuInit = 0, step = conditional adding, result = accuVar == 1
        // map: accuInit = [], step = accuVar + [elem], result = accuVar
        // filter: accuInit = [], step = conditional append, result = accuVar

        CelExprNode accuInit = comp.AccuInit;
        CelExprNode result = comp.Result;
        CelExprNode loopStep = comp.LoopStep;

        // Check for all(): accuInit = true, result = accuVar
        if (IsBoolTrue(accuInit) && IsAccuVarRef(result, comp.AccuVar))
        {
            return ComprehensionKind.ALL;
        }

        // Check for exists(): accuInit = false, result = accuVar
        if (IsBoolFalse(accuInit) && IsAccuVarRef(result, comp.AccuVar))
        {
            return ComprehensionKind.EXISTS;
        }

        // Check for exists_one(): accuInit = 0, result = accuVar == 1
        if (IsIntZero(accuInit) && IsAccuEqualsOne(result, comp.AccuVar))
        {
            return ComprehensionKind.EXISTS_ONE;
        }

        // Check for map() or filter(): accuInit = []
        if (IsEmptyList(accuInit))
        {
            if (IsMapStep(loopStep, comp.AccuVar))
            {
                return ComprehensionKind.MAP;
            }
            if (IsFilterStep(loopStep, comp.AccuVar))
            {
                return ComprehensionKind.FILTER;
            }
            // Could also be a map without transform (just the element)
            return ComprehensionKind.MAP;
        }

        return ComprehensionKind.UNKNOWN;
    }

    /// <summary>Checks if an expression is a reference to the accumulator variable.</summary>
    private static bool IsAccuVarRef(CelExprNode expr, string accuVar)
    {
        return expr.Kind == CelExprKind.Ident && expr.Ident().Name == accuVar;
    }

    /// <summary>Checks if result == (accuVar == 1) for exists_one detection.</summary>
    private static bool IsAccuEqualsOne(CelExprNode expr, string accuVar)
    {
        if (expr.Kind != CelExprKind.Call) return false;
        CelCallNode call = expr.Call();
        if (EQUALS != call.Function) return false;
        if (call.Args.Count != 2) return false;
        CelExprNode lhs = call.Args[0];
        CelExprNode rhs = call.Args[1];
        return IsAccuVarRef(lhs, accuVar)
                && rhs.Kind == CelExprKind.Constant
                && rhs.Constant().Kind == CelConstantKind.Int64Value
                && rhs.Constant().Int64Value == 1;
    }

    /// <summary>
    /// Checks if the loop step represents a map comprehension pattern.
    /// Map step: accuVar + [transform_expr] (unconditional)
    /// </summary>
    private static bool IsMapStep(CelExprNode step, string accuVar)
    {
        if (step.Kind != CelExprKind.Call) return false;
        CelCallNode call = step.Call();
        if (ADD != call.Function) return false;
        if (call.Args.Count != 2) return false;
        CelExprNode lhs = call.Args[0];
        CelExprNode rhs = call.Args[1];
        return IsAccuVarRef(lhs, accuVar) && rhs.Kind == CelExprKind.List;
    }

    /// <summary>
    /// Checks if the loop step represents a filter comprehension pattern.
    /// Filter step: conditional(predicate, accuVar + [elem], accuVar)
    /// </summary>
    private static bool IsFilterStep(CelExprNode step, string accuVar)
    {
        if (step.Kind != CelExprKind.Call) return false;
        CelCallNode call = step.Call();
        if (CONDITIONAL != call.Function) return false;
        if (call.Args.Count != 3) return false;
        CelExprNode trueExpr = call.Args[1];
        CelExprNode falseExpr = call.Args[2];
        return IsAccuVarRef(falseExpr, accuVar)
                && trueExpr.Kind == CelExprKind.Call
                && ADD == trueExpr.Call().Function;
    }

    // ========================================================================
    // Comprehension Visitors
    // ========================================================================

    /// <summary>
    /// Converts list.all(x, predicate) to:
    /// NOT EXISTS (SELECT 1 FROM UNNEST(list) AS x WHERE NOT (predicate))
    /// </summary>
    /// <remarks>
    /// With <paramref name="anyOf"/> (<see cref="ComprehensionFormOf"/>) it is
    /// <c>FALSE NOT IN (SELECT predicate FROM ...)</c>, compared with TRUE where
    /// <paramref name="compare"/> is set and the dialect asks for it
    /// (<see cref="IDialect.CompareAnyOfSubquery"/>).
    /// </remarks>
    private void VisitComprehensionAll(CelComprehensionNode comp, bool anyOf, bool compare)
    {
        CelExprNode iterRange = comp.IterRange;
        string iterVar = comp.IterVar;
        CelExprNode predicate = ExtractComprehensionPredicate(comp.LoopCondition, comp.LoopStep);

        if (anyOf)
        {
            WriteComprehensionAnyOf("FALSE NOT IN", iterRange, iterVar, predicate, compare);
            return;
        }
        _dialect.WriteComprehensionNotExists(_str, () =>
        {
            WriteComprehensionSource(iterRange, iterVar);
            _str.Append(" WHERE NOT (");
            VisitConditionWithElement(iterVar, predicate, atTop: false);
            _str.Append(')');
        });
    }

    /// <summary>
    /// Converts list.exists(x, predicate) to:
    /// EXISTS (SELECT 1 FROM UNNEST(list) AS x WHERE predicate)
    /// </summary>
    /// <remarks>
    /// With <paramref name="anyOf"/> (<see cref="ComprehensionFormOf"/>) it is
    /// <c>TRUE IN (SELECT predicate FROM ...)</c>, compared with TRUE where
    /// <paramref name="compare"/> is set and the dialect asks for it
    /// (<see cref="IDialect.CompareAnyOfSubquery"/>).
    /// </remarks>
    private void VisitComprehensionExists(CelComprehensionNode comp, bool anyOf, bool compare)
    {
        CelExprNode iterRange = comp.IterRange;
        string iterVar = comp.IterVar;
        CelExprNode predicate = ExtractComprehensionPredicate(comp.LoopCondition, comp.LoopStep);

        if (anyOf)
        {
            WriteComprehensionAnyOf("TRUE IN", iterRange, iterVar, predicate, compare);
            return;
        }
        _dialect.WriteComprehensionExists(_str, () =>
        {
            WriteComprehensionSource(iterRange, iterVar);
            _str.Append(" WHERE ");
            VisitConditionWithElement(iterVar, predicate);
        });
    }

    /// <summary>
    /// Converts list.exists_one(x, predicate) to:
    /// (SELECT COUNT(*) FROM UNNEST(list) AS x WHERE predicate) = 1
    /// </summary>
    /// <remarks>
    /// With <paramref name="anyOf"/> (<see cref="ComprehensionFormOf"/>: a list of objects whose
    /// predicate reads a field of the element) it is <c>(SELECT CASE WHEN COUNT(*) = COUNT(p)
    /// THEN COUNT(CASE WHEN p THEN 1 END) = 1 END FROM ...)</c>, NULL unless <c>p</c> is not
    /// NULL on every element, and false over no elements: CEL fails if <c>p</c> fails on any
    /// element, even where it is true of one other, and <c>COUNT(*) ... WHERE p</c> passes over
    /// it (conformance SPEC.md, "Missing keys and JSON null"). <c>p</c> is a value, away from
    /// the top, and is written twice, its parameters bound twice.
    /// </remarks>
    private void VisitComprehensionExistsOne(CelComprehensionNode comp, bool anyOf)
    {
        CelExprNode iterRange = comp.IterRange;
        string iterVar = comp.IterVar;
        CelExprNode predicate = ExtractExistsOnePredicate(comp.LoopStep);

        if (anyOf)
        {
            _str.Append("(SELECT CASE WHEN COUNT(*) = COUNT(");
            VisitConditionWithElement(iterVar, predicate, atTop: false);
            _str.Append(") THEN COUNT(CASE WHEN ");
            VisitConditionWithElement(iterVar, predicate, atTop: false);
            _str.Append(" THEN 1 END) = 1 END FROM ");
            WriteComprehensionSource(iterRange, iterVar);
            _str.Append(')');
            return;
        }
        _str.Append("(SELECT COUNT(*) FROM ");
        WriteComprehensionSource(iterRange, iterVar);
        _str.Append(" WHERE ");
        VisitConditionWithElement(iterVar, predicate);
        _str.Append(") = 1");
    }

    /// <summary>
    /// Converts list.map(x, transform) to:
    /// ARRAY(SELECT transform FROM UNNEST(list) AS x)
    /// </summary>
    private void VisitComprehensionMap(CelComprehensionNode comp)
    {
        CelExprNode iterRange = comp.IterRange;
        string iterVar = comp.IterVar;
        CelExprNode transform = ExtractMapTransform(comp.LoopStep, comp.AccuVar);

        _dialect.WriteArraySubqueryOpen(_str);
        WithIterVar(iterVar, () => Visit(transform));
        _dialect.WriteArraySubqueryExprClose(_str);
        _str.Append(" FROM ");
        WriteComprehensionSource(iterRange, iterVar);
        _str.Append(')');
    }

    /// <summary>
    /// Converts list.filter(x, predicate) to:
    /// ARRAY(SELECT x FROM UNNEST(list) AS x WHERE predicate)
    /// </summary>
    private void VisitComprehensionFilter(CelComprehensionNode comp)
    {
        CelExprNode iterRange = comp.IterRange;
        string iterVar = comp.IterVar;
        CelExprNode predicate = ExtractFilterPredicate(comp.LoopStep);

        _dialect.WriteArraySubqueryOpen(_str);
        WriteElementOf(iterVar);
        _dialect.WriteArraySubqueryExprClose(_str);
        _str.Append(" FROM ");
        WriteComprehensionSource(iterRange, iterVar);
        _str.Append(" WHERE ");
        VisitConditionWithElement(iterVar, predicate);
        _str.Append(')');
    }

    /// <summary>
    /// Writes a comprehension as a higher-order function of its list, for a dialect that
    /// <see cref="IDialect.WritesComprehensionsAsHigherOrderFunctions"/> (conformance SPEC.md,
    /// "Comprehensions on Spark"); <paramref name="top"/> is whether it is at the top of the
    /// condition, <paramref name="underNot"/> whether it is the operand of <c>NOT</c>.
    /// <list type="bullet">
    /// <item><c>exists(L, x -&gt; p)</c>: <c>p</c> is at the top when the <c>exists()</c> is. Away
    /// from it <c>exists()</c> is NULL where <c>p</c> is NULL on an element and true on none, as
    /// CEL fails there, so <c>x == v</c> is null-safe.</item>
    /// <item><c>forall(L, x -&gt; p)</c>: <c>p</c> is never at the top.</item>
    /// <item><c>array_size(filter(L, x -&gt; p)) = 1</c> for <c>exists_one()</c>, with no list guard:
    /// <c>array_size()</c> of a NULL array is NULL whatever the settings (<c>size()</c> was -1
    /// without ANSI mode). Over a list of objects whose predicate reads a field of the
    /// element (<see cref="JsonElementsOf"/>) it is, wherever it is,
    /// <c>CASE WHEN forall(L, x -&gt; (p) IS NOT NULL) THEN array_size(filter(L, x -&gt; p)) = 1 END</c>,
    /// NULL unless <c>p</c> is not NULL on every element; the <c>forall()</c> is NULL for a NULL
    /// list, so it takes no guard.</item>
    /// <item><c>transform(L, x -&gt; e)</c> and <c>filter(L, x -&gt; p)</c>.</item>
    /// </list>
    /// <c>exists()</c>, <c>forall()</c>, <c>filter()</c> and <c>transform()</c> of a NULL array
    /// are NULL, so neither a list read from a JSON key nor a list column is guarded for them.
    /// Only a guarded or <c>CASE</c> form is parenthesized as the operand of <c>NOT</c>
    /// (<see cref="NotOperandIsCase"/>).
    /// </summary>
    private void WriteHigherOrderComprehension(CelComprehensionNode comp, ComprehensionKind kind, bool top, bool underNot)
    {
        CelExprNode range = comp.IterRange;
        string iterVar = comp.IterVar;
        SqlWriter writeList = () => WriteHigherOrderFunctionList(range);
        switch (kind)
        {
            case ComprehensionKind.EXISTS:
            {
                CelExprNode predicate = ExtractComprehensionPredicate(comp.LoopCondition, comp.LoopStep);
                _dialect.WriteHigherOrderFunction(_str, "exists", writeList, iterVar,
                    () => VisitConditionWithElement(iterVar, predicate, atTop: top));
                break;
            }
            case ComprehensionKind.ALL:
            {
                CelExprNode predicate = ExtractComprehensionPredicate(comp.LoopCondition, comp.LoopStep);
                _dialect.WriteHigherOrderFunction(_str, "forall", writeList, iterVar,
                    () => VisitConditionWithElement(iterVar, predicate, atTop: false));
                break;
            }
            case ComprehensionKind.EXISTS_ONE:
            {
                CelExprNode predicate = ExtractExistsOnePredicate(comp.LoopStep);
                if (HigherOrderExistsOneIsGuarded(comp))
                {
                    _str.Append("CASE WHEN ");
                    _dialect.WriteHigherOrderFunction(_str, "forall", writeList, iterVar, () =>
                    {
                        _str.Append('(');
                        VisitConditionWithElement(iterVar, predicate, atTop: false);
                        _str.Append(") IS NOT NULL");
                    });
                    _str.Append(" THEN array_size(");
                    _dialect.WriteHigherOrderFunction(_str, "filter", writeList, iterVar,
                        () => VisitConditionWithElement(iterVar, predicate, atTop: false));
                    _str.Append(") = 1 END");
                    break;
                }
                // array_size() of a NULL array is NULL whatever the settings, so the list takes
                // no guard (conformance SPEC.md, "NULL list columns").
                _str.Append("array_size(");
                _dialect.WriteHigherOrderFunction(_str, "filter", writeList, iterVar,
                    () => VisitConditionWithElement(iterVar, predicate));
                _str.Append(") = 1");
                break;
            }
            case ComprehensionKind.MAP:
            {
                CelExprNode transform = ExtractMapTransform(comp.LoopStep, comp.AccuVar);
                _dialect.WriteHigherOrderFunction(_str, "transform", writeList, iterVar,
                    () => WithIterVar(iterVar, () => Visit(transform)));
                break;
            }
            case ComprehensionKind.FILTER:
            {
                CelExprNode predicate = ExtractFilterPredicate(comp.LoopStep);
                // filter() drops an element on which the predicate is NULL, where CEL fails: where
                // the predicate has a failure test, or reads a field of an element of a list of
                // objects, the filter is the single-pass aggregate
                //   aggregate(L, CAST(array() AS ARRAY<T>), (__result__, x) -> CASE p WHEN TRUE
                //     THEN concat(__result__, array(x)) WHEN FALSE THEN __result__ END)
                // which is NULL where p is NULL on any element, and for a NULL list (conformance
                // SPEC.md, "Comprehensions on Spark", suite v0.23.0). Whether the predicate has a
                // test is known once it is written, so filter(L, x -> p) is written, L and p once
                // each, and turned into the aggregate in place: the SQL of filter(filter(...))
                // grows linearly with the depth, and each parameter is bound once. Only the
                // failure tests of the predicate count, not those of the list, which a receiver
                // filter() guards itself (l.filter(x, p).filter(y, true)).
                //
                // Where the type of an element is not known (a dyn JSON list, a repeated JSON
                // column with no element type), the start is slice(L, 1, 0), an empty array of
                // L's own type (suite v0.24.0). L is then written a second time, right after
                // the first, so that its parameters are bound in order; a plain filter() drops
                // that second copy and its parameters again.
                int start = _str.Length;
                _str.Append("filter(");
                WriteHigherOrderFunctionList(range);
                int afterList = _str.Length;
                bool sliceStart = HigherOrderElementTypeUnknown(range);
                int paramsAfterList = _parameters.Count;
                long boundAfterList = _boundChars;
                if (sliceStart)
                {
                    // Not counted while it is written, nor after, until it is kept.
                    WriteProvisional(() =>
                    {
                        _str.Append(", slice(");
                        WriteHigherOrderFunctionList(range);
                        _str.Append(", 1, 0)");
                    });
                }
                int paramsAfterCopy = _parameters.Count;
                long boundAfterCopy = _boundChars;
                int afterStart = _str.Length;
                // The copy does not count toward the output length until it is kept.
                long provisional = afterStart - afterList + (boundAfterCopy - boundAfterList);
                _provisionalChars += provisional;
                _str.Append(", ").Append(iterVar).Append(" -> ");
                int bodyStart = _str.Length;
                int before = _failureTestsWritten;
                VisitConditionWithElement(iterVar, predicate);
                _provisionalChars -= provisional;
                int predicateTests = _failureTestsWritten - before;
                if (!JsonElementsOf(comp).HasValue && predicateTests == 0 && PredicateCannotBeNull(iterVar, predicate))
                {
                    if (sliceStart)
                    {
                        // The copy of L bound the parameters between the two marks; those of
                        // the predicate come after them and keep their order (Spark's
                        // placeholders are positional, ?).
                        int copied = paramsAfterCopy - paramsAfterList;
                        _parameters.RemoveRange(paramsAfterList, copied);
                        _paramCount -= copied;
                        _boundChars -= boundAfterCopy - boundAfterList;
                        _str.Remove(afterList, afterStart - afterList);
                    }
                    _str.Append(')');
                    break;
                }
                string acc = FilterAccumulatorName(iterVar, range, predicate);
                var accumulator = new StringBuilder();
                if (!sliceStart)
                {
                    accumulator.Append(", ");
                    _dialect.WriteEmptyTypedArray(accumulator, HigherOrderElementTypeName(range));
                }
                accumulator.Append(", (").Append(acc).Append(", ").Append(iterVar).Append(") -> CASE ");
                _str.Remove(afterStart, bodyStart - afterStart).Insert(afterStart, accumulator.ToString());
                _str.Remove(start, "filter(".Length).Insert(start, "aggregate(");
                _str.Append(" WHEN TRUE THEN concat(").Append(acc).Append(", array(").Append(iterVar)
                    .Append(")) WHEN FALSE THEN ").Append(acc).Append(" END)");
                // The copy is kept, and counts from here (Convert checks the finished SQL too).
                CheckOutputLength();
                break;
            }
            default:
                throw ConversionException.Of(ErrorMessages.UnsupportedComprehension, "unsupported comprehension pattern");
        }
    }

    /// <summary>
    /// The accumulator of Spark's filter aggregate (conformance SPEC.md, "Comprehensions on
    /// Spark", suite v0.24.0): <c>__result__</c>, or the first of <c>__result_1__</c>,
    /// <c>__result_2__</c>, ... that is not taken. A name is taken if it is the iteration
    /// variable, an identifier or a field <paramref name="range"/> or
    /// <paramref name="predicate"/> reads (<see cref="AccumulatorFormNames"/>; a name a
    /// comprehension inside them binds for itself does not count), or the iteration variable
    /// of a comprehension around the filter, which is the parameter of a lambda around it. An
    /// identifier counts by the name the SQL gives it: a column alias
    /// (<see cref="ConvertOptions.WithColumnAliases"/>) for a free identifier, its own name for
    /// a lambda parameter (the filter's iteration variable in the predicate, or an enclosing
    /// iteration variable).
    /// </summary>
    private string FilterAccumulatorName(string iterVar, CelExprNode range, CelExprNode predicate)
    {
        IReadOnlySet<string> inRange = AccumulatorFormNames(range);
        IReadOnlySet<string> inPredicate = AccumulatorFormNames(predicate);
        // Spark resolves lambda parameters and columns without regard to case, so the names
        // taken are compared without regard to ASCII case (suite v0.25.0): beside the iteration
        // variable __RESULT__, or a column __RESULT__, the accumulator is __result_1__. Which
        // identifier is a lambda parameter is CEL scoping, and stays case-sensitive.
        var emitted = new HashSet<string>(AsciiCase.IgnoreCase);
        void Emit(IReadOnlySet<string> found, string? lambdaParam)
        {
            foreach (string entry in found)
            {
                string n = entry[2..];
                if (entry[0] == 'f' || n == lambdaParam || _comprehensionVars.Contains(n))
                {
                    emitted.Add(n);
                }
                else
                {
                    emitted.Add(_columnAliases.TryGetValue(n, out string? alias) && alias != null ? alias : n);
                }
            }
        }
        Emit(inRange, null);
        Emit(inPredicate, iterVar);
        bool Taken(string n) => AsciiCase.Equal(n, iterVar) || emitted.Contains(n)
            || _comprehensionVars.Exists(v => AsciiCase.Equal(v, n));
        string name = "__result__";
        for (int i = 1; Taken(name); i++)
        {
            name = "__result_" + i + "__";
        }
        return name;
    }

    private static readonly IReadOnlySet<string> NoNames = new HashSet<string>(StringComparer.Ordinal);

    // The identifiers ("i:name") and fields ("f:name") that may give an accumulator-form name
    // in the SQL of each expression, by id (AccumulatorFormNames).
    private readonly Dictionary<long, IReadOnlySet<string>> _accumulatorFormNames = new();

    /// <summary>
    /// Whether <paramref name="name"/> has the form of the filter accumulator,
    /// <c>__result__</c> or <c>__result_N__</c>, its letters compared without regard to ASCII
    /// case (<c>__RESULT__</c> is the same name to Spark).
    /// </summary>
    private static bool IsAccumulatorForm(string name)
    {
        if (AsciiCase.Equal(name, "__result__"))
        {
            return true;
        }
        if (name.Length <= "__result___".Length || !name.EndsWith("__", StringComparison.Ordinal)
            || !AsciiCase.Equal(name[.."__result_".Length], "__result_"))
        {
            return false;
        }
        for (int i = "__result_".Length; i < name.Length - 2; i++)
        {
            if (name[i] is < '0' or > '9')
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The identifiers (<c>i:name</c>) that <paramref name="expr"/> reads and no comprehension
    /// inside it binds (its iteration or accumulator variable), whose name or column alias has
    /// the accumulator's form (<see cref="IsAccumulatorForm"/>), and the fields (<c>f:name</c>)
    /// of that form it selects, through every kind of expression (map keys and values, struct
    /// values too). Kept by id, so each node is walked once however deep the filters nest.
    /// </summary>
    private IReadOnlySet<string> AccumulatorFormNames(CelExprNode expr)
    {
        if (_accumulatorFormNames.TryGetValue(expr.Id, out IReadOnlySet<string>? known))
        {
            return known;
        }
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        HashSet<string>? names = null;
        void Add(IEnumerable<string> found, ICollection<string>? bound = null)
        {
            foreach (string n in found)
            {
                if (bound == null || !bound.Contains(n))
                {
                    (names ??= new HashSet<string>(StringComparer.Ordinal)).Add(n);
                }
            }
        }
        switch (expr.Kind)
        {
            case CelExprKind.Ident:
            {
                string name = expr.Ident().Name;
                if (IsAccumulatorForm(name)
                    || (_columnAliases.TryGetValue(name, out string? alias) && alias != null && IsAccumulatorForm(alias)))
                {
                    Add(new[] { "i:" + name });
                }
                break;
            }
            case CelExprKind.Select:
                if (IsAccumulatorForm(expr.Select().Field))
                {
                    Add(new[] { "f:" + expr.Select().Field });
                }
                Add(AccumulatorFormNames(expr.Select().Operand));
                break;
            case CelExprKind.Call:
                if (expr.Call().Target is { } target)
                {
                    Add(AccumulatorFormNames(target));
                }
                foreach (CelExprNode arg in expr.Call().Args)
                {
                    Add(AccumulatorFormNames(arg));
                }
                break;
            case CelExprKind.List:
                foreach (CelExprNode e in expr.List().Elements)
                {
                    Add(AccumulatorFormNames(e));
                }
                break;
            case CelExprKind.Map:
                foreach (var e in expr.Map().Entries)
                {
                    Add(AccumulatorFormNames(e.Key));
                    Add(AccumulatorFormNames(e.Value));
                }
                break;
            case CelExprKind.Struct:
                foreach (var e in expr.Struct().Entries)
                {
                    Add(AccumulatorFormNames(e.Value));
                }
                break;
            case CelExprKind.Comprehension:
            {
                CelComprehensionNode comp = expr.Comprehension();
                Add(AccumulatorFormNames(comp.IterRange));
                Add(AccumulatorFormNames(comp.AccuInit));
                string[] bound = { "i:" + comp.IterVar, "i:" + comp.AccuVar };
                Add(AccumulatorFormNames(comp.LoopCondition), bound);
                Add(AccumulatorFormNames(comp.LoopStep), bound);
                Add(AccumulatorFormNames(comp.Result), bound);
                break;
            }
        }
        IReadOnlySet<string> result = names ?? NoNames;
        _accumulatorFormNames[expr.Id] = result;
        return result;
    }

    /// <summary>
    /// Whether nothing says the type of an element of <paramref name="range"/>, a list held in
    /// JSON: a <c>dyn</c> variable, a <c>dyn</c> list under a JSON column, or a repeated JSON
    /// column with no <c>element_type</c>. A list whose CEL element type is not <c>dyn</c>, or a
    /// repeated column whose schema gives the element type, is known (conformance SPEC.md,
    /// "Comprehensions on Spark", suite v0.24.0).
    /// </summary>
    private bool HigherOrderElementTypeUnknown(CelExprNode range)
    {
        if (!IsJSONArrayRange(range))
        {
            return false;
        }
        CelTypeRef? type = GetType(range);
        if (type is { HasElemType: true } && type.ElemType!.Kind != CelTypeKind.Dyn)
        {
            return false;
        }
        TableAndField? tf = GetTableAndFieldFromSelectChain(range);
        FieldSchema? field = tf != null ? FindFieldSchema(tf.Table, tf.Field) : null;
        return !(field is { Repeated: true } && !string.IsNullOrWhiteSpace(field.ElementType));
    }

    /// <summary>
    /// The SQL type name of an element of <paramref name="range"/> as a higher-order function
    /// reads it, for the accumulator of Spark's filter aggregate: an array held in JSON is read
    /// as strings (<see cref="IDialect.WriteJsonArrayValue"/>), any other list by its CEL element
    /// type.
    /// </summary>
    private string HigherOrderElementTypeName(CelExprNode range) =>
        IsJSONArrayRange(range) ? "TEXT" : CelTypeToSqlTypeName(GetType(range)?.ElemType);

    /// <summary>
    /// Writes the list of a higher-order function (<see cref="WriteHigherOrderComprehension"/>):
    /// an array held in JSON (<see cref="IsJSONArrayRange"/>) by
    /// <see cref="IDialect.WriteJsonArrayValue"/>, anything else (a column, a literal, another
    /// comprehension) as itself.
    /// </summary>
    private void WriteHigherOrderFunctionList(CelExprNode range)
    {
        if (IsJSONArrayRange(range))
        {
            _dialect.WriteJsonArrayValue(_str, () => VisitJSONArray(range));
            return;
        }
        Visit(range);
    }

    /// <summary>How an <c>all()</c>, <c>exists()</c> or <c>exists_one()</c> is written, by <see cref="ComprehensionFormOf"/>.</summary>
    /// <param name="Guard">The range is a list read from a JSON key, NULL where the key is
    /// missing: the comprehension is guarded, <c>CASE WHEN &lt;list&gt; IS NOT NULL THEN ... END</c>.</param>
    /// <param name="ColumnGuard">The range is a list column that may be NULL: the comprehension
    /// is guarded, <c>CASE WHEN &lt;column&gt; IS NOT NULL THEN ... END</c> (conformance SPEC.md,
    /// "NULL list columns").</param>
    /// <param name="AnyOf">The range is a list of JSON objects and the predicate reads a field of
    /// the element, NULL where the element lacks it: <c>exists()</c> is
    /// <c>TRUE IN (SELECT p FROM ...)</c> and <c>all()</c> <c>FALSE NOT IN (...)</c>, SQL's own
    /// any-of, NULL where no element decides and one is NULL, as CEL's fails;
    /// <c>exists_one()</c> is <c>(SELECT CASE WHEN COUNT(*) = COUNT(p) THEN ... END FROM ...)</c>.</param>
    /// <param name="SourceTest">The range is <c>map()</c> or <c>filter()</c> of a list that may
    /// be NULL and is neither a list read from a JSON key nor a list column (a conditional, a
    /// concatenation, a split): the comprehension is guarded by that list's NULL test,
    /// <c>CASE WHEN T(r) THEN ... END</c> (<see cref="NullTest"/>).</param>
    private readonly record struct ComprehensionForm(bool Guard, bool ColumnGuard, bool AnyOf, Action? SourceTest = null)
    {
        /// <summary>Whether the form is in a <c>CASE</c> that guards its range.</summary>
        public bool Guarded => Guard || ColumnGuard || SourceTest != null;
    }

    /// <summary>
    /// Works out how the comprehension <paramref name="comp"/> of kind <paramref name="kind"/>
    /// is written at the top of a condition or away from it (conformance SPEC.md, "Missing keys
    /// and JSON null", "NULL list columns"): <c>all()</c> is guarded and written as an any-of
    /// wherever it is; <c>exists()</c> only away from the top, since at the top
    /// <c>EXISTS (... WHERE p)</c>, which passes over an element whose <c>p</c> is NULL, selects
    /// the same rows; <c>exists_one()</c> is guarded away from the top only, and written as an
    /// any-of wherever it is, since <c>COUNT(*) ... WHERE p</c> is wrong at the top too. Other
    /// comprehensions keep their forms.
    /// </summary>
    private ComprehensionForm ComprehensionFormOf(CelComprehensionNode comp, ComprehensionKind kind, bool top)
    {
        bool guard;
        switch (kind)
        {
            case ComprehensionKind.ALL:
                guard = true;
                break;
            case ComprehensionKind.EXISTS when !top:
                guard = true;
                break;
            case ComprehensionKind.EXISTS_ONE:
                guard = !top;
                break;
            default:
                return default;
        }
        // Over map() or filter() of a list r, the guard is that of r itself: the subquery of
        // map() over a NULL list gives no rows, so all() over it was true (suite v0.24.0).
        CelExprNode range = GuardedRange(comp.IterRange);
        bool jsonGuard = guard && IsJsonKeyList(range);
        bool columnGuard = guard && GuardsListColumn(range, membership: false);
        // Any other source of map()/filter() that may be NULL (a conditional, a concatenation, a
        // split) is guarded by its NULL test T(r). Spark's transform()/filter() of a NULL array
        // are NULL already, and OpenSearch has no subquery.
        Action? sourceTest = guard && !jsonGuard && !columnGuard && !ReferenceEquals(range, comp.IterRange)
            && range.Id != comp.IterRange.Id
            && !_dialect.WritesComprehensionsAsHigherOrderFunctions && !_dialect.ExistsAsFieldPredicate
            ? NullTest(range) : null;
        // exists_one() beside a dyn value takes the NULL-preserving scalar subquery wherever it
        // is: COUNT(*) ... WHERE p passes over the element whose p is NULL (suite v0.27.0).
        bool anyOf = JsonElementsOf(comp).HasValue
            || (kind is ComprehensionKind.ALL or ComprehensionKind.EXISTS or ComprehensionKind.EXISTS_ONE
                && !_dialect.WritesComprehensionsAsHigherOrderFunctions && !_dialect.ExistsAsFieldPredicate
                && ComparesElementWithDynValue(comp));
        return new ComprehensionForm(jsonGuard, columnGuard, anyOf, sourceTest);
    }

    /// <summary>
    /// Whether the predicate of <paramref name="comp"/>, a comprehension over a list of scalars,
    /// compares its element with a dyn JSON value by <c>==</c> or <c>!=</c>. That comparison
    /// takes the form for two values that can be null, NULL where the value is missing, so the
    /// comprehension takes the any-of forms of a list of objects whose fields are read:
    /// <c>exists()</c> away from the top is <c>TRUE IN (SELECT p ...)</c> and <c>all()</c>
    /// <c>FALSE NOT IN (SELECT p ...)</c> (conformance SPEC.md, "Missing keys and JSON null",
    /// Elements that lack a field; suite v0.26.0). The walk does not enter a comprehension in
    /// the predicate, whose element is another, so every node is read for one comprehension
    /// only; the answer is kept by id.
    /// </summary>
    private bool ComparesElementWithDynValue(CelComprehensionNode comp)
    {
        CelExprNode predicate = IdentifyComprehension(comp) == ComprehensionKind.EXISTS_ONE
            ? ExtractExistsOnePredicate(comp.LoopStep)
            : ExtractComprehensionPredicate(comp.LoopCondition, comp.LoopStep);
        if (_comparesElementWithDynValue.TryGetValue(predicate.Id, out bool known))
        {
            return known;
        }
        string iterVar = comp.IterVar;
        bool IsElement(CelExprNode e) => e.Kind == CelExprKind.Ident && e.Ident().Name == iterVar;
        bool Find(CelExprNode e)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (e.Kind)
            {
                case CelExprKind.Call:
                {
                    CelCallNode call = e.Call();
                    if (call.Function is EQUALS or NOT_EQUALS && call.Args.Count == 2
                        && ((IsElement(call.Args[0]) && IsDynJsonValue(call.Args[1]))
                            || (IsElement(call.Args[1]) && IsDynJsonValue(call.Args[0]))))
                    {
                        return true;
                    }
                    if (call.Target != null && Find(call.Target))
                    {
                        return true;
                    }
                    foreach (CelExprNode arg in call.Args)
                    {
                        if (Find(arg)) return true;
                    }
                    return false;
                }
                case CelExprKind.Select:
                    return Find(e.Select().Operand);
                case CelExprKind.List:
                    foreach (CelExprNode el in e.List().Elements)
                    {
                        if (Find(el)) return true;
                    }
                    return false;
                default:
                    return false;
            }
        }
        bool found = Find(predicate);
        _comparesElementWithDynValue[predicate.Id] = found;
        return found;
    }

    // ComparesElementWithDynValue, by the id of the predicate.
    private readonly Dictionary<long, bool> _comparesElementWithDynValue = new();

    /// <summary>
    /// The list whose NULL test guards a comprehension over <paramref name="range"/>: the list
    /// that <c>map()</c> or <c>filter()</c> reads, through any number of them, or the range
    /// itself (conformance SPEC.md, "NULL lists in a concatenation": <c>T(r)</c> of <c>map()</c>
    /// or <c>filter()</c> of <c>r</c>; suite v0.24.0).
    /// </summary>
    private CelExprNode GuardedRange(CelExprNode range) => MapOrFilterSource(range) ?? range;

    /// <summary>
    /// Writes what <paramref name="write"/> writes, guarded as <paramref name="form"/> says: by a
    /// list read from a JSON key (<see cref="WriteJsonListGuard"/>) or by a list column
    /// (<see cref="WriteListColumnGuarded"/>).
    /// </summary>
    private void WriteComprehensionGuarded(CelExprNode range, ComprehensionForm form, Action write)
    {
        range = GuardedRange(range);
        if (form.SourceTest != null)
        {
            _str.Append("CASE WHEN ");
            form.SourceTest();
            _str.Append(" THEN ");
            write();
            _str.Append(" END");
            return;
        }
        if (form.ColumnGuard)
        {
            WriteListColumnGuarded(range, true, write);
            return;
        }
        WriteJsonListGuard(range, form.Guard, write);
    }

    /// <summary>
    /// Writes <c>&lt;prefix&gt; (SELECT &lt;predicate&gt; FROM &lt;source&gt;)</c>: <c>TRUE IN</c>
    /// for <c>exists()</c> and <c>FALSE NOT IN</c> for <c>all()</c>. The predicate is a value in a
    /// select list, away from the top. Where <paramref name="compare"/> is set and the dialect
    /// asks for it (<see cref="IDialect.CompareAnyOfSubquery"/>), the form is written
    /// <c>(&lt;form&gt;) = TRUE</c>.
    /// </summary>
    private void WriteComprehensionAnyOf(string prefix, CelExprNode iterRange, string iterVar, CelExprNode predicate, bool compare)
    {
        bool truthTest = compare && _dialect.CompareAnyOfSubquery;
        if (truthTest) _str.Append('(');
        _str.Append(prefix).Append(" (SELECT ");
        VisitConditionWithElement(iterVar, predicate, atTop: false);
        _str.Append(" FROM ");
        WriteComprehensionSource(iterRange, iterVar);
        _str.Append(')');
        if (truthTest) _str.Append(") = TRUE");
    }

    // ========================================================================
    // Comprehension Predicate Extraction
    // ========================================================================

    /// <summary>
    /// Extracts the predicate from an all/exists comprehension.
    /// The loopCondition is typically: @not_strictly_false(accuVar) &amp;&amp; step (for all)
    /// or @not_strictly_false(!accuVar) &amp;&amp; step (for exists).
    /// The actual predicate is in the loopStep.
    /// </summary>
    private CelExprNode ExtractComprehensionPredicate(CelExprNode loopCondition, CelExprNode loopStep)
    {
        // For all: step is the predicate (AND'd with current accu)
        // For exists: step is the predicate (OR'd with current accu)
        // The loopStep is typically: accuVar && predicate (all) or accuVar || predicate (exists)
        if (loopStep.Kind == CelExprKind.Call)
        {
            CelCallNode call = loopStep.Call();
            if (LOGICAL_OR == call.Function || LOGICAL_AND == call.Function)
            {
                // The predicate is the second argument (first is the accu var ref)
                if (call.Args.Count == 2)
                {
                    CelExprNode second = call.Args[1];
                    return second;
                }
            }
        }
        return loopStep;
    }

    /// <summary>
    /// Extracts the predicate from an exists_one comprehension step.
    /// Step is: conditional(predicate, accuVar + 1, accuVar)
    /// </summary>
    private CelExprNode ExtractExistsOnePredicate(CelExprNode loopStep)
    {
        if (loopStep.Kind == CelExprKind.Call)
        {
            CelCallNode call = loopStep.Call();
            if (CONDITIONAL == call.Function && call.Args.Count == 3)
            {
                return call.Args[0]; // The condition of the ternary
            }
        }
        return loopStep;
    }

    /// <summary>
    /// Extracts the transform expression from a map comprehension step.
    /// Step is: accuVar + [transform_expr]
    /// </summary>
    private CelExprNode ExtractMapTransform(CelExprNode loopStep, string accuVar)
    {
        if (loopStep.Kind == CelExprKind.Call)
        {
            CelCallNode call = loopStep.Call();
            if (ADD == call.Function && call.Args.Count == 2)
            {
                CelExprNode rhs = call.Args[1];
                if (rhs.Kind == CelExprKind.List)
                {
                    CelListNode list = rhs.List();
                    if (list.Elements.Count != 0)
                    {
                        return list.Elements[0];
                    }
                }
            }
            // Filter step wrapped in conditional
            if (CONDITIONAL == call.Function && call.Args.Count == 3)
            {
                CelExprNode trueExpr = call.Args[1];
                return ExtractMapTransform(trueExpr, accuVar);
            }
        }
        return loopStep;
    }

    /// <summary>
    /// Extracts the predicate from a filter comprehension step.
    /// Step is: conditional(predicate, accuVar + [iterVar], accuVar)
    /// </summary>
    private CelExprNode ExtractFilterPredicate(CelExprNode loopStep)
    {
        if (loopStep.Kind == CelExprKind.Call)
        {
            CelCallNode call = loopStep.Call();
            if (CONDITIONAL == call.Function && call.Args.Count == 3)
            {
                return call.Args[0];
            }
        }
        return loopStep;
    }

    // ========================================================================
    // JSON Helpers
    // ========================================================================

    /// <summary>
    /// Determines if a select expression should use JSON path access.
    /// Returns true when:
    /// <list type="bullet">
    ///   <item>the chain's root identifier was declared as a flat JSONB variable
    ///       via <c>ConvertOptions.WithJsonVariables(string...)</c>, or</item>
    ///   <item>the expression accesses a field declared as JSON/JSONB in the schema.</item>
    /// </list>
    /// </summary>
    private bool ShouldUseJSONPath(CelExprNode expr)
    {
        // Flat JSONB variables: any access whose root ident is in jsonVariables.
        // Covers both dot-notation (SELECT) and bracket-notation (CALL with @index).
        string? root = GetRootIdentName(expr);
        if (root != null && IsUnshadowedJsonVariable(root))
        {
            return true;
        }
        // A field of the element of a comprehension whose elements are JSON values.
        if (root != null && IsJSONElementVar(root))
        {
            return true;
        }
        if (_schemas == null || _schemas.Count == 0) return false;
        if (expr.Kind != CelExprKind.Select) return false;

        // A step into JSON: the operand is the JSON column itself or a value inside it,
        // reached by fields or by a string index (product.metadata["specs"].k). table.column
        // is the column, not a key of a JSON value called table.
        if (!expr.Select().TestOnly)
        {
            return SchemaChainOf(expr).KeyStep;
        }
        CelExprNode operand = expr.Select().Operand;
        return IsChainStep(operand)
            && (operand.Kind == CelExprKind.Select ? SchemaChainOf(operand).SchemaJson : SchemaChainOf(operand).KeyStep);
    }

    /// <summary>
    /// True when the expression is a column that the schema marks as JSON
    /// (<c>table.column</c>), or a field reached through one (<c>table.column.key...</c>).
    /// </summary>
    private bool IsSchemaJSONValue(CelExprNode expr) =>
        expr.Kind == CelExprKind.Select && !expr.Select().TestOnly && SchemaChainOf(expr).SchemaJson;

    /// <summary>Whether <paramref name="name"/> is the element variable of a comprehension whose elements are JSON values.</summary>
    private bool IsJSONElementVar(string name) =>
        _jsonElementVars.ContainsKey(name) && _comprehensionVars.Contains(name);

    /// <summary>
    /// True for a list held in JSON: a JSON column the schema marks as holding an array, or a
    /// list-typed value inside a JSON column or variable (<c>doc.labels</c>).
    /// </summary>
    private bool IsJSONArrayValue(CelExprNode expr)
    {
        if (!IsListType(GetType(expr))) return false;
        return ShouldUseJSONPath(expr) || IsSchemaJSONValue(expr);
    }

    /// <summary>
    /// True for the range of a comprehension that is an array held in JSON: a list-typed one
    /// (<see cref="IsJSONArrayValue"/>), or a value reached through a JSON column or variable
    /// whose CEL type is <c>dyn</c> (<c>product.metadata.labels</c>). A comprehension can range
    /// only over a list or a map, and a JSON value is not a map here, so such a value is a list.
    /// </summary>
    private bool IsJSONArrayRange(CelExprNode range)
    {
        if (IsJSONArrayValue(range) || IsJsonVariableList(range)) return true;
        CelTypeRef? type = GetType(range);
        // A value read at a list index, literal or computed, of a JSON list
        // (tree.grid[tree.n].exists(g, ...); suite v0.35.0).
        return type != null && type.Kind == CelTypeKind.Dyn
            && ((range.Kind == CelExprKind.Select && ShouldUseJSONPath(range))
                || (range.Kind == CelExprKind.Call && IsJsonListIndex(range)));
    }

    /// <summary>
    /// Walks the access chain (SELECT operand or @index args[0]) up to the
    /// root identifier and returns its name, or null if the root isn't an ident.
    /// </summary>
    private string? GetRootIdentName(CelExprNode expr)
    {
        // Walked once for a chain: every node passed on the way down gets the same answer, so a
        // later call for any of them is a lookup (linear in the chain, not quadratic).
        List<CelExprNode>? passed = null;
        string? name = null;
        CelExprNode? cur = expr;
        while (cur != null)
        {
            if (_rootIdentNames.TryGetValue(cur.Key, out name))
            {
                break;
            }
            CelExprNode? next = null;
            switch (cur.Kind)
            {
                case CelExprKind.Ident:
                    name = cur.Ident().Name;
                    break;
                case CelExprKind.Select:
                    next = cur.Select().Operand;
                    break;
                case CelExprKind.Call:
                {
                    CelCallNode call = cur.Call();
                    if (INDEX == call.Function && call.Args.Count != 0)
                    {
                        next = call.Args[0];
                    }
                    break;
                }
            }
            (passed ??= new List<CelExprNode>()).Add(cur);
            cur = next;
        }
        if (passed != null)
        {
            foreach (CelExprNode n in passed)
            {
                _rootIdentNames[n.Key] = name;
            }
        }
        return name;
    }

    /// <summary>Checks if the expression chain contains a JSON field access.</summary>
    private bool HasJSONFieldInChain(CelExprNode expr)
    {
        // Flat JSONB variable at the root counts as a JSON field for this check.
        string? root = GetRootIdentName(expr);
        if (root != null && IsUnshadowedJsonVariable(root)) return true;
        if (expr.Kind != CelExprKind.Select) return false;
        if (ShouldUseJSONPath(expr)) return true;
        return HasJSONFieldInChain(expr.Select().Operand);
    }

    /// <summary>
    /// Checks if the JSON extraction is the final (text) extraction.
    /// Used to determine whether to use -> (JSON) or ->> (text) operator.
    /// </summary>
    private bool IsJSONTextExtraction(CelExprNode expr)
    {
        // If this expression's result is used in a comparison or string context, extract as text
        // For now, the default is to extract as text (->>) for the final access
        // A non-final access (intermediate) uses -> to preserve JSON type
        CelTypeRef? type = GetType(expr);
        return type != null && type.Kind != CelTypeKind.Map && type.Kind != CelTypeKind.List;
    }

    /// <summary>Checks if a field in a select chain is a JSON array field.</summary>
    private bool IsJSONArrayField(CelExprNode expr)
    {
        TableAndField? tf = GetTableAndFieldFromSelectChain(expr);
        if (tf == null) return false;
        FieldSchema? fieldSchema = FindFieldSchema(tf.Table, tf.Field);
        return fieldSchema != null && (fieldSchema.IsJson || fieldSchema.IsJsonb) && fieldSchema.Repeated;
    }

    /// <summary>Checks if an expression is a JSON object field access.</summary>
    private bool IsJSONObjectFieldAccess(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Select) return false;
        return ShouldUseJSONPath(expr.Select().Operand);
    }

    /// <summary>Checks if an expression is a nested JSON access (operand is also a JSON select).</summary>
    private bool IsNestedJSONAccess(CelExprNode expr)
    {
        if (IsJsonVariableList(expr)) return true;
        if (expr.Kind != CelExprKind.Select) return false;
        return ShouldUseJSONPath(expr);
    }

    /// <summary>Gets the JSON array function name based on the JSON type.</summary>
    private static string GetJSONArrayFunction(bool isJSONB, bool asText)
    {
        if (isJSONB)
        {
            return asText ? "jsonb_array_elements_text" : "jsonb_array_elements";
        }
        else
        {
            return asText ? "json_array_elements_text" : "json_array_elements";
        }
    }

    /// <summary>
    /// True for one key step into a JSON value: a field (<c>doc.a</c>) where
    /// <see cref="ShouldUseJSONPath"/> holds, or a constant string index (<c>doc["a"]</c>) whose
    /// operand is a JSON value (<see cref="IsJsonValueNode"/>). Chains of either, in any mix
    /// (<c>doc.a["b"]</c>, <c>doc["a"].b</c>), are one JSON path
    /// (<see cref="CollectJsonKeyPath"/>), written as the field form <c>doc.a.b</c> is.
    /// </summary>
    private bool IsJsonKeyStep(CelExprNode expr)
    {
        if (!IsChainStep(expr)) return false;
        if (RootIsJson(expr)) return true;
        return _schemas != null && _schemas.Count != 0 && SchemaChainOf(expr).KeyStep;
    }

    /// <summary>
    /// True for an expression whose value is JSON: a JSON variable or JSON element, a JSON
    /// column of the schema, or a key step below one (<see cref="IsJsonKeyStep"/>).
    /// </summary>
    private bool IsJsonValueNode(CelExprNode expr)
    {
        if (RootIsJson(expr)) return true;
        if (!IsPathStep(expr) || _schemas == null || _schemas.Count == 0) return false;
        SchemaChain c = SchemaChainOf(expr);
        return c.KeyStep || c.SchemaJson;
    }

    /// <summary>
    /// Whether the root variable of <paramref name="expr"/>'s chain is a JSON variable or the
    /// element of a comprehension whose elements are JSON values, so that every field and index
    /// below it is a key step. Read each time: which elements are JSON depends on the scope.
    /// </summary>
    private bool RootIsJson(CelExprNode expr)
    {
        string? root = GetRootIdentName(expr);
        return root != null && (IsUnshadowedJsonVariable(root) || IsJSONElementVar(root));
    }

    /// <summary>
    /// Whether <paramref name="name"/> is a JSON variable (<see cref="ConvertOptions.WithJsonVariables"/>)
    /// that no enclosing comprehension's variable hides: a loop variable always wins over a
    /// global name, and is JSON only where its own elements are (<see cref="IsJSONElementVar"/>).
    /// </summary>
    private bool IsUnshadowedJsonVariable(string name) =>
        _jsonVariables.Contains(name) && !_comprehensionVars.Contains(name);

    /// <summary>A node a chain of keys is made of: a field (not has()) or a constant string index.</summary>
    private static bool IsChainStep(CelExprNode expr) =>
        expr.Kind == CelExprKind.Select
            ? !expr.Select().TestOnly
            : expr.Kind == CelExprKind.Call && expr.Call().Function == INDEX && expr.Call().Args.Count == 2
                && IsStringLiteral(expr.Call().Args[1]);

    /// <summary>
    /// A list index, <c>x[i]</c>: a list index step of a JSON path where <c>x</c> is JSON. The
    /// index is a literal int, uint or double (<c>x[0]</c>, <c>x[1u]</c>, <c>x[1.0]</c>), or an
    /// expression whose CEL type is a number or <c>dyn</c> (<c>x[age - 29]</c>, <c>x[tree.n]</c>),
    /// told by the syntax tree and the checked type alone, never by the text of anything
    /// (conformance SPEC.md, "JSON key chains", "List indexes that read nothing", and "Computed
    /// list indexes").
    /// </summary>
    private bool IsListIndexStep(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call || expr.Call().Function != INDEX || expr.Call().Args.Count != 2) return false;
        CelExprNode index = expr.Call().Args[1];
        if (index.Kind == CelExprKind.Constant)
        {
            return index.Constant().Kind is CelConstantKind.Int64Value or CelConstantKind.Uint64Value
                or CelConstantKind.DoubleValue;
        }
        return GetType(index)?.Kind is CelTypeKind.Int or CelTypeKind.Uint or CelTypeKind.Double or CelTypeKind.Dyn;
    }

    /// <summary>A step of a JSON path: a key (<see cref="IsChainStep"/>) or a list index (<see cref="IsListIndexStep"/>).</summary>
    private bool IsPathStep(CelExprNode expr) => IsChainStep(expr) || IsListIndexStep(expr);

    /// <summary>
    /// The path step of the list index <paramref name="index"/>, the index of a call at depth
    /// <paramref name="callDepth"/>: a literal index of a list element,
    /// <see cref="DialectBase.JsonIndexStep"/>, a uint or a double that is a whole number taken
    /// as the int it is (<c>[1u]</c>, <c>[1.0]</c>); a literal that no list has, negative, a
    /// fraction or past 2^31 - 1, <see cref="DialectBase.JsonNullIndexStep"/>, which reads
    /// nothing, as CEL fails on it; anything else a computed index,
    /// <see cref="DialectBase.JsonComputedIndexStep"/>, written as an int that is NULL where CEL
    /// fails on the index (conformance SPEC.md, "Computed list indexes", "An index into a JSON
    /// list"). No number is narrowed or wrapped: each is compared in its own type first.
    /// </summary>
    private string JsonIndexStepOf(CelExprNode index, int callDepth)
    {
        // dyn() of an index changes nothing the SQL can see: the index is its argument
        // (conformance SPEC.md, "Computed list indexes"; suite v0.35.0).
        while (index.Kind == CelExprKind.Call && index.Call().Function == "dyn" && index.Call().Target == null
            && index.Call().Args.Count == 1)
        {
            index = index.Call().Args[0];
            callDepth++;
        }
        if (index.Kind == CelExprKind.Constant)
        {
            CelConstantNode c = index.Constant();
            switch (c.Kind)
            {
                case CelConstantKind.Int64Value:
                    return c.Int64Value is >= 0 and <= int.MaxValue
                        ? DialectBase.JsonIndexStep(c.Int64Value)
                        : DialectBase.JsonNullIndexStep(_str);
                case CelConstantKind.Uint64Value:
                    return c.Uint64Value <= int.MaxValue
                        ? DialectBase.JsonIndexStep((long)c.Uint64Value)
                        : DialectBase.JsonNullIndexStep(_str);
                case CelConstantKind.DoubleValue:
                    double d = c.DoubleValue;
                    // NaN fails every comparison; -0.0 is the index 0.
                    return d >= 0 && d <= int.MaxValue && Math.Floor(d) == d
                        ? DialectBase.JsonIndexStep((long)d)
                        : DialectBase.JsonNullIndexStep(_str);
            }
        }
        // A value read from JSON, of any CEL type (a dyn key, or an int of a map<string,int>
        // held in JSON), through the JSON number test: its text is never compared as a number.
        if (IsJsonValueAccess(index))
        {
            // A number read from JSON, through a list index too, computed or not: its path,
            // collected once, written wherever K is.
            var indexPath = new List<string>();
            CelExprNode indexRoot = CollectJsonKeyPath(index, indexPath, callDepth + 1);
            if (indexPath.Count != 0)
            {
                bool jsonb = IsJsonbSource(indexRoot);
                SqlWriter writeIndexRoot = VisitJsonRoot(indexRoot, callDepth + indexPath.Count);
                return DialectBase.JsonComputedIndexStep(() =>
                    InOwnExpression(() => _dialect.WriteJsonIndexOfJsonNumber(_str, jsonb, writeIndexRoot, indexPath)));
            }
        }
        CelTypeKind? kind = GetType(index)?.Kind;
        if (kind is CelTypeKind.Double)
        {
            // A double: an index where it is a whole number in range, NULL elsewhere.
            return DialectBase.JsonComputedIndexStep(() =>
                InOwnExpression(() => _dialect.WriteJsonIndexOfDouble(_str, () => AtDepth(callDepth, () => Visit(index)))));
        }
        if (kind is CelTypeKind.Int or CelTypeKind.Uint)
        {
            // Written inside the path of the read it indexes, but an expression of its own: not a
            // step of the outer JSON access, so a JSON number in it takes its numeric form.
            return DialectBase.JsonComputedIndexStep(() =>
                InOwnExpression(() => _dialect.WriteJsonIndexOfInt(_str, () => AtDepth(callDepth, () => Visit(index)))));
        }
        throw ConversionException.Of(ErrorMessages.UnsupportedExpression,
            "this computed index into a JSON list is not supported: the index must be an int or a key of a JSON value");
    }

    /// <summary>
    /// Runs <paramref name="write"/> as an expression of its own, outside the JSON access and the
    /// comparison operand being written around it (a computed list index inside a path).
    /// </summary>
    private void InOwnExpression(Action write)
    {
        int accessDepth = _jsonAccessDepth;
        int accessSteps = _jsonAccessSteps;
        long operandId = _comparisonOperandId;
        bool operandBare = _comparisonOperandBare;
        bool intCast = _jsonIntCast;
        _jsonAccessDepth = 0;
        _jsonAccessSteps = 0;
        _comparisonOperandId = -1;
        _comparisonOperandBare = false;
        _jsonIntCast = false;
        try
        {
            write();
        }
        finally
        {
            _jsonAccessDepth = accessDepth;
            _jsonAccessSteps = accessSteps;
            _comparisonOperandId = operandId;
            _comparisonOperandBare = operandBare;
            _jsonIntCast = intCast;
        }
    }

    /// <summary>
    /// Whether the chain of path steps ending at <paramref name="expr"/> passes through a literal
    /// list index that no list has (<see cref="JsonIndexStepOf"/>), so that the JSON value read
    /// is <c>NULL</c>. One walk down the chain.
    /// </summary>
    private bool ReadsNothing(CelExprNode expr)
    {
        CelExprNode b = expr;
        while (IsPathStep(b))
        {
            if (!IsChainStep(b) && b.Call().Args[1].Kind == CelExprKind.Constant)
            {
                CelConstantNode c = b.Call().Args[1].Constant();
                bool nothing = c.Kind switch
                {
                    CelConstantKind.Int64Value => c.Int64Value is < 0 or > int.MaxValue,
                    CelConstantKind.Uint64Value => c.Uint64Value > int.MaxValue,
                    CelConstantKind.DoubleValue => !(c.DoubleValue >= 0 && c.DoubleValue <= int.MaxValue
                        && Math.Floor(c.DoubleValue) == c.DoubleValue),
                    _ => false,
                };
                if (nothing) return true;
            }
            b = ChainOperand(b);
        }
        return false;
    }

    /// <summary>
    /// Writes, and then takes back, the root and computed indexes of a path that is written as
    /// <c>NULL</c> (a read through a literal index no list has), so that they meet every check
    /// the written read would: the depth and output limits, the keys of a path in a computed
    /// index, and unsupported forms. Nothing they write or bind is kept.
    /// </summary>
    private void ValidateUnwritten(SqlWriter? writeRoot, IReadOnlyList<string> path)
    {
        int length = _str.Length;
        int parameters = _parameters.Count;
        int paramCount = _paramCount;
        long boundChars = _boundChars;
        try
        {
            writeRoot?.Invoke();
            foreach (string step in path)
            {
                if (!DialectBase.IsJsonNullIndexStep(step) && DialectBase.IsJsonComputedIndexStep(step, out SqlWriter? write))
                {
                    write!();
                }
            }
        }
        finally
        {
            _str.Length = length;
            _parameters.RemoveRange(parameters, _parameters.Count - parameters);
            _paramCount = paramCount;
            _boundChars = boundChars;
        }
    }

    /// <summary>The operand of a chain step (<see cref="IsPathStep"/>).</summary>
    private static CelExprNode ChainOperand(CelExprNode step) =>
        step.Kind == CelExprKind.Select ? step.Select().Operand : step.Call().Args[0];

    /// <summary>
    /// What the schema says of a chain step, where its root is not a JSON variable or element:
    /// <see cref="SchemaJson"/>, it is a JSON column of the schema or a field below one by
    /// fields alone (<c>product.metadata</c>, <c>product.metadata.a</c>), and
    /// <see cref="KeyStep"/>, it is a key step into a JSON value
    /// (<c>product.metadata.a</c>, <c>product.metadata["a"]</c>,
    /// <c>product.metadata["a"].b</c>).
    /// </summary>
    private readonly record struct SchemaChain(bool KeyStep, bool SchemaJson);

    /// <summary>
    /// The <see cref="SchemaChain"/> of <paramref name="step"/>, a chain step. The chain is
    /// walked down once, to the first node already classified or the first node that is not a
    /// chain step, and classified bottom up; every node on the way is cached (by node, as the
    /// answer depends only on the structure and the schemas), so classifying a chain of n keys,
    /// and asking again for any node of it, costs O(n) in all.
    /// </summary>
    private SchemaChain SchemaChainOf(CelExprNode step)
    {
        if (_schemaChains.TryGetValue(step.Key, out SchemaChain known)) return known;
        var down = new List<CelExprNode>();
        CelExprNode cur = step;
        SchemaChain below = default;
        bool belowIsStep = false;
        while (IsPathStep(cur))
        {
            if (_schemaChains.TryGetValue(cur.Key, out below))
            {
                belowIsStep = true;
                break;
            }
            down.Add(cur);
            cur = ChainOperand(cur);
        }
        // cur is the node below the last one collected: a classified step (below), or the
        // chain's base, which is no JSON value by itself here (an identifier, or a value the
        // schema knows nothing of).
        CelExprNode operand = cur;
        for (int k = down.Count - 1; k >= 0; k--)
        {
            CelExprNode n = down[k];
            SchemaChain c;
            if (n.Kind == CelExprKind.Select)
            {
                bool schemaJson = operand.Kind == CelExprKind.Ident
                    ? FindFieldSchema(operand.Ident().Name, n.Select().Field) is { IsJson: true }
                    : belowIsStep && operand.Kind == CelExprKind.Select && below.SchemaJson;
                // A step into JSON: the operand is a JSON column or a value inside it, reached
                // by fields, or a key step reached by an index.
                bool keyStep = belowIsStep
                    && (operand.Kind == CelExprKind.Select ? below.SchemaJson || below.KeyStep : below.KeyStep);
                c = new SchemaChain(keyStep, schemaJson);
            }
            else
            {
                // A string index into a JSON value, or a list index into one.
                c = new SchemaChain(belowIsStep && (below.KeyStep || below.SchemaJson), false);
            }
            _schemaChains[n.Key] = c;
            below = c;
            belowIsStep = true;
            operand = n;
        }
        return _schemaChains[step.Key];
    }

    /// <summary>
    /// Collects the keys of the chain of JSON key steps ending at <paramref name="expr"/> into
    /// <paramref name="path"/> (outermost last), each checked with
    /// <see cref="IDialect.ValidateJsonKey"/>, and returns the JSON value they start from.
    /// <paramref name="exprDepth"/> is the depth of <paramref name="expr"/> in the syntax tree:
    /// each key step lies one deeper, and the depth limit is checked at each as it is reached,
    /// so an over-deep chain fails before any more of it is read. The chain is classified once
    /// (<see cref="RootIsJson"/>, <see cref="SchemaChainOf"/>), so the work is linear.
    /// </summary>
    private CelExprNode CollectJsonKeyPath(CelExprNode expr, List<string> path, int exprDepth)
    {
        bool rootJson = RootIsJson(expr);
        bool schemas = _schemas != null && _schemas.Count != 0;
        int start = path.Count;
        CelExprNode b = expr;
        int depth = exprDepth;
        while (IsPathStep(b) && (rootJson || (schemas && SchemaChainOf(b).KeyStep)))
        {
            if (depth > _maxDepth)
            {
                throw ConversionException.Of(ErrorMessages.ConversionFailed,
                    "maximum recursion depth " + _maxDepth + " exceeded");
            }
            if (IsChainStep(b))
            {
                string key = b.Kind == CelExprKind.Select ? b.Select().Field : b.Call().Args[1].Constant().StringValue;
                _dialect.ValidateJsonKey(key);
                path.Add(key);
            }
            else
            {
                // A list index with more steps after it is a step of the one path, kept as JSON
                // (conformance SPEC.md, "JSON key chains", "A chain after a list index"), given
                // as a step marked as an index by its identity (DialectBase.JsonIndexStep).
                path.Add(JsonIndexStepOf(b.Call().Args[1], depth));
            }
            b = ChainOperand(b);
            depth++;
        }
        path.Reverse(start, path.Count - start);
        return b;
    }

    /// <summary>
    /// Builds a JSON path from a nested select chain.
    /// Returns the root expression and populates the path list.
    /// </summary>
    private CelExprNode BuildJSONPathInternal(CelExprNode expr, List<string> path)
    {
        if (expr.Kind != CelExprKind.Select) return expr;
        CelSelectNode sel = expr.Select();
        CelExprNode operand = sel.Operand;

        // Check if operand is the root JSON field
        if (!IsNestedJSONAccess(operand))
        {
            path.Insert(0, sel.Field);
            return operand;
        }

        path.Insert(0, sel.Field);
        return BuildJSONPathInternal(operand, path);
    }

    // ========================================================================
    // Schema Helpers
    // ========================================================================

    /// <summary>Extracts table and field name from a select chain like table.field or field.</summary>
    private TableAndField? GetTableAndFieldFromSelectChain(CelExprNode expr)
    {
        if (expr.Kind == CelExprKind.Select)
        {
            CelSelectNode sel = expr.Select();
            CelExprNode operand = sel.Operand;

            // Check if operand is an ident (direct field access or table.field)
            if (operand.Kind == CelExprKind.Ident)
            {
                string table = operand.Ident().Name;
                string field = sel.Field;
                return new TableAndField(table, field);
            }

            // Walk up the chain to find the root
            if (operand.Kind == CelExprKind.Select)
            {
                return GetTableAndFieldFromSelectChain(operand);
            }
        }

        // For ident expressions, there's no table prefix
        if (expr.Kind == CelExprKind.Ident)
        {
            return new TableAndField("", expr.Ident().Name);
        }

        return null;
    }

    /// <summary>Finds a field schema by table name and field name.</summary>
    private FieldSchema? FindFieldSchema(string table, string field)
    {
        if (_schemas == null) return null;

        // Try table-specific lookup first
        if (table != null && table.Length != 0)
        {
            if (_schemas.TryGetValue(table, out var schema) && schema != null)
            {
                FieldSchema? fs = schema.FindField(field);
                if (fs is not null) return fs;
            }
        }

        // Try all schemas
        foreach (Schema.Schema schema in _schemas.Values)
        {
            FieldSchema? fs = schema.FindField(field);
            if (fs is not null) return fs;
        }

        return null;
    }

    /// <summary>Gets the array dimension for a field.</summary>
    private int GetArrayDimension(CelExprNode expr)
    {
        TableAndField? tf = GetTableAndFieldFromSelectChain(expr);
        if (tf != null)
        {
            FieldSchema? fieldSchema = FindFieldSchema(tf.Table, tf.Field);
            if (fieldSchema != null && fieldSchema.Dimensions > 0)
            {
                return fieldSchema.Dimensions;
            }
        }
        return 1;
    }

    /// <summary>Simple record to hold table and field names from a select chain.</summary>
    private sealed record TableAndField(string Table, string Field);

    // ========================================================================
    // Utility Helpers
    // ========================================================================

    /// <summary>
    /// Escapes the characters that are special inside a LIKE pattern: % (any sequence),
    /// _ (any single character) and \ (the escape). Returns the pattern's value, not SQL
    /// text: quoting it as a string literal is the dialect's job
    /// (<see cref="IDialect.WriteStringLiteral"/>), because the rules for quotes and
    /// backslashes inside a literal differ between databases.
    /// </summary>
    private static string EscapeLikePattern(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '%': sb.Append("\\%"); break;
                case '_': sb.Append("\\_"); break;
                case '\\': sb.Append("\\\\"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Gets the string value from a string literal expression.</summary>
    private static string GetStringValue(CelExprNode expr)
    {
        if (IsStringLiteral(expr))
        {
            return expr.Constant().StringValue;
        }
        return "";
    }

    // ========================================================================
    // Parenthesization / Precedence Helpers
    // ========================================================================

    /// <summary>
    /// Visits an expression that is used as a boolean predicate: the whole condition, an operand
    /// of <c>AND</c>/<c>OR</c>/<c>NOT</c>, the condition of a conditional, or a comprehension's
    /// predicate. A bare boolean column is handed to <see cref="IDialect.WriteBooleanFieldPredicate"/>,
    /// which may have to spell it out as a comparison (<c>active = true</c> on OpenSearch), and a
    /// boolean literal to <see cref="IDialect.WriteConstantCondition"/> (<c>1 = 0</c> on OpenSearch).
    /// </summary>
    private void VisitPredicate(CelExprNode expr)
    {
        if (IsBoolLiteral(expr))
        {
            // Not visited, so the flags meant for it are taken here.
            bool top = _nextAtTop;
            _nextAtTop = false;
            _nextUnderNot = false;
            if (!top && WriteFoldedJsonValueIn(expr))
            {
                return;
            }
            _dialect.WriteConstantCondition(_str, expr.Constant().BooleanValue);
            return;
        }
        if (!IsBooleanField(expr))
        {
            Visit(expr);
            return;
        }
        _dialect.WriteBooleanFieldPredicate(_str, () => Visit(expr));
    }

    /// <summary>
    /// Visits an operand of <c>AND</c>, <c>OR</c> or <c>NOT</c>: a bare boolean column or a boolean
    /// literal by <see cref="VisitPredicate"/>, which never needs parentheses, anything else by
    /// <see cref="VisitMaybeNested"/>.
    /// </summary>
    private void VisitPredicateOperand(CelExprNode parent, CelExprNode child)
    {
        if (IsBooleanField(child) || IsBoolLiteral(child))
        {
            VisitPredicate(child);
            return;
        }
        VisitMaybeNested(parent, child);
    }

    /// <summary>
    /// Whether <paramref name="expr"/> is a boolean column: an identifier, or a field selection
    /// that is not a <c>has()</c> test, whose CEL type is <c>bool</c>.
    /// </summary>
    private bool IsBooleanField(CelExprNode expr)
    {
        if (expr.Kind == CelExprKind.Select)
        {
            if (expr.Select().TestOnly)
            {
                return false;
            }
        }
        else if (expr.Kind != CelExprKind.Ident)
        {
            return false;
        }
        return GetType(expr)?.Kind == CelTypeKind.Bool;
    }

    /// <summary>
    /// Visits a child expression, wrapping it in parentheses if needed based on
    /// operator precedence.
    /// </summary>
    private void VisitMaybeNested(CelExprNode parent, CelExprNode child)
    {
        bool needsParens = IsComplexOperatorWithRespectTo(parent, child)
            || (IsArithmeticOperator(parent) && IsTimeAccessorWithTopLevelOperator(child)
                && !CastsAccessorInIntDivision(child))
            || (IsMultiplicativeOrNegate(parent) && IsJsonNumber(child)
                && !(_jsonIntCast && IsIntegerType(GetType(child)) && _dialect.JsonIntIsOneTerm))
            || IsCompoundUnaryMinusIn(parent, child)
            || IsBareComparisonComprehensionIn(parent, child)
            || IsNegationOperandOfComparison(parent, child);
        if (!needsParens)
        {
            VisitOperand(parent, child);
            return;
        }
        _str.Append('(');
        long savedGroupStart = _groupStartId;
        _groupStartId = child.Id;
        VisitOperand(parent, child);
        _groupStartId = savedGroupStart;
        _str.Append(')');
    }

    /// <summary>
    /// Whether <paramref name="child"/> is <c>!x</c>, an operand of the comparison
    /// <paramref name="parent"/>: it is parenthesized, <c>active = (NOT adult)</c>, as <c>NOT</c>
    /// binds less tightly than a comparison and <c>active = NOT adult</c> is a syntax error on
    /// MySQL and Spark; on OpenSearch it is <c>active = (adult = false)</c> (conformance SPEC.md,
    /// "Negation as an operand").
    /// </summary>
    private static bool IsNegationOperandOfComparison(CelExprNode parent, CelExprNode child) =>
        child.Kind == CelExprKind.Call && child.Call().Function == LOGICAL_NOT && IsComparisonOperator(parent);

    /// <summary>
    /// Whether <paramref name="child"/> is an <c>exists_one()</c> that a dialect of higher-order
    /// functions (Spark) writes as a bare comparison, <c>array_size(filter(L, x -&gt; p)) = 1</c>,
    /// and <paramref name="parent"/> an operator other than <c>AND</c>, <c>OR</c> and <c>NOT</c>,
    /// which bind more loosely than <c>=</c>: <c>active = (array_size(...) = 1)</c>. Over a list
    /// of objects it is a <c>CASE</c>, which needs none.
    /// </summary>
    private bool IsBareComparisonComprehensionIn(CelExprNode parent, CelExprNode child)
    {
        if (!_dialect.WritesComprehensionsAsHigherOrderFunctions || child.Kind != CelExprKind.Comprehension
            || parent.Kind != CelExprKind.Call
            || parent.Call().Function is LOGICAL_AND or LOGICAL_OR or LOGICAL_NOT)
        {
            return false;
        }
        CelComprehensionNode comp = child.Comprehension();
        return IdentifyComprehension(comp) == ComprehensionKind.EXISTS_ONE && !HigherOrderExistsOneIsGuarded(comp);
    }

    /// <summary>
    /// Whether a dialect of higher-order functions (Spark) writes the <c>exists_one()</c>
    /// <paramref name="comp"/> with the <c>forall()</c> guard,
    /// <c>CASE WHEN forall(L, x -&gt; (p) IS NOT NULL) THEN array_size(filter(L, x -&gt; p)) = 1 END</c>:
    /// over a list of objects whose predicate reads a field of the element, and wherever the
    /// predicate can be NULL where CEL fails (<see cref="PredicateCannotBeNull"/>; conformance
    /// SPEC.md, "Comprehensions on Spark", suite v0.27.0).
    /// </summary>
    private bool HigherOrderExistsOneIsGuarded(CelComprehensionNode comp) =>
        JsonElementsOf(comp).HasValue || !PredicateCannotBeNull(comp.IterVar, ExtractExistsOnePredicate(comp.LoopStep));

    /// <summary>
    /// Whether the predicate <paramref name="predicate"/> of a comprehension over
    /// <paramref name="iterVar"/> cannot be NULL where CEL fails, so that Spark may keep a plain
    /// <c>filter()</c> and an unguarded <c>exists_one()</c> count (conformance SPEC.md,
    /// "Comprehensions on Spark", "A predicate that can be NULL where CEL fails", suite
    /// v0.27.0): a boolean literal; <c>==</c> or <c>!=</c> whose operands are each a literal
    /// (<c>null</c> included; a parameter in the parameterized conversion), a column (a variable
    /// of the environment, or a field of a row-typed variable) or an element; and <c>!</c>,
    /// <c>&amp;&amp;</c> and <c>||</c> of these. Anything else, a bare boolean column, an ordering
    /// comparison, a JSON value, a call, can be. The rule reads the form only. The walk follows
    /// <c>!</c>, <c>&amp;&amp;</c> and <c>||</c> only, each node once.
    /// </summary>
    private bool PredicateCannotBeNull(string iterVar, CelExprNode predicate)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (IsBoolLiteral(predicate))
        {
            return true;
        }
        if (predicate.Kind != CelExprKind.Call)
        {
            return false;
        }
        CelCallNode call = predicate.Call();
        switch (call.Function)
        {
            case LOGICAL_NOT:
                return PredicateCannotBeNull(iterVar, call.Args[0]);
            case LOGICAL_AND:
            case LOGICAL_OR:
                return PredicateCannotBeNull(iterVar, call.Args[0]) && PredicateCannotBeNull(iterVar, call.Args[1]);
            case EQUALS:
            case NOT_EQUALS:
                return call.Args.Count == 2 && IsNeverFailingOperand(iterVar, call.Args[0])
                    && IsNeverFailingOperand(iterVar, call.Args[1]);
            default:
                return false;
        }
    }

    /// <summary>
    /// For <see cref="PredicateCannotBeNull"/>: whether <paramref name="e"/> is a literal, a
    /// variable of the environment that is not held in JSON, an element (the iteration variable
    /// <paramref name="iterVar"/> or one of a comprehension around it) of a list that is not a
    /// list of JSON objects, or a field of a row-typed variable that is not a step into JSON.
    /// </summary>
    private bool IsNeverFailingOperand(string iterVar, CelExprNode e)
    {
        switch (e.Kind)
        {
            case CelExprKind.Constant:
                return true;
            case CelExprKind.Ident:
            {
                string name = e.Ident().Name;
                // The callers ask only where the comprehension's own elements are not JSON objects
                // whose fields are read (JsonElementsOf).
                if (name == iterVar)
                {
                    return true;
                }
                if (_comprehensionVars.Contains(name))
                {
                    return !IsJSONElementVar(name);
                }
                return !_jsonVariables.Contains(name) && GetType(e)?.Kind != CelTypeKind.Dyn;
            }
            case CelExprKind.Select:
                return IsFieldOfRow(e) && !IsJSONElementVar(e.Select().Operand.Ident().Name)
                    && e.Select().Operand.Ident().Name != iterVar
                    && !_comprehensionVars.Contains(e.Select().Operand.Ident().Name);
            default:
                return false;
        }
    }

    /// <summary>
    /// Visits an operand of an operator. For a comparison on a dialect whose JSON accesses
    /// need parentheses, it records whether the operand may be written bare, for
    /// <see cref="WriteJsonAccess"/>: only the left operand of a comparison that is the whole
    /// condition or the whole of a parenthesised group may (SPEC.md, "JSON access on DuckDB").
    /// </summary>
    private void VisitOperand(CelExprNode parent, CelExprNode child)
    {
        if (!_dialect.JsonAccessNeedsParentheses || !IsComparisonOperator(parent))
        {
            Visit(child);
            return;
        }
        long savedId = _comparisonOperandId;
        bool savedBare = _comparisonOperandBare;
        _comparisonOperandId = child.Id;
        _comparisonOperandBare = parent.Id == _groupStartId && parent.Call().Args[0].Id == child.Id;
        Visit(child);
        _comparisonOperandId = savedId;
        _comparisonOperandBare = savedBare;
    }

    /// <summary>
    /// True for <c>*</c>, <c>/</c>, <c>%</c> and unary minus, whose JSON number operands are
    /// parenthesised on every dialect (conformance SPEC.md, "JSON numbers"): they bind more
    /// tightly than the <c>+ 0</c> of the form on MySQL, SQLite and Spark.
    /// </summary>
    /// <summary>
    /// Whether <paramref name="child"/> is a unary minus whose SQL is more than one term
    /// (<see cref="IDialect.IsCompoundUnaryMinus"/>, OpenSearch's <c>0 - x</c>) and
    /// <paramref name="parent"/> an arithmetic operator or unary minus, where it must be
    /// parenthesized: <c>a - (0 - x)</c>, <c>(0 - x) * 2</c>.
    /// </summary>
    private bool IsCompoundUnaryMinusIn(CelExprNode parent, CelExprNode child) =>
        _dialect.IsCompoundUnaryMinus && child.Kind == CelExprKind.Call && child.Call().Function == NEGATE
            && IsArithmeticOperator(parent);

    private static bool IsMultiplicativeOrNegate(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call) return false;
        string fn = expr.Call().Function;
        return fn == MULTIPLY || fn == DIVIDE || fn == MODULO || fn == NEGATE;
    }

    /// <summary>True for <c>==</c>, <c>!=</c>, <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> and <c>&gt;=</c>.</summary>
    private static bool IsComparisonOperator(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call) return false;
        string fn = expr.Call().Function;
        return fn == EQUALS || fn == NOT_EQUALS || fn == LESS || fn == LESS_EQUALS
            || fn == GREATER || fn == GREATER_EQUALS;
    }

    /// <summary>
    /// Writes a JSON access (<c>-&gt;</c>/<c>-&gt;&gt;</c>, one or more steps) through
    /// <paramref name="write"/>, in parentheses where the dialect needs them
    /// (<see cref="IDialect.JsonAccessNeedsParentheses"/>, DuckDB). There, as SPEC.md
    /// ("JSON access on DuckDB") requires:
    /// <list type="bullet">
    /// <item>a chain of two or more steps is always parenthesised;</item>
    /// <item>a single step that is an operand of a comparison is bare only as the left
    /// operand of a comparison that is the whole condition or a whole parenthesised group
    /// (<c>page-&gt;&gt;'title' = 'test'</c>, <c>NOT (page-&gt;&gt;'title' = 'test')</c>);</item>
    /// <item>anywhere else a single step is bare only where it begins an expression, after
    /// <c>(</c> or <c>,</c> or at the start, as a function argument does
    /// (<c>json_each(doc-&gt;'labels')</c>), and parenthesised where anything precedes it.</item>
    /// </list>
    /// Inner steps of a chain are written by the outermost call and never parenthesised.
    /// </summary>
    private void WriteJsonAccess(CelExprNode expr, Action write)
    {
        if (!_dialect.JsonAccessNeedsParentheses || _jsonAccessDepth > 0)
        {
            _jsonAccessDepth++;
            try { write(); }
            finally { _jsonAccessDepth--; }
            return;
        }

        bool atExpressionStart = IsAtExpressionStart();
        int start = _str.Length;
        int savedSteps = _jsonAccessSteps;
        _jsonAccessSteps = 0;
        _jsonAccessDepth++;
        try
        {
            write();
        }
        finally
        {
            _jsonAccessDepth--;
        }
        int steps = _jsonAccessSteps;
        _jsonAccessSteps = savedSteps;

        bool bare = steps <= 1
            && (expr.Id == _comparisonOperandId ? _comparisonOperandBare : atExpressionStart);
        if (!bare)
        {
            _str.Insert(start, '(');
            _str.Append(')');
        }
    }

    /// <summary>
    /// True when nothing of the current expression precedes the write position: the output is
    /// empty, or its last character other than a space is <c>(</c> or <c>,</c>, or it ends in the
    /// <c>WHERE</c> of a comprehension's subquery, whose condition is a whole expression
    /// (<see cref="VisitConditionWithElement"/>; <c>... WHERE v-&gt;&gt;'color' LIKE 're%'</c>,
    /// conformance key_chains/loop_starts_with_field).
    /// </summary>
    private bool IsAtExpressionStart()
    {
        for (int i = _str.Length - 1; i >= 0; i--)
        {
            char c = _str[i];
            if (c == ' ') continue;
            return c == '(' || c == ','
                || (c == 'E' && i >= 5 && _str[i - 5] == ' ' && _str.ToString(i - 4, 5) == "WHERE");
        }
        return true;
    }

    /// <summary>Writes a JSON array element access, <c>operand-&gt;index</c>.</summary>
    private void WriteJsonArrayIndex(CelExprNode operand, CelExprNode index)
    {
        _jsonAccessSteps++;
        Visit(operand);
        _str.Append("->");
        Visit(index);
    }

    /// <summary>
    /// Checks if the child expression is a complex operator that needs parenthesization
    /// with respect to the parent expression.
    /// </summary>
    private bool IsComplexOperatorWithRespectTo(CelExprNode parent, CelExprNode child)
    {
        if (!IsComplexOperator(child)) return false;
        if (!IsComplexOperator(parent)) return false;

        string? parentOp = GetOperator(parent);
        string? childOp = GetOperator(child);

        if (parentOp == null || childOp == null) return false;

        // If same precedence, check for left-recursiveness
        if (IsSamePrecedence(parentOp, childOp))
        {
            // AND and OR are associative, in SQL's three-valued logic too, and the CEL parser
            // balances a chain of them (a && b && c && d is (a && b) && (c && d)), so an AND
            // under an AND or an OR under an OR is written bare on either side, as the Go
            // library does. For the other operators the right-hand side needs parens.
            if (parentOp == LOGICAL_AND || parentOp == LOGICAL_OR)
            {
                return false;
            }
            return IsLeftRecursive(parent, child);
        }

        // If child has lower precedence than parent, needs parens
        return IsLowerPrecedence(childOp, parentOp);
    }

    /// <summary>Checks if an expression is a complex operator (binary, unary, or ternary).</summary>
    private static bool IsComplexOperator(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call) return false;
        string op = expr.Call().Function;
        return IsBinaryOrTernaryOperator(op) || LOGICAL_NOT == op || NEGATE == op;
    }

    /// <summary>Gets the operator name from a call expression.</summary>
    private static string? GetOperator(CelExprNode expr)
    {
        if (expr.Kind != CelExprKind.Call) return null;
        return expr.Call().Function;
    }

    /// <summary>Checks if two operators have the same precedence.</summary>
    private static bool IsSamePrecedence(string op1, string op2)
    {
        return GetPrecedence(op1) == GetPrecedence(op2);
    }

    /// <summary>Checks if op1 has lower precedence than op2.</summary>
    private static bool IsLowerPrecedence(string op1, string op2)
    {
        return GetPrecedence(op1) > GetPrecedence(op2);
    }

    /// <summary>Gets the precedence level for an operator. Higher number = lower precedence (binds less tightly).</summary>
    private static int GetPrecedence(string op)
    {
        return PRECEDENCE_MAP.TryGetValue(op, out var p) ? p : 0;
    }

    /// <summary>
    /// Checks if a child expression is the right-hand side operand of a binary parent,
    /// making it potentially need parenthesization for left-recursive operators.
    /// </summary>
    private static bool IsLeftRecursive(CelExprNode parent, CelExprNode child)
    {
        if (parent.Kind != CelExprKind.Call) return false;
        CelCallNode call = parent.Call();
        if (call.Args.Count != 2) return false;
        // Child is left-recursive if it's the RHS of the parent
        return call.Args[1].Id == child.Id;
    }

    /// <summary>Checks if an operator name represents a binary or ternary operator.</summary>
    private static bool IsBinaryOrTernaryOperator(string op)
    {
        return op switch
        {
            CONDITIONAL or LOGICAL_AND or LOGICAL_OR or EQUALS or NOT_EQUALS
                or LESS or LESS_EQUALS or GREATER or GREATER_EQUALS
                or ADD or SUBTRACT or MULTIPLY or DIVIDE or MODULO
                or IN or OLD_IN or INDEX => true,
            _ => false,
        };
    }
}
