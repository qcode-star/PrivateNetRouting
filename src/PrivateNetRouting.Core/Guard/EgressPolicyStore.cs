using Microsoft.Win32;

namespace PrivateNetRouting.Core.Guard;

public sealed record EgressPolicyValues(bool KeyExists, string? EgressProxyUrl, int? DisableWslSessions, int? DisableAutoUpdates);

/// <summary>
/// Managed policy of Claude Desktop: HKLM\SOFTWARE\Policies\Claude —
/// egressProxyUrl (proxied no matter how the app is started), disableWslSessions=0 (the presence
/// of any value under Policies puts Claude into managed mode, where WSL sessions are disabled by
/// default; an explicit 0 at the machine level brings them back) and disableAutoUpdates=1 (the
/// built-in updater stops asking for updates at all: its update downloads are among the requests
/// the pinned proxy does not carry, so it would go straight to hosts under the direct-access
/// ban — Claude is updated through the chain by the application's updater instead; the engines
/// Claude Desktop downloads for its Code sessions are a separate mechanism, not touched by the
/// key). All three names are the vendor's own policy keys.
/// The SOFTWARE\Policies branch is protected: writing is administrator-only (elevated helper),
/// reading is available to everyone.
/// </summary>
public interface IEgressPolicyStore
{
    EgressPolicyValues Read();

    /// <summary>Requires administrator rights.</summary>
    void Apply(string proxyUrl);

    /// <summary>Requires administrator rights: removes egressProxyUrl and disableAutoUpdates, and
    /// disableWslSessions unless a foreign value keeps the key in managed mode; deletes the whole
    /// key if it holds no value and no subkey.</summary>
    void Remove();
}

public sealed class RegistryEgressPolicyStore : IEgressPolicyStore
{
    private const string KeyPath = @"SOFTWARE\Policies\Claude";
    private const string UrlValue = "egressProxyUrl";
    private const string WslValue = "disableWslSessions";
    private const string UpdatesValue = "disableAutoUpdates";

    public EgressPolicyValues Read()
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
        if (key is null)
        {
            return new EgressPolicyValues(false, null, null, null);
        }

        var url = key.GetValue(UrlValue) as string;
        var wsl = key.GetValue(WslValue) as int?;
        var updates = key.GetValue(UpdatesValue) as int?;
        return new EgressPolicyValues(true, url, wsl, updates);
    }

    public void Apply(string proxyUrl)
    {
        using var key = Registry.LocalMachine.CreateSubKey(KeyPath, writable: true);
        key.SetValue(UrlValue, proxyUrl, RegistryValueKind.String);
        key.SetValue(WslValue, 0, RegistryValueKind.DWord);
        key.SetValue(UpdatesValue, 1, RegistryValueKind.DWord);
    }

    public void Remove()
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true);
        if (key is null)
        {
            return;
        }

        key.DeleteValue(UrlValue, throwOnMissingValue: false);
        key.DeleteValue(UpdatesValue, throwOnMissingValue: false);

        // disableWslSessions=0 only compensates for managed mode, which any value under the key
        // keeps on: with a foreign value remaining it must stay, or WSL sessions would be
        // disabled by default for a policy that is not ours.
        var foreign = key.GetValueNames()
            .Any(name => !string.Equals(name, WslValue, StringComparison.OrdinalIgnoreCase));
        if (!foreign)
        {
            key.DeleteValue(WslValue, throwOnMissingValue: false);
        }

        // subkeys are foreign content as well (and DeleteSubKey refuses a key that has them)
        if (key.ValueCount == 0 && key.SubKeyCount == 0)
        {
            key.Close();
            Registry.LocalMachine.DeleteSubKey(KeyPath, throwOnMissingSubKey: false);
        }
    }
}
