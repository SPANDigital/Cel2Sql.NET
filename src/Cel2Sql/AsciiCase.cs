namespace Cel2Sql;

/// <summary>
/// Compares names as SQL engines that fold or ignore case see them: ASCII letters <c>A</c> to
/// <c>Z</c> equal <c>a</c> to <c>z</c>, and nothing else is folded (conformance SPEC.md, "JSON
/// lists", Names that differ only in case, and "Comprehensions on Spark", Names are compared
/// without regard to case; suite v0.25.0). PostgreSQL folds an unquoted name to lower case, and
/// Spark resolves lambda parameters and columns without regard to case. CEL's own scoping stays
/// case-sensitive, so this is used only where a SQL name is chosen.
/// </summary>
internal sealed class AsciiCase : IEqualityComparer<string>
{
    public static readonly AsciiCase IgnoreCase = new();

    private AsciiCase()
    {
    }

    public static bool Equal(string? a, string? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }
        if (a == null || b == null || a.Length != b.Length)
        {
            return false;
        }
        for (int i = 0; i < a.Length; i++)
        {
            if (Fold(a[i]) != Fold(b[i]))
            {
                return false;
            }
        }
        return true;
    }

    bool IEqualityComparer<string>.Equals(string? x, string? y) => Equal(x, y);

    public int GetHashCode(string obj)
    {
        var hash = new HashCode();
        foreach (char c in obj)
        {
            hash.Add(Fold(c));
        }
        return hash.ToHashCode();
    }

    private static char Fold(char c) => c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : c;
}
