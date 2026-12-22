namespace PrivateNetRouting.Core.SystemOps;

/// <summary>
/// Shared quoting helpers for values embedded into generated PowerShell and bash scripts:
/// one implementation per context so a config value cannot break out of its literal.
/// </summary>
public static class ShellQuoting
{
    /// <summary>
    /// A single-quoted PowerShell string literal: every character PowerShell accepts as a
    /// single-quote delimiter (ASCII apostrophe and U+2018..U+201B) is doubled.
    /// </summary>
    public static string PowerShellSingleQuote(string value)
    {
        var escaped = value
            .Replace("'", "''", StringComparison.Ordinal)
            .Replace("\u2018", "\u2018\u2018", StringComparison.Ordinal)
            .Replace("\u2019", "\u2019\u2019", StringComparison.Ordinal)
            .Replace("\u201A", "\u201A\u201A", StringComparison.Ordinal)
            .Replace("\u201B", "\u201B\u201B", StringComparison.Ordinal);
        return "'" + escaped + "'";
    }

    /// <summary>A single-quoted bash word; quotes and line breaks stay inside the literal.</summary>
    public static string BashSingleQuote(string value)
    {
        var escaped = value.Replace("'", "'\\''", StringComparison.Ordinal);
        escaped = escaped
            .Replace("\r", "'$'\\r''", StringComparison.Ordinal)
            .Replace("\n", "'$'\\n''", StringComparison.Ordinal);
        return "'" + escaped + "'";
    }

    /// <summary>The body of a bash double-quoted string (the caller supplies the quotes); line breaks become ANSI-C pieces.</summary>
    public static string BashDoubleQuote(string value)
    {
        var escaped = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal);
        return escaped
            .Replace("\r", "\"$'\\r'\"", StringComparison.Ordinal)
            .Replace("\n", "\"$'\\n'\"", StringComparison.Ordinal);
    }
}
