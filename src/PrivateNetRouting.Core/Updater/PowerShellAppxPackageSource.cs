using System.Text.Json;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Updater;

/// <summary>Installed MSIX package (information from Get-AppxPackage).</summary>
public sealed record InstalledPackage(
    string Name,
    string Version,
    string Publisher,
    string InstallLocation,
    string PackageFamilyName);

/// <summary>Information about the installed package and installation (requires no admin rights).</summary>
public interface IAppxPackageSource
{
    Task<InstalledPackage?> GetInstalledAsync(string packageName, CancellationToken ct);

    /// <summary>
    /// Installs the package; <paramref name="forceApplicationShutdown"/> lets the installer close a
    /// running copy of the application. Without it a running copy keeps its files in use and the
    /// installation fails rather than closing it.
    /// </summary>
    Task AddPackageAsync(string packageFile, bool forceApplicationShutdown, CancellationToken ct);
}

/// <summary>
/// Get-AppxPackage (version/Publisher of the installed package; with several, the highest is taken)
/// and Add-AppxPackage (with -ForceApplicationShutdown unless the running application must be kept).
/// </summary>
public sealed class PowerShellAppxPackageSource(IPowerShellExecutor powershell, FileLog log) : IAppxPackageSource
{
    public async Task<InstalledPackage?> GetInstalledAsync(string packageName, CancellationToken ct)
    {
        var script =
            "Get-AppxPackage -Name " + ShellQuoting.PowerShellSingleQuote(packageName) + " | " +
            // [version] and not the bare property: a string sort puts 2.9.0.0 above 2.26454.2.0
            "Sort-Object { if ($_.Version) { [version]$_.Version } else { [version]'0.0.0.0' } } -Descending | " +
            "Select-Object -First 1 -Property Name,Version,Publisher,InstallLocation,PackageFamilyName | " +
            "ConvertTo-Json -Compress";
        var (code, output) = await powershell.RunScriptAsync(script, ct);
        if (code != 0)
        {
            throw new IOException($"Get-AppxPackage failed (exit {code}): {output}");
        }

        return ParsePackageJson(output);
    }

    public async Task AddPackageAsync(string packageFile, bool forceApplicationShutdown, CancellationToken ct)
    {
        var (code, output) = await powershell.RunScriptAsync(AddPackageScript(packageFile, forceApplicationShutdown), ct);
        if (code != 0)
        {
            var kept = forceApplicationShutdown
                ? ""
                : "The running application was kept (--keep-running): if its files are in use, close it or run without --keep-running.\n";
            throw new IOException(
                $"Add-AppxPackage failed (exit {code}): {output}\n" +
                kept +
                $"If it complains about rights, run from an admin console:\n" +
                $"  Add-AppxPackage -Path \"{packageFile}\"{(forceApplicationShutdown ? " -ForceApplicationShutdown" : "")}");
        }

        log.Info($"updater: Add-AppxPackage ok: {packageFile}");
    }

    internal static string AddPackageScript(string packageFile, bool forceApplicationShutdown) =>
        "Add-AppxPackage -Path " + ShellQuoting.PowerShellSingleQuote(packageFile)
        + (forceApplicationShutdown ? " -ForceApplicationShutdown" : "");

    /// <summary>JSON of a single package from ConvertTo-Json; empty output — no package.</summary>
    internal static InstalledPackage? ParsePackageJson(string json)
    {
        var trimmed = json.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        using var document = JsonDocument.Parse(trimmed);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new InstalledPackage(
            GetString("Name"),
            GetString("Version"),
            GetString("Publisher"),
            GetString("InstallLocation"),
            GetString("PackageFamilyName"));

        string GetString(string property) =>
            document.RootElement.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
    }
}
