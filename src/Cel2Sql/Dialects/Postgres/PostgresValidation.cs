using System.Globalization;
using Cel2Sql.Errors;

namespace Cel2Sql.Dialects.Postgres;

/// <summary>
/// PostgreSQL-specific field name validation and reserved keyword management.
/// Ported from the Go <c>dialect/postgres/validation.go</c> implementation.
/// </summary>
internal static class PostgresValidation
{
    /// <summary>Maximum identifier length in PostgreSQL (NAMEDATALEN - 1).</summary>
    internal const int MaxIdentifierLength = 63;

    /// <summary>
    /// The PostgreSql list of the conformance suite's SPEC.md, appendix "Reserved words"
    /// (<see cref="ReservedWords"/>).
    /// </summary>
    private static readonly IReadOnlySet<string> ReservedSqlKeywords = ReservedWords.PostgreSql;

    /// <summary>
    /// Validates a field name for use as a PostgreSQL identifier.
    /// </summary>
    /// <param name="name">The field name to validate.</param>
    /// <exception cref="ConversionException">
    /// If the field name is empty, too long, contains invalid characters, or is a reserved keyword.
    /// </exception>
    internal static void ValidateFieldName(string? name)
        => FieldNameValidator.Validate(name, "PostgreSQL", MaxIdentifierLength, ReservedSqlKeywords);

    /// <summary>
    /// Returns the set of reserved SQL keywords for PostgreSQL.
    /// </summary>
    /// <returns>An unmodifiable set of lowercased reserved keywords.</returns>
    internal static IReadOnlySet<string> GetReservedKeywords() => ReservedSqlKeywords;
}
