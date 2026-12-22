using System.Text;

namespace PrivateNetRouting.Core.Guard;

public sealed record HostsBlockState(bool Present, int EntryCount, bool Current);

/// <summary>
/// Managed block in hosts: the block is rebuilt from the list,
/// so re-applying updates it; foreign lines are left alone. Writing to the system hosts
/// file requires administrator rights (performed in the elevated helper).
/// </summary>
public static class HostsFileBlock
{
    /// <summary>
    /// Reads the state of the block: whether the markers are present, how many "0.0.0.0 name"
    /// entries are inside (counting only lines starting with "0.0.0.0 "),
    /// and whether the content matches the desired list. Read rights suffice for any user.
    /// </summary>
    public static HostsBlockState Read(string path, string begin, string end, string comment, IReadOnlyList<string> domains)
    {
        string[] lines;
        try
        {
            lines = ReadLinesWithRetry(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // no hosts file at all is an empty layer (a custom path that does not exist yet)
            return new HostsBlockState(false, 0, false);
        }

        if (IsUnterminated(lines, begin, end))
        {
            // the begin marker is there but the block has no end: its extent is unknown, so it is
            // reported present and not current, with no entries counted
            return new HostsBlockState(true, 0, false);
        }

        var inside = false;
        var block = new List<string>();
        var present = false;
        foreach (var line in lines)
        {
            if (line == begin)
            {
                inside = true;
                present = true;
                block.Add(line);
                continue;
            }

            if (line == end)
            {
                inside = false;
                block.Add(line);
                continue;
            }

            if (inside)
            {
                block.Add(line);
            }
        }

        var desired = BuildLines(begin, end, domains, comment);
        return new HostsBlockState(
            present,
            block.Count(line => line.StartsWith("0.0.0.0 ", StringComparison.Ordinal)),
            string.Join("\n", block) == string.Join("\n", desired));
    }

    /// <summary>
    /// Writes (or updates) the block; if already current, the file is left untouched. No names — no
    /// block: an existing one is removed.
    /// </summary>
    public static void Apply(string path, string begin, string end, string comment, IReadOnlyList<string> domains)
    {
        if (domains.Count == 0)
        {
            Remove(path, begin, end);
            return;
        }

        var (encoding, bom, lines) = ReadForWrite(path);
        ThrowIfUnterminated(lines, begin, end);
        var (kept, current) = Split(lines, begin, end);
        var desired = BuildLines(begin, end, domains, comment);
        if (string.Join("\n", current) == string.Join("\n", desired))
        {
            return;
        }

        WriteAll(path, [.. kept, "", .. desired, ""], encoding, bom);
    }

    /// <summary>Removes the block; if absent, the file is left untouched (but trailing blank lines are not trimmed).</summary>
    public static void Remove(string path, string begin, string end)
    {
        var (encoding, bom, lines) = ReadForWrite(path);
        ThrowIfUnterminated(lines, begin, end);
        var (kept, current) = Split(lines, begin, end);
        if (current.Count == 0)
        {
            return;
        }

        WriteAll(path, kept, encoding, bom);
    }

    /// <summary>
    /// Reads hosts without blocking a writer and retries a short sharing violation (antivirus,
    /// an editor or our own helper replacing the file): a read failure is not "the block is
    /// absent" — it propagates so the layer is reported Unknown instead of Off/Partial.
    /// </summary>
    private static string[] ReadLinesWithRetry(string path)
    {
        const int attempts = 5;
        const int delayMs = 100;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
                var lines = new List<string>();
                while (reader.ReadLine() is { } line)
                {
                    lines.Add(line);
                }

                return [.. lines];
            }
            catch (IOException ex) when (attempt < attempts - 1 && IsSharingViolation(ex))
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    /// <summary>Whether a begin marker is followed by no end marker (a hand-edited or changed-marker file).</summary>
    private static bool IsUnterminated(string[] lines, string begin, string end)
    {
        var inside = false;
        foreach (var line in lines)
        {
            if (line == begin)
            {
                inside = true;
            }
            else if (line == end)
            {
                inside = false;
            }
        }

        return inside;
    }

    /// <summary>Refuses to rewrite a file whose block has no end marker: everything after it would be swallowed.</summary>
    private static void ThrowIfUnterminated(string[] lines, string begin, string end)
    {
        if (IsUnterminated(lines, begin, end))
        {
            throw new IOException(
                $"hosts: the block begin marker '{begin}' has no matching end marker '{end}'; "
                + "fix the file by hand (or the configured markers) — refusing to rewrite it");
        }
    }

    /// <summary>Splits the file: lines outside the block (trailing blanks trimmed) and inside it.</summary>
    private static (List<string> Kept, List<string> Block) Split(string[] lines, string begin, string end)
    {
        var kept = new List<string>();
        var block = new List<string>();
        var inside = false;
        foreach (var line in lines)
        {
            if (line == begin)
            {
                inside = true;
                block.Add(line);
                continue;
            }

            if (line == end)
            {
                inside = false;
                block.Add(line);
                continue;
            }

            if (inside)
            {
                block.Add(line);
            }
            else
            {
                kept.Add(line);
            }
        }

        while (kept.Count > 0 && kept[^1] == "")
        {
            kept.RemoveAt(kept.Count - 1);
        }

        return (kept, block);
    }

    private static List<string> BuildLines(string begin, string end, IReadOnlyList<string> domains, string? comment)
    {
        var lines = new List<string> { begin };
        if (!string.IsNullOrEmpty(comment))
        {
            lines.Add(comment);
        }

        lines.AddRange(domains.Select(domain => $"0.0.0.0 {domain}"));
        lines.Add(end);
        return lines;
    }

    /// <summary>
    /// Atomic, encoding-preserving rewrite: the file's encoding is detected from its bytes (a
    /// UTF-8 BOM, valid UTF-8, or Latin-1 which maps every byte 1:1) and both the read and the
    /// write go through it, so a foreign line with non-ASCII text survives byte for byte (the
    /// managed block itself is ASCII-only); a UTF-8 BOM the file had is written back. The new
    /// content goes to a temp file next to hosts and is File.Replace'd over the original, which
    /// keeps the destination's ACL; a sharing violation (Docker, VS and friends hold hosts) is
    /// retried briefly. CRLF line endings — hosts dislikes anything else.
    /// </summary>
    private static void WriteAll(string path, List<string> lines, Encoding encoding, bool bom)
    {
        var content = string.Join("\r\n", lines) + "\r\n";
        var payload = (bom ? encoding.GetPreamble() : []).Concat(encoding.GetBytes(content)).ToArray();
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".pnr-hosts-{Guid.NewGuid():N}.tmp");
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(temp, payload);
            ReplaceWithRetry(temp, path);
        }
        catch (Exception)
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }

    /// <summary>
    /// Reads the existing file for a rewrite; a missing hosts file is treated as an empty file
    /// (a custom path not created yet, or a system without hosts), so Apply/Remove can create it.
    /// </summary>
    private static (Encoding Encoding, bool Bom, string[] Lines) ReadForWrite(string path)
    {
        if (!File.Exists(path))
        {
            return (new UTF8Encoding(false), false, []);
        }

        var bytes = File.ReadAllBytes(path);
        var (encoding, bom) = DetectEncoding(bytes);
        return (encoding, bom, File.ReadAllLines(path, encoding));
    }

    /// <summary>
    /// The file's encoding: UTF-8 (emitting the BOM when the file had one — the preamble is
    /// only produced by an encoding instance built for it) when the bytes are valid UTF-8,
    /// Latin-1 otherwise.
    /// </summary>
    private static (Encoding Encoding, bool Bom) DetectEncoding(byte[] bytes)
    {
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        try
        {
            new UTF8Encoding(false, true).GetString(bytes);
            return (new UTF8Encoding(bom), bom);
        }
        catch (DecoderFallbackException)
        {
            return (Encoding.Latin1, false);
        }
    }

    private static void ReplaceWithRetry(string temp, string path)
    {
        const int attempts = 5;
        const int delayMs = 200;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Replace(temp, path, destinationBackupFileName: null);
                return;
            }
            catch (FileNotFoundException)
            {
                // no hosts (yet) to replace: a plain move puts the file in place
                File.Move(temp, path);
                return;
            }
            catch (IOException ex) when (attempt < attempts - 1 && IsSharingViolation(ex))
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    /// <summary>ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION — another process holds the file.</summary>
    private static bool IsSharingViolation(IOException ex) =>
        ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);
}
