namespace Cel2Sql.Dialects.OpenSearch;

/// <summary>
/// OpenSearch SQL field name validation and reserved keywords.
/// Ported from the Go <c>dialect/opensearch/validation.go</c> implementation.
/// </summary>
internal static class OpenSearchValidation
{
    /// <summary>
    /// The longest field name: <c>index.mapping.field_name_length.limit</c>, whose default is
    /// 50,000 on 3.5.0, counted for each segment of a path (conformance SPEC.md, "Limits",
    /// "Column names"; suite v0.31.0).
    /// </summary>
    internal const int MaxIdentifierLength = 50000;

    /// <summary>
    /// The OpenSearch list of the conformance suite's SPEC.md, appendix "Reserved words"
    /// (<see cref="ReservedWords"/>).
    /// </summary>
    private static readonly IReadOnlySet<string> ReservedSqlKeywords = ReservedWords.OpenSearch;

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
