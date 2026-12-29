namespace Cel2Sql.Schema;

/// <summary>
/// Families of the SQL type names a schema declares.
/// </summary>
internal static class SchemaTypes
{
    private static readonly HashSet<string> TextFamily = new(StringComparer.Ordinal)
    {
        "string",
        "text", "varchar", "char", "character", "character varying", "bpchar",
        "tinytext", "mediumtext", "longtext",
        "keyword",
    };

    /// <summary>
    /// Whether <paramref name="sqlType"/> is a name of the text family (conformance SPEC.md,
    /// "Addition and concatenation", suite v0.24.0): compared without regard to case, and with
    /// a length or other argument in parentheses ignored (<c>varchar(255)</c>).
    /// </summary>
    internal static bool IsTextFamily(string? sqlType)
    {
        if (string.IsNullOrWhiteSpace(sqlType))
        {
            return false;
        }
        string t = sqlType.Trim().ToLowerInvariant();
        int paren = t.IndexOf('(');
        return TextFamily.Contains((paren >= 0 ? t[..paren] : t).Trim());
    }
}
