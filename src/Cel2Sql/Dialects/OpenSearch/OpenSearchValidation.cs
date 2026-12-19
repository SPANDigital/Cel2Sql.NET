namespace Cel2Sql.Dialects.OpenSearch;

/// <summary>
/// OpenSearch SQL field name validation and reserved keywords.
/// Ported from the Go <c>dialect/opensearch/validation.go</c> implementation.
/// </summary>
internal static class OpenSearchValidation
{
    /// <summary>OpenSearch documents no identifier length limit, so none is enforced (0).</summary>
    internal const int MaxIdentifierLength = 0;

    /// <summary>
    /// The keywords of the OpenSearch SQL grammar (<c>OpenSearchSQLLexer.g4</c>) that cannot be
    /// used as a bare identifier. The grammar's <c>keywordsCanBeId</c> rule lets function names
    /// such as <c>nested</c>, <c>score</c>, <c>query</c> and words such as <c>host</c> or
    /// <c>message</c> be used as field names, so those are deliberately absent.
    /// </summary>
    private static readonly IReadOnlySet<string> ReservedSqlKeywords = new HashSet<string>
    {
        "all", "and", "as", "asc", "between",
        "boolean", "by", "case", "cast", "cross",
        "date", "datetime", "day", "delete", "desc",
        "describe", "distinct", "double", "else", "end",
        "escape", "exists", "false", "first", "float",
        "from", "group", "having", "hour", "in",
        "inner", "int", "integer", "interval", "is",
        "join", "last", "left", "like", "limit",
        "long", "match", "microsecond", "minus", "minute",
        "missing", "month", "natural", "not", "null",
        "nulls", "on", "or", "order", "outer",
        "over", "partition", "quarter", "regexp", "right",
        "second", "select", "show", "string", "then",
        "time", "timestamp", "true", "union", "using",
        "week", "when", "where", "year",
    };

    /// <summary>
    /// Validates that a field name is a bare OpenSearch SQL identifier
    /// (<c>^[a-zA-Z_][a-zA-Z0-9_]*$</c>) and not a reserved keyword. Field names in an index
    /// mapping may contain other characters, but cel2sql never quotes identifiers, so only
    /// names that are valid bare identifiers are accepted.
    /// </summary>
    internal static void ValidateFieldName(string? name)
        => FieldNameValidator.Validate(name, "OpenSearch", MaxIdentifierLength, ReservedSqlKeywords);

    internal static IReadOnlySet<string> GetReservedKeywords() => ReservedSqlKeywords;
}
