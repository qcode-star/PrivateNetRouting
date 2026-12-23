namespace PrivateNetRouting.Core.Guard;

/// <summary>
/// Surgical editing of a TOML text as lines: finding tables and keys and rewriting single lines,
/// so that everything the owner and the app wrote survives. Not a TOML parser: the callers refuse
/// the shapes that would need one.
/// </summary>
internal static class TomlLineEditor
{
    /// <summary>
    /// Splits a TOML text into lines without terminators, dropping the empty tail of a trailing
    /// newline (a text without one is written back with a terminator — the usual TOML style).
    /// </summary>
    public static List<string> SplitLines(string text)
    {
        var lines = text.Length == 0
            ? []
            : text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    /// <summary>
    /// Marks the structural lines: those that start outside any value — not inside a multi-line
    /// basic (""") or literal (''') string and not inside a multi-line array or inline table.
    /// Only such a line can be a table header or begin a key; the rest continue the value of the
    /// key above them (a section header or a key there means nothing).
    /// </summary>
    public static bool[] StructuralLines(IReadOnlyList<string> lines)
    {
        var structural = new bool[lines.Count];
        var openString = ""; // the delimiter of an open multi-line string
        var depth = 0; // open [ and { of a value
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            structural[i] = openString.Length == 0 && depth == 0;
            var position = 0;
            if (structural[i] && line.TrimStart().StartsWith('['))
            {
                // a table header: its brackets are not a value
                continue;
            }

            while (position < line.Length)
            {
                if (openString.Length > 0)
                {
                    var close = FindClosing(line, position, openString);
                    if (close < 0)
                    {
                        break;
                    }

                    position = close + openString.Length;
                    openString = "";
                    continue;
                }

                var c = line[position];
                if (c == '#')
                {
                    break;
                }

                if (line.AsSpan(position).StartsWith("\"\"\"") || line.AsSpan(position).StartsWith("'''"))
                {
                    openString = line.Substring(position, 3);
                    position += 3;
                    continue;
                }

                if (c is '"' or '\'')
                {
                    var close = FindClosing(line, position + 1, c.ToString());
                    // an unterminated one-line string is invalid TOML: the rest of the line is its text
                    position = close < 0 ? line.Length : close + 1;
                    continue;
                }

                if (c is '[' or '{')
                {
                    depth++;
                }
                else if ((c is ']' or '}') && depth > 0)
                {
                    depth--;
                }

                position++;
            }
        }

        return structural;
    }

    /// <summary>The index of the closing delimiter at or after start; a backslash escapes in basic strings only.</summary>
    private static int FindClosing(string line, int start, string delimiter)
    {
        var escapes = delimiter[0] == '"';
        for (var i = start; i <= line.Length - delimiter.Length; i++)
        {
            if (escapes && line[i] == '\\')
            {
                i++;
                continue;
            }

            if (string.CompareOrdinal(line, i, delimiter, 0, delimiter.Length) == 0)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The first line after the value that begins at keyLine: the next structural line (or the end).</summary>
    public static int AfterValue(bool[] structural, int keyLine)
    {
        var next = keyLine + 1;
        while (next < structural.Length && !structural[next])
        {
            next++;
        }

        return next;
    }

    /// <summary>"[features]" → "features"; "[[x]]" → "x"; dotted and quoted parts are normalized.</summary>
    public static string HeaderName(string trimmed)
    {
        var name = StripComment(trimmed).TrimStart('[').TrimEnd(']').Trim();
        return NormalizeKey(name);
    }

    /// <summary>Key part of a "key = value" line, dotted and quoted parts normalized; null — not a key line.</summary>
    public static string? KeyOf(string trimmed)
    {
        var eq = trimmed.IndexOf('=');
        if (eq <= 0 || trimmed.StartsWith('#'))
        {
            return null;
        }

        var key = trimmed[..eq].Trim();
        return key.Length == 0 ? null : NormalizeKey(key);
    }

    /// <summary>The value of a "key = value" line without its trailing comment.</summary>
    public static string ValueOf(string trimmed)
    {
        var value = trimmed[(trimmed.IndexOf('=') + 1)..];
        var comment = CommentStart(value);
        return (comment < 0 ? value : value[..comment]).Trim();
    }

    public static string NormalizeKey(string key) =>
        string.Join('.', key.Split('.').Select(part => part.Trim().Trim('\'', '"')));

    /// <summary>The line without its trailing # comment (a # inside a quoted string stays).</summary>
    public static string StripComment(string line)
    {
        var comment = CommentStart(line);
        return comment < 0 ? line : line[..comment].TrimEnd();
    }

    /// <summary>
    /// The line with its value replaced; the key spelling, the spacing around '=' and an inline
    /// comment are kept (the desktop app's own style stays recognizable).
    /// </summary>
    public static string ReplaceValueWith(string line, string value)
    {
        var eq = line.IndexOf('=');
        var tail = line[(eq + 1)..];
        var start = CommentStart(tail);
        var comment = start < 0 ? "" : "  " + tail[start..].Trim();

        return $"{line[..eq].TrimEnd()} = {value}{comment}";
    }

    /// <summary>
    /// <see cref="ReplaceValueWith"/> on the line at index. A value running over several lines is
    /// refused: rewriting its first line alone would leave the rest behind as invalid TOML.
    /// </summary>
    public static void ReplaceValueAt(List<string> lines, bool[] structural, int index, string value)
    {
        RequireOneLine(lines, structural, index);
        lines[index] = ReplaceValueWith(lines[index], value);
    }

    public static void RequireOneLine(IReadOnlyList<string> lines, bool[] structural, int index)
    {
        if (AfterValue(structural, index) != index + 1)
        {
            throw new InvalidDataException(
                $"the value of '{KeyOf(lines[index].Trim())}' spans several lines — set it by hand, the file is left untouched");
        }
    }

    /// <summary>The section header and the line where it ends (the next header or the end of the file).</summary>
    public static (int Header, int End)? FindSection(IReadOnlyList<string> lines, bool[] structural, string name)
    {
        var header = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!structural[i])
            {
                continue;
            }

            var trimmed = lines[i].Trim();
            if (!IsHeader(trimmed))
            {
                continue;
            }

            if (header < 0)
            {
                if (HeaderName(trimmed) == name)
                {
                    header = i;
                }
            }
            else
            {
                return (header, i);
            }
        }

        return header < 0 ? null : (header, lines.Count);
    }

    /// <summary>
    /// The top-level key and its value; null when the key is absent from the root region. A key
    /// after the first table header belongs to that table, not to the root.
    /// </summary>
    public static (int Index, string Value)? FindRootKey(IReadOnlyList<string> lines, bool[] structural, string key)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (!structural[i])
            {
                continue;
            }

            var trimmed = lines[i].Trim();
            if (IsHeader(trimmed))
            {
                return null;
            }

            if (KeyOf(trimmed) == key)
            {
                return (i, ValueOf(trimmed));
            }
        }

        return null;
    }

    /// <summary>The first table header; -1 — the file has no table header.</summary>
    public static int FirstHeader(IReadOnlyList<string> lines, bool[] structural)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (!structural[i])
            {
                continue;
            }

            var trimmed = lines[i].Trim();
            if (IsHeader(trimmed))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Keys of a section, normalized and with the value's inline comment stripped; null — no such section.</summary>
    public static Dictionary<string, string>? ReadSectionKeys(IReadOnlyList<string> lines, bool[] structural, string name)
    {
        if (FindSection(lines, structural, name) is not { } bounds)
        {
            return null;
        }

        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = bounds.Header + 1; i < bounds.End; i++)
        {
            if (!structural[i])
            {
                continue;
            }

            var trimmed = lines[i].Trim();
            var key = KeyOf(trimmed);
            if (key is not null && !keys.ContainsKey(key))
            {
                keys[key] = ValueOf(trimmed);
            }
        }

        return keys;
    }

    /// <summary>
    /// Rewrites the maintained keys of a section, inserting the missing ones right after its
    /// header in the declared order; foreign keys of the section stay where they are.
    /// </summary>
    public static void SetSectionKeys(
        List<string> lines,
        bool[] structural,
        int header,
        int end,
        IReadOnlyList<(string Key, string Value)> keys)
    {
        var existing = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = header + 1; i < end; i++)
        {
            if (!structural[i])
            {
                continue;
            }

            var key = KeyOf(lines[i].Trim());
            if (key is not null && !existing.ContainsKey(key))
            {
                existing[key] = i;
            }
        }

        var missing = new List<(string Key, string Value)>();
        foreach (var (key, value) in keys)
        {
            if (existing.TryGetValue(NormalizeKey(key), out var index))
            {
                ReplaceValueAt(lines, structural, index, value);
            }
            else
            {
                missing.Add((key, value));
            }
        }

        for (var i = missing.Count - 1; i >= 0; i--)
        {
            lines.Insert(header + 1, $"{missing[i].Key} = {missing[i].Value}");
        }
    }

    /// <summary>Every structural key line of the TOML text with its current section ("" at the root).</summary>
    public static IEnumerable<(int Index, string Section, string Key, string Value, string Trimmed)> SectionKeyEntries(
        IReadOnlyList<string> lines, bool[] structural)
    {
        var current = "";
        for (var i = 0; i < lines.Count; i++)
        {
            if (!structural[i])
            {
                continue;
            }

            var trimmed = lines[i].Trim();
            if (IsHeader(trimmed))
            {
                current = HeaderName(trimmed);
                continue;
            }

            var key = KeyOf(trimmed);
            if (key is not null)
            {
                yield return (i, current, key, ValueOf(trimmed), trimmed);
            }
        }
    }

    /// <summary>Top-level comma-separated entries of an inline table body (quotes and nested containers kept intact).</summary>
    public static List<string> SplitInlineEntries(string body)
    {
        var entries = new List<string>();
        var start = 0;
        var depth = 0;
        var quote = '\0';
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c is '{' or '[')
            {
                depth++;
            }
            else if (c is '}' or ']')
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                entries.Add(body[start..i]);
                start = i + 1;
            }
        }

        entries.Add(body[start..]);
        return entries;
    }

    /// <summary>The braces of the inline table that is the line's value; false — the line holds no complete one.</summary>
    public static bool TryFindInlineTable(string line, out int brace, out int close)
    {
        brace = -1;
        close = -1;
        var eq = line.IndexOf('=');
        if (eq < 0 || (brace = line.IndexOf('{', eq + 1)) < 0)
        {
            return false;
        }

        var depth = 0;
        var quote = '\0';
        for (var i = brace; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}' && --depth == 0)
            {
                close = i;
                return true;
            }
        }

        return false;
    }

    public static string Unquote(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length >= 2 && trimmed[0] == trimmed[^1] && trimmed[0] is '"' or '\''
            ? trimmed[1..^1]
            : trimmed;
    }

    /// <summary>The index of the # that starts a comment, a # inside a quoted string aside; -1 — none.</summary>
    private static int CommentStart(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '#')
            {
                return i;
            }

            if (text[i] is '"' or '\'')
            {
                var end = text.IndexOf(text[i], i + 1);
                if (end < 0)
                {
                    break;
                }

                i = end;
            }
        }

        return -1;
    }

    /// <summary>Whether a trimmed structural line is a table header.</summary>
    public static bool IsHeader(string trimmed) => trimmed.StartsWith('[') && trimmed.IndexOf(']') > 1;

    /// <summary>The newline style of an existing text, LF for a fresh one.</summary>
    public static string NewlineOf(string? text) =>
        text is not null && text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    /// <summary>The lines back as a text with a closing terminator.</summary>
    public static string Join(IEnumerable<string> lines, string newline) => string.Join(newline, lines) + newline;

    /// <summary>A new table with its keys, one blank line apart from what precedes it at the end of the file.</summary>
    public static List<string> SectionBlock(IReadOnlyList<string> lines, string name, IEnumerable<(string Key, string Value)> keys)
    {
        var block = new List<string>();
        if (lines.Count > 0 && lines[^1].Trim().Length > 0)
        {
            block.Add("");
        }

        block.Add($"[{name}]");
        block.AddRange(keys.Select(key => $"{key.Key} = {key.Value}"));
        return block;
    }

    /// <summary>
    /// Removes a table that holds nothing but blank lines; one that stood last takes the blank
    /// line before it along. A header with a comment is the owner's and stays.
    /// </summary>
    public static void DropSectionIfEmpty(List<string> lines, string name)
    {
        if (FindSection(lines, StructuralLines(lines), name) is not { } bounds
            || lines[bounds.Header].Contains('#')
            || lines.Skip(bounds.Header + 1).Take(bounds.End - bounds.Header - 1).Any(line => line.Trim().Length > 0))
        {
            return;
        }

        var last = bounds.End >= lines.Count;
        lines.RemoveRange(bounds.Header, bounds.End - bounds.Header);
        if (last && lines.Count > 0 && lines[^1].Trim().Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }
    }

    public static void AppendSection(List<string> lines, string name, IEnumerable<(string Key, string Value)> keys) =>
        lines.AddRange(SectionBlock(lines, name, keys));
}
