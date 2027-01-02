namespace Cel2Sql.Dialects;

/// <summary>
/// Marks the writer of the argument of a table-valued loop source (SQLite's <c>json_each</c>)
/// that reads a column of the outer row, not qualified, named as one of the source's own
/// columns (conformance SPEC.md, "Columns of a loop source"). SQLite reads an argument of a
/// table-valued function as a constraint on its hidden columns, so <c>json_each(value)</c>
/// reads its own column <c>value</c>; a dialect that sees a marked writer reads the argument
/// through a derived table first. The converter decides from the syntax tree, never from the
/// text, and the mark travels with the delegate, so a dialect needs no state.
/// </summary>
public static class SourceColumnArgument
{
    private sealed class Marked
    {
        private readonly SqlWriter _write;

        internal Marked(SqlWriter write) => _write = write;

        internal void Write() => _write();
    }

    /// <summary>A writer that writes as <paramref name="write"/> does and is marked.</summary>
    public static SqlWriter Mark(SqlWriter write) =>
        write.Target is Marked ? write : new Marked(write).Write;

    /// <summary>Whether <paramref name="write"/> was marked by <see cref="Mark"/>.</summary>
    public static bool IsMarked(SqlWriter write) => write.Target is Marked;

    /// <summary>
    /// The names of the columns of SQLite's <c>json_each</c>, hidden ones included, compared
    /// without regard to ASCII case.
    /// </summary>
    public static bool IsJsonEachColumnName(string name) => name.ToLowerInvariant() is
        "key" or "value" or "type" or "atom" or "id" or "parent" or "fullkey" or "path" or "json" or "root";
}
