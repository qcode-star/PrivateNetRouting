using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json.Serialization;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.Net.Socks;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Configuration;

/// <summary>
/// One validation pass over a loaded user config, with a per-key message for everything that would
/// otherwise crash the composition much later (a host name where an IP address is parsed, a port
/// out of range, a section or list written as null) or loop and spin (a zero chunk size, a zero
/// poll interval). The endpoints are checked only for the chain mode that uses them, so an unused
/// section of the template (the empty HTTP upstream of a socks5 setup) never blocks the start.
/// </summary>
public static class AppConfigValidator
{
    /// <summary>The problems found, each naming its config key; empty — the config is usable.</summary>
    public static IReadOnlyList<string> Validate(AppConfig config, IReadOnlyDictionary<string, string>? environment = null)
    {
        var errors = new List<string>();
        CheckNulls(config, "", errors);
        CheckProfileName(config, errors);
        if (errors.Count > 0)
        {
            // everything below dereferences sections: a null one has to be fixed first
            return errors;
        }

        CheckEndpoints(config, errors);
        CheckTailscaleCommandLine(config, errors, environment);
        CheckTimings(config, errors);
        CheckGuard(config, errors);
        CheckWsl(config, errors);
        return errors;
    }

    /// <summary>Throws <see cref="InvalidDataException"/> listing every problem; no-op for a valid config.</summary>
    public static void ThrowIfInvalid(AppConfig config, string source, IReadOnlyDictionary<string, string>? environment = null)
    {
        var errors = Validate(config, environment);
        if (errors.Count > 0)
        {
            throw new InvalidDataException($"config {source} is invalid:{Environment.NewLine}  - {string.Join($"{Environment.NewLine}  - ", errors)}");
        }
    }

    /// <summary>
    /// Every section, string and list the code dereferences must exist ("ui": null is a crash
    /// waiting to happen; "powerShellPath": null or a null list element fails much later). Lists
    /// are walked by their element type: a null element or a nested config object with nulls is
    /// reported by its own key.
    /// </summary>
    private static void CheckNulls(object node, string path, List<string> errors)
    {
        foreach (var property in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0
                || property.SetMethod is null
                || property.GetCustomAttribute<JsonIgnoreAttribute>() is not null)
            {
                continue;
            }

            var key = path.Length == 0 ? CamelCase(property.Name) : $"{path}.{CamelCase(property.Name)}";
            var value = property.GetValue(node);
            var type = property.PropertyType;
            if (type == typeof(string))
            {
                if (value is null)
                {
                    errors.Add($"{key}: must not be null");
                }

                continue;
            }

            if (type.IsValueType)
            {
                continue;
            }

            if (value is null)
            {
                errors.Add($"{key}: must not be null");
            }
            else if (value is IEnumerable enumerable)
            {
                var elementType = ElementType(type);
                var index = 0;
                foreach (var item in enumerable)
                {
                    var itemKey = $"{key}[{index}]";
                    if (item is null)
                    {
                        errors.Add($"{itemKey}: must not be null");
                    }
                    else if (elementType != typeof(string) && elementType.Namespace == typeof(AppConfig).Namespace)
                    {
                        CheckNulls(item, itemKey, errors);
                    }

                    index++;
                }
            }
            else if (type.Namespace == typeof(AppConfig).Namespace)
            {
                CheckNulls(value, key, errors);
            }
        }
    }

    private static Type ElementType(Type type)
    {
        if (type.IsArray)
        {
            return type.GetElementType() ?? typeof(object);
        }

        foreach (var candidate in type.GetInterfaces().Append(type))
        {
            if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                return candidate.GetGenericArguments()[0];
            }
        }

        return typeof(object);
    }

    private static void CheckEndpoints(AppConfig config, List<string> errors)
    {
        // read by the local proxy and by every client pointed at it — only where the local proxy runs:
        // in the skipped shapes (the http mode, socks5 + forwardProxy.enabled=false) the clients
        // point at the upstream and the value is never read
        if (!AppProxyEndpoint.IsSkipped(config))
        {
            Listener("forwardProxy.listen", config.ForwardProxy.Listen, errors);
        }

        switch (config.Chain.EffectiveMode)
        {
            case ChainMode.Socks5:
                Endpoint("chain.socks5.upstream", config.Chain.Socks5.Upstream, errors);
                CheckSocks5Credentials(config.Chain.Socks5, errors);
                break;
            case ChainMode.Http:
                Endpoint("chain.http.upstream", config.Chain.Http.Upstream, errors);
                break;
            default:
                Listener("chain.tailscale.socksListen", config.Chain.Tailscale.SocksListen, errors);
                Listener("chain.tailscale.httpListen", config.Chain.Tailscale.HttpListen, errors);
                break;
        }

        Port("forwardProxy.healthCheckPort", config.ForwardProxy.HealthCheckPort, errors);
    }

    /// <summary>SOCKS5 credentials are an RFC 1929 pair: both empty or both present, each 1..255 UTF-8 bytes.</summary>
    private static void CheckSocks5Credentials(ChainSocks5Config socks5, List<string> errors)
    {
        var hasUser = socks5.User.Length > 0;
        var hasPassword = socks5.Password.Length > 0;
        if (hasUser != hasPassword)
        {
            errors.Add("chain.socks5: user and password must be set together");
            return;
        }

        if (hasUser && (System.Text.Encoding.UTF8.GetByteCount(socks5.User) > 255
                        || System.Text.Encoding.UTF8.GetByteCount(socks5.Password) > 255))
        {
            errors.Add("chain.socks5: user and password must be 1..255 UTF-8 bytes");
        }
    }

    /// <summary>
    /// The daemon and keeper are started through a cmd.exe line built from the config; cmd parses
    /// quotes and metacharacters itself, so these values must be inert before they can reach it.
    /// The section is read only in the tailscale mode — the external modes may leave it blank (A-09).
    /// </summary>
    private static void CheckTailscaleCommandLine(AppConfig config, List<string> errors, IReadOnlyDictionary<string, string>? environment)
    {
        if (config.Chain.EffectiveMode != ChainMode.Tailscale)
        {
            return;
        }

        var tailscale = config.Chain.Tailscale;
        if (!CommandLineSafety.IsValidPipePath(tailscale.Socket))
        {
            errors.Add($"chain.tailscale.socket: '{tailscale.Socket}' is not a local named-pipe path (expected \\\\.\\pipe\\<name>)");
        }

        AbsolutePath("chain.tailscale.stateDir", tailscale.StateDir, errors, environment);
        AbsolutePath("chain.tailscale.tailscaledPath", tailscale.TailscaledPath, errors, environment);
        AbsolutePath("chain.tailscale.cliPath", tailscale.CliPath, errors, environment);
    }

    private static void AbsolutePath(string key, string value, List<string> errors, IReadOnlyDictionary<string, string>? environment)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{key}: is empty");
            return;
        }

        // %VAR% is a legitimate spelling of a user path; what matters is the value cmd sees later.
        // The same variable map the loader expands with is used here, so validation and expansion
        // cannot disagree.
        string expanded;
        try
        {
            expanded = ConfigEnvironment.Expand(value, environment);
        }
        catch (InvalidOperationException ex)
        {
            errors.Add($"{key}: {ex.Message}");
            return;
        }

        if (!CommandLineSafety.IsInert(expanded))
        {
            errors.Add($"{key}: '{value}' contains a cmd.exe metacharacter (one of \" & | < > ^ %) or a line break");
            return;
        }

        if (!Path.IsPathFullyQualified(expanded))
        {
            errors.Add($"{key}: '{value}' is not an absolute path");
        }
    }

    /// <summary>Upper bound of the wait/interval timings (a day; larger values overflow timers).</summary>
    private const int MaxWaitSeconds = 86_400;

    /// <summary>
    /// Upper bound of the periods that may legitimately exceed a day (24 days): beyond roughly 49
    /// days the timer APIs throw, and the failure would surface far from the config.
    /// </summary>
    private const int MaxTimerSeconds = 2_073_600;

    private const int MaxJournalEvents = 100_000;

    private static void CheckTimings(AppConfig config, List<string> errors)
    {
        BoundedPositive("restartGraceSeconds", config.RestartGraceSeconds, MaxTimerSeconds, errors);
        // their consumers raise zero and negative values to 1 themselves: only the top is checked
        NotAbove("claude.update.feedTimeoutSeconds", config.Claude.Update.FeedTimeoutSeconds, MaxTimerSeconds, errors);
        NotAbove("codex.update.updateTimeoutSeconds", config.Codex.Update.UpdateTimeoutSeconds, MaxTimerSeconds, errors);
        NotAbove("codex.wsl.timeoutSeconds", config.Codex.Wsl.TimeoutSeconds, MaxTimerSeconds, errors);
        NotAbove("browser.probeTimeoutSeconds", config.Browser.ProbeTimeoutSeconds, MaxTimerSeconds, errors);
        NotNegative("closeWaitSeconds", config.CloseWaitSeconds, errors);
        NotNegative("killSettleSeconds", config.KillSettleSeconds, errors);
        BoundedPositive("watchdog.checkSeconds", config.Watchdog.CheckSeconds, MaxTimerSeconds, errors);
        Positive("claude.update.chunkBytes", config.Claude.Update.ChunkBytes, errors);
        Positive("claude.update.parallelChunks", config.Claude.Update.ParallelChunks, errors);
        NotNegative("claude.update.chunkRetries", config.Claude.Update.ChunkRetries, errors);
        BoundedPositive("claude.update.chunkTimeoutSeconds", config.Claude.Update.ChunkTimeoutSeconds, MaxTimerSeconds, errors);
        BoundedPositive("claude.update.headTimeoutSeconds", config.Claude.Update.HeadTimeoutSeconds, MaxTimerSeconds, errors);
        BoundedPositive("chain.healthWaitSeconds", config.Chain.HealthWaitSeconds, MaxTimerSeconds, errors);
        BoundedPositive("forwardProxy.socksTimeoutSeconds", config.ForwardProxy.SocksTimeoutSeconds, MaxTimerSeconds, errors);
        BoundedPositive("forwardProxy.headerTimeoutSeconds", config.ForwardProxy.HeaderTimeoutSeconds, MaxTimerSeconds, errors);
        BoundedPositive("forwardProxy.dohTimeoutSeconds", config.ForwardProxy.DohTimeoutSeconds, MaxWaitSeconds, errors);
        BoundedPositive("forwardProxy.dohRefreshSeconds", config.ForwardProxy.DohRefreshSeconds, MaxTimerSeconds, errors);
        BoundedPositive("forwardProxy.dohProbeTimeoutSeconds", config.ForwardProxy.DohProbeTimeoutSeconds, MaxTimerSeconds, errors);
        BoundedPositive("forwardProxy.dohDeadCooldownSeconds", config.ForwardProxy.DohDeadCooldownSeconds, MaxTimerSeconds, errors);
        Positive("forwardProxy.cacheTtlMinSeconds", config.ForwardProxy.CacheTtlMinSeconds, errors);
        if (config.ForwardProxy.CacheTtlMaxSeconds < config.ForwardProxy.CacheTtlMinSeconds)
        {
            errors.Add(
                $"forwardProxy.cacheTtlMaxSeconds: {config.ForwardProxy.CacheTtlMaxSeconds} is below forwardProxy.cacheTtlMinSeconds ({config.ForwardProxy.CacheTtlMinSeconds})");
        }
        BoundedPositive("forwardProxy.workerStartWaitSeconds", config.ForwardProxy.WorkerStartWaitSeconds, MaxWaitSeconds, errors);
        BoundedPositive("forwardProxy.workerStopWaitSeconds", config.ForwardProxy.WorkerStopWaitSeconds, MaxWaitSeconds, errors);
        BoundedPositive("forwardProxy.handoverLockWaitSeconds", config.ForwardProxy.HandoverLockWaitSeconds, MaxWaitSeconds, errors);
        BoundedPositive("forwardProxy.activityTouchIntervalSeconds", config.ForwardProxy.ActivityTouchIntervalSeconds, MaxWaitSeconds, errors);
        BoundedPositive("watchdog.workerStartWaitSeconds", config.Watchdog.WorkerStartWaitSeconds, MaxWaitSeconds, errors);
        BoundedPositive("watchdog.workerStopWaitSeconds", config.Watchdog.WorkerStopWaitSeconds, MaxWaitSeconds, errors);
        BoundedPositive("claude.update.retryDelaySeconds", config.Claude.Update.RetryDelaySeconds, MaxWaitSeconds, errors);
        BoundedPositive("claude.update.journalMaxEvents", config.Claude.Update.JournalMaxEvents, MaxJournalEvents, errors);
        if (config.Chain.EffectiveMode == ChainMode.Tailscale)
        {
            // the tailscale section is read only in its mode: an external-mode config may leave it blank
            var tailscale = config.Chain.Tailscale;
            BoundedPositive("chain.tailscale.daemonWaitSeconds", tailscale.DaemonWaitSeconds, MaxWaitSeconds, errors);
            BoundedPositive("chain.tailscale.keeperCheckSeconds", tailscale.KeeperCheckSeconds, MaxWaitSeconds, errors);
            BoundedPositive("chain.tailscale.upTimeoutSeconds", tailscale.UpTimeoutSeconds, MaxWaitSeconds, errors);
            BoundedPositive("chain.tailscale.loginWaitSeconds", tailscale.LoginWaitSeconds, MaxWaitSeconds, errors);
            BoundedPositive("chain.tailscale.cliTimeoutSeconds", tailscale.CliTimeoutSeconds, MaxWaitSeconds, errors);
            BoundedPositive("chain.tailscale.uacWaitSeconds", tailscale.UacWaitSeconds, MaxWaitSeconds, errors);
        }

        Positive("logging.maxBytes", config.Logging.MaxBytes, errors);
        Positive("logging.keep", config.Logging.Keep, errors);
    }

    private static void NotAbove(string key, long value, long max, List<string> errors)
    {
        if (value > max)
        {
            errors.Add($"{key}: {value} must not exceed {max}");
        }
    }

    private static void BoundedPositive(string key, long value, long max, List<string> errors)
    {
        if (value < 1)
        {
            errors.Add($"{key}: {value} must be at least 1");
        }
        else if (value > max)
        {
            errors.Add($"{key}: {value} must not exceed {max}");
        }
    }

    /// <summary>
    /// An endpoint this application listens on. The proxies take no credentials, so the
    /// unspecified address (every interface) would hand them to the whole network.
    /// </summary>
    private static void Listener(string key, string value, List<string> errors)
    {
        var before = errors.Count;
        Endpoint(key, value, errors);
        if (errors.Count > before)
        {
            return;
        }

        var address = Socks5Client.ParseEndPoint(value).Address;
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            errors.Add($"{key}: '{value}' listens on every interface and would open the proxy to the network; use 127.0.0.1 or [::1]");
        }
    }

    private static void Endpoint(string key, string value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{key}: is empty (expected 'IP:port')");
            return;
        }

        try
        {
            var endpoint = Socks5Client.ParseEndPoint(value);
            if (endpoint.Port is < 1 or > 65535)
            {
                errors.Add($"{key}: port {endpoint.Port} is out of range 1-65535");
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            errors.Add($"{key}: '{value}' has a port out of range 1-65535");
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            errors.Add($"{key}: '{value}' is not an 'IP:port' (host names are not resolved here): {ex.Message}");
        }
    }

    private static void Port(string key, int value, List<string> errors)
    {
        if (value is < 1 or > 65535)
        {
            errors.Add($"{key}: {value} is out of range 1-65535");
        }
    }

    private static void Positive(string key, long value, List<string> errors)
    {
        if (value < 1)
        {
            errors.Add($"{key}: {value} must be at least 1");
        }
    }

    private static void NotNegative(string key, long value, List<string> errors)
    {
        if (value < 0)
        {
            errors.Add($"{key}: {value} must not be negative");
        }
    }

    /// <summary>
    /// The ban lists, markers and comments reach hosts/NRPT/firewall as data: a name with
    /// whitespace/control characters or a malformed subnet would either inject lines into hosts or
    /// fail after the layers were already applied.
    /// </summary>
    private static void CheckGuard(AppConfig config, List<string> errors)
    {
        CheckHostList("claude.banHosts", config.Claude.BanHosts, errors);
        CheckHostList("codex.banHosts", config.Codex.BanHosts, errors);
        CheckHostList("claude.banTrees", config.Claude.BanTrees, errors);
        CheckHostList("codex.banTrees", config.Codex.BanTrees, errors);
        CheckHostList("guard.banProbes", config.Guard.BanProbes, errors);
        CheckSubnetList("claude.firewallSubnets", config.Claude.FirewallSubnets, errors);
        CheckSubnetList("codex.firewallSubnets", config.Codex.FirewallSubnets, errors);
        CheckSingleLine("guard.hostsBeginMarker", config.Guard.HostsBeginMarker, requireNonEmpty: true, errors);
        CheckSingleLine("guard.hostsEndMarker", config.Guard.HostsEndMarker, requireNonEmpty: true, errors);
        CheckSingleLine("guard.hostsComment", config.Guard.HostsComment, requireNonEmpty: false, errors);
        CheckSingleLine("guard.nrptRuleName", config.Guard.NrptRuleName, requireNonEmpty: true, errors);
        CheckSingleLine("guard.nrptComment", config.Guard.NrptComment, requireNonEmpty: false, errors);
        CheckSingleLine("guard.firewallGroup", config.Guard.FirewallGroup, requireNonEmpty: true, errors);
        if (config.Guard.FirewallGroup.Length > 0
            && (config.Guard.FirewallGroup[0] == '@' || config.Guard.FirewallGroup.IndexOfAny(['*', '?', '[', ']']) >= 0))
        {
            errors.Add("guard.firewallGroup: must not start with '@' or contain firewall wildcards (*, ?, [, ])");
        }
    }

    private static void CheckHostList(string key, IReadOnlyList<string> values, List<string> errors)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (!IsValidHostName(value))
            {
                errors.Add($"{key}[{i}]: '{value}' is not a valid host name");
            }
        }
    }

    private static bool IsValidHostName(string value)
    {
        if (value.Length is 0 or > 253 || value.StartsWith('.') || value.EndsWith('.'))
        {
            return false;
        }

        foreach (var label in value.Split('.'))
        {
            if (label.Length is < 1 or > 63)
            {
                return false;
            }

            foreach (var ch in label)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void CheckSubnetList(string key, IReadOnlyList<string> values, List<string> errors)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (!IsValidSubnet(value))
            {
                errors.Add($"{key}[{i}]: '{value}' is not an IP address or CIDR subnet");
            }
        }
    }

    private static bool IsValidSubnet(string value)
    {
        if (value.Length == 0 || value.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
        {
            return false;
        }

        var slash = value.IndexOf('/');
        var addressPart = slash < 0 ? value : value[..slash];
        if (!IPAddress.TryParse(addressPart, out var address))
        {
            return false;
        }

        if (slash < 0)
        {
            return true;
        }

        var prefix = value[(slash + 1)..];
        var max = address.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        if (int.TryParse(prefix, NumberStyles.None, CultureInfo.InvariantCulture, out var bits))
        {
            return bits is >= 0 && bits <= max;
        }

        return IPAddress.TryParse(prefix, out var mask)
            && mask.AddressFamily == address.AddressFamily
            && IsContiguousMask(mask);
    }

    private static bool IsContiguousMask(IPAddress mask)
    {
        var seenZero = false;
        foreach (var b in mask.GetAddressBytes())
        {
            for (var i = 7; i >= 0; i--)
            {
                var set = (b >> i & 1) == 1;
                if (set && seenZero)
                {
                    return false;
                }

                if (!set)
                {
                    seenZero = true;
                }
            }
        }

        return true;
    }

    private static void CheckSingleLine(string key, string value, bool requireNonEmpty, List<string> errors)
    {
        if (value.Any(char.IsControl))
        {
            errors.Add($"{key}: must not contain line breaks or control characters");
        }
        else if (requireNonEmpty && string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"{key}: is empty");
        }
    }

    /// <summary>
    /// The WSL paths and names are written into root scripts / `wsl.exe -d … -u …`: a path
    /// outside the maintained locations, a `..` segment, a shell metacharacter or a distro name
    /// that looks like an option would let the config steer a root write elsewhere.
    /// </summary>
    private static void CheckWsl(AppConfig config, List<string> errors)
    {
        var wsl = config.Wsl;
        if (wsl.SyncClaude)
        {
            var script = wsl.StartupScriptPath;
            if (!WslConfigGuard.IsDedicatedStartupScriptPath(script))
            {
                errors.Add(
                    $"wsl.startupScriptPath: '{script}' must live in a dedicated directory named 'startup' (e.g. /etc/wsl.d/startup/10-claude-proxy.sh)");
            }
            else if (!IsSafeDistroPath(script))
            {
                errors.Add($"wsl.startupScriptPath: '{script}' contains a forbidden path segment or shell metacharacter");
            }
        }

        var envPath = wsl.ProxyEnvPath;
        if (wsl.SyncCodex && !string.IsNullOrWhiteSpace(envPath)
            && (!envPath.StartsWith("/etc/profile.d/", StringComparison.Ordinal) || envPath.Length == "/etc/profile.d/".Length
                || !IsSafeDistroPath(envPath)))
        {
            errors.Add($"wsl.proxyEnvPath: '{envPath}' must be a file under /etc/profile.d/ without '..' or shell metacharacters");
        }

        for (var i = 0; i < wsl.Distros.Count; i++)
        {
            var distro = wsl.Distros[i];
            if (!IsSafeIdentifier(distro.Name, allowLeadingDigit: true))
            {
                errors.Add($"wsl.distros[{i}].name: '{distro.Name}' is not a valid distro name");
            }

            if (!IsSafeIdentifier(distro.User, allowLeadingDigit: false))
            {
                errors.Add($"wsl.distros[{i}].user: '{distro.User}' is not a valid user name");
            }
        }
    }

    private static bool IsSafeDistroPath(string value)
    {
        if (!value.StartsWith('/') || value.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (char.IsControl(ch) || ch is '"' or '\'' or '\\' or '`' or '$' or ';' or '&' or '|' or '<' or '>' or '(' or ')')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeIdentifier(string value, bool allowLeadingDigit)
    {
        if (value.Length is 0 or > 128)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            var valid = char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-';
            if (!valid || (i == 0 && (ch == '-' || (!allowLeadingDigit && char.IsAsciiDigit(ch)))))
            {
                return false;
            }
        }

        return true;
    }

    private const int MaxProfileNameLength = 64;

    private static void CheckProfileName(AppConfig config, List<string> errors)
    {
        if (config.Profile?.Name is { Length: > MaxProfileNameLength } name)
        {
            errors.Add($"profile.name: {name.Length} characters is too long (max {MaxProfileNameLength})");
        }
    }

    private static string CamelCase(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}
