using System.Text.RegularExpressions;

namespace PrivateNetRouting.Core.Guard;

/// <summary>
/// The backup-slot contract shared by the C# file writers (<see cref="ClaudeSettingsGuard.Backup"/>/
/// <see cref="ClaudeSettingsGuard.PruneBackups"/>) and the bash scripts sent into WSL
/// (<see cref="WslConfigGuard.PnrBakFn"/>): numbered slots <c>&lt;file&gt;.pnr-bak-&lt;n&gt;</c>,
/// a state already preserved in a slot is not copied again (the matching copy is touched), a free
/// slot is used first and otherwise the slot preserved longest ago is reused; legacy
/// <c>&lt;file&gt;.bak-&lt;timestamp&gt;</c> copies are pruned and at most <see cref="Count"/> slots
/// are kept.
/// </summary>
internal static partial class BackupSlots
{
    /// <summary>How many backup slots are kept per file.</summary>
    public const int Count = 3;

    /// <summary>The infix of a numbered backup slot.</summary>
    public const string Prefix = ".pnr-bak-";

    /// <summary>The file-name glob suffix of a legacy timestamped copy (C# <c>Directory.GetFiles</c>).</summary>
    public const string LegacyGlobSuffix = ".bak-2*";

    /// <summary>The find pattern of a legacy timestamped copy inside the distro scripts.</summary>
    public const string LegacyBashPattern = ".bak-2[0-9][0-9][0-9][0-9][0-9][0-9][0-9]-[0-9][0-9][0-9][0-9][0-9][0-9]";

    /// <summary>
    /// What follows the file name in a legacy copy, exactly: the glob above also matches files the
    /// owner named themselves, and those are not ours to delete.
    /// </summary>
    [GeneratedRegex(@"^\.bak-2[0-9]{7}-[0-9]{6}\z")]
    public static partial Regex LegacySuffix();

    /// <summary>The slot numbers in contract order.</summary>
    public static IReadOnlyList<string> Numbers { get; } = ["1", "2", "3"];

    /// <summary>The path of one numbered backup slot of <paramref name="path"/>.</summary>
    public static string PathFor(string path, string number) => $"{path}{Prefix}{number}";
}
