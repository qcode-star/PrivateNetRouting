using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Guard;

/// <summary>Values of the machine-wide Codex requirements file; null — the key is absent or unparsable.</summary>
public sealed record CodexRequirementsValues(
    bool FileExists,
    bool? InAppUpdates,
    bool? DaemonUpdates,
    bool? FeedbackEnabled,
    bool? CheckForUpdate)
{
    /// <summary>The managed shape: in-app updates off, daemon updates off, feedback off, startup update check off.</summary>
    public bool UpToDate => InAppUpdates == false && DaemonUpdates == false && FeedbackEnabled == false && CheckForUpdate == false;

    public static CodexRequirementsValues Missing => new(false, null, null, null, null);

    /// <summary>The requirements line of the egress-policy status text.</summary>
    public string Describe() =>
        UpToDate
            ? "Codex requirements up to date"
            : $"Codex requirements: in_app_updates={GuardText.Bool(InAppUpdates)}, daemon_updates={GuardText.Bool(DaemonUpdates)}, feedback.enabled={GuardText.Bool(FeedbackEnabled)}, check_for_update_on_startup={GuardText.Bool(CheckForUpdate)} (expected false)";
}

/// <summary>
/// The machine-wide managed requirements of Codex (the system requirements.toml): the policy
/// layer that stops the desktop app's own in-app updater (the Store pass stays the manual update
/// path), the CLI app-server daemon's own updater, feedback uploads and the CLI's startup update
/// check. Writing requires administrator rights (the elevated helper); reading is available to
/// everyone.
/// </summary>
public interface ICodexRequirementsStore
{
    CodexRequirementsValues Read();

    /// <summary>Requires administrator rights: writes the maintained keys, foreign keys survive.</summary>
    void Apply();

    /// <summary>Requires administrator rights: removes the maintained keys, foreign keys survive.</summary>
    void Remove();
}

/// <summary>The file-backed requirements store at codex.requirementsPath.</summary>
public sealed class FileCodexRequirementsStore(string path) : ICodexRequirementsStore
{
    public CodexRequirementsValues Read()
    {
        if (!File.Exists(path))
        {
            return CodexRequirementsValues.Missing;
        }

        return CodexSettingsGuard.ReadRequirements(File.ReadAllText(path));
    }

    public void Apply()
    {
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var updated = CodexSettingsGuard.ApplyRequirements(existing);
        if (existing == updated)
        {
            return;
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        AtomicFile.Write(path, updated);
    }

    public void Remove()
    {
        if (!File.Exists(path))
        {
            return;
        }

        var existing = File.ReadAllText(path);
        var updated = CodexSettingsGuard.RemoveRequirements(existing);
        if (updated is null)
        {
            File.Delete(path);
            return;
        }

        if (existing != updated)
        {
            AtomicFile.Write(path, updated);
        }
    }
}
