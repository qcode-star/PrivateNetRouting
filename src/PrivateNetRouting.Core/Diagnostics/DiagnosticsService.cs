using System.Net;
using System.Net.Sockets;
using PrivateNetRouting.Core.Net;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.Net.Proxy;
using PrivateNetRouting.Core.Net.Socks;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.Core.Diagnostics;

/// <summary>Summary line highlight: green — fine, amber — attention, red — problem.</summary>
public enum DiagMark
{
    Neutral,
    Good,
    Warn,
    Bad,
}

/// <summary>Summary line: technical name (English) and the ready-made value.</summary>
public sealed record DiagLine(string Name, string Value, DiagMark Mark = DiagMark.Neutral);

/// <summary>Summary section; Key is a stable identifier (chain/proxy/health/guards/watchdog), the GUI localizes the header by it.</summary>
public sealed record DiagSection(string Key, IReadOnlyList<DiagLine> Lines);

/// <summary>
/// State summary. ChainStopped is the edge case where no listener of the chain exists at all —
/// the daemon's in the tailscale mode, the proxy's in the socks5 mode (in the skipped shape the
/// egress check stands in for the listeners) — and the proxy is not running either; that is
/// normal while Claude is not needed (a short message instead of the full picture).
/// </summary>
public sealed record DiagnosticsSummary(bool ChainStopped, IReadOnlyList<DiagSection> Sections);

/// <summary>
/// Diagnostics, read-only: chain processes and listener
/// owners (PID via the TCP table, like Get-NetTCPConnection), WSL bind of the proxy, counters,
/// activity marker age, detailed CONNECT roundtrip (time and first response line),
/// the core of the guards (policy + ban) and watchdog liveness. It starts and stops nothing.
/// </summary>
public sealed class DiagnosticsService(
    AppConfig config,
    IChainSupervisor chain,
    IProxyStatistics proxy,
    ITcpConnectionTable tcpTable,
    IProcessFinder processes,
    Func<CancellationToken, Task<HealthProbeResult>> healthProbe,
    Func<CancellationToken, Task<(LocalBanStatus Ban, EgressPolicyStatus Policy)>> guardCore,
    LogStore logs,
    TimeProvider? time = null,
    Func<IPAddress?>? wslGateway = null,
    ProfileContext? profile = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<IPAddress?> _wslGateway = wslGateway ?? WslGateway.FindIpv4;

    /// <summary>The profile whose stopper the watchdog section reports (one profile owns one stopper).</summary>
    private readonly string _profile = (profile ?? ProfileContext.Default).Name;

    /// <summary>
    /// The whole summary runs under one deadline: the state poll and the detailed probe are two live
    /// CONNECT roundtrips (each up to 15 s), and the callers (the GUI window, `pnr status`) pass no
    /// timeout of their own.
    /// </summary>
    private static readonly TimeSpan SummaryTimeout = TimeSpan.FromSeconds(45);

    public async Task<DiagnosticsSummary> GetSummaryAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SummaryTimeout);
        try
        {
            return await GetSummaryCoreAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"the diagnostics did not finish within {SummaryTimeout.TotalSeconds:0} s");
        }
    }

    private async Task<DiagnosticsSummary> GetSummaryCoreAsync(CancellationToken ct)
    {
        var chainConfig = config.Chain;
        // the external-upstream modes (socks5, http): the daemon ports mean nothing there — and
        // the config may legally leave the whole tailscale section blank, so the endpoints are
        // parsed only in the tailscale mode (a blank value would throw here otherwise)
        var external = chainConfig.EffectiveMode is ChainMode.Socks5 or ChainMode.Http;
        var skipProxy = AppProxyEndpoint.IsSkipped(config);
        var (daemonHttpPort, daemonHttpError) = external
            ? (0, (string?)null)
            : ParsePort(chainConfig.Tailscale.HttpListen, "daemon http");
        var (daemonSocksPort, daemonSocksError) = external
            ? (0, (string?)null)
            : ParsePort(chainConfig.Tailscale.SocksListen, "daemon socks");
        var (proxyPort, proxyPortError) = ParsePort(config.ForwardProxy.Listen, "forward proxy");

        ChainState? state = null;
        string? stateError = null;
        try
        {
            state = await chain.GetStateAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            stateError = ex.Message;
        }

        // in the skipped shape the forward-proxy port belongs to nobody of ours — it is not consulted;
        // the chain is "stopped" when the egress does not answer (there is nothing else to look at)
        IReadOnlyList<TcpListenerEntry> QueryListeners(
            int? port, out string? error, AddressFamily family = AddressFamily.InterNetwork)
        {
            error = null;
            if (port is null)
            {
                return [];
            }

            try
            {
                return tcpTable.GetListeners(port.Value, family);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return [];
            }
        }

        var proxyListeners = QueryListeners(
            skipProxy || proxyPortError is not null ? null : proxyPort,
            out var proxyListenersError,
            // the proxy may listen on [::1]; a bad address is reported by the port parsing above
            IPEndPoint.TryParse(config.ForwardProxy.Listen, out var proxyListen)
                ? proxyListen.AddressFamily
                : AddressFamily.InterNetwork);
        // in the external-upstream modes the daemon ports are foreign — they say nothing about our chain
        var daemonListeners = QueryListeners(
            external || daemonHttpError is not null ? null : daemonHttpPort, out var daemonListenersError);

        var chainStopped = stateError is null
            && (skipProxy
                ? state!.UpstreamReachable != true
                : proxyPortError is null
                    && daemonHttpError is null
                    && proxyListenersError is null
                    && daemonListenersError is null
                    && daemonListeners.Count == 0
                    && proxyListeners.Count == 0
                    && !proxy.IsRunning);
        if (chainStopped)
        {
            return new DiagnosticsSummary(ChainStopped: true, Sections: []);
        }

        var daemonSocksListeners = QueryListeners(
            external || daemonSocksError is not null ? null : daemonSocksPort, out var daemonSocksListenersError);

        (LocalBanStatus Ban, EgressPolicyStatus Policy)? guard = null;
        string? guardError = null;
        try
        {
            guard = await guardCore(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            guardError = ex.Message;
        }

        var healthProbeWanted = skipProxy
            ? state?.UpstreamReachable == true
            : proxy.IsRunning || proxyListeners.Count > 0;
        var sections = new List<DiagSection>
        {
            Isolate("chain", () =>
            {
                if (stateError is not null)
                {
                    throw new InvalidOperationException(stateError);
                }

                if (daemonHttpError is not null)
                {
                    throw new InvalidOperationException(daemonHttpError);
                }

                if (daemonListenersError is not null)
                {
                    throw new InvalidOperationException(daemonListenersError);
                }

                if (daemonSocksListenersError is not null)
                {
                    throw new InvalidOperationException(daemonSocksListenersError);
                }

                return external ? EgressSection(state!) : ChainSection(state!, daemonListeners, daemonSocksListeners);
            }, ct),
            Isolate("proxy", () =>
            {
                if (proxyListenersError is not null)
                {
                    throw new InvalidOperationException(proxyListenersError);
                }

                if (!skipProxy && proxyPortError is not null)
                {
                    throw new InvalidOperationException(proxyPortError);
                }

                return ProxySection(proxy, proxyListeners, proxyPort, skipProxy);
            }, ct),
            await IsolateAsync("health", () => HealthSectionAsync(healthProbeWanted, ct), ct),
            Isolate("guards", () =>
            {
                if (guardError is not null)
                {
                    throw new InvalidOperationException(guardError);
                }

                var status = guard!.Value;
                return GuardsSection(status.Ban, status.Policy);
            }, ct),
            Isolate("watchdog", WatchdogSection, ct),
            Isolate("logs", LogsSection, ct),
        };
        return new DiagnosticsSummary(ChainStopped: false, Sections: sections);
    }

    /// <summary>A section never fails the snapshot: any non-cancellation error becomes a line with the reason.</summary>
    private static DiagSection Isolate(string key, Func<DiagSection> build, CancellationToken ct)
    {
        try
        {
            return build();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ErrorSection(key, ex.Message);
        }
    }

    private static async Task<DiagSection> IsolateAsync(string key, Func<Task<DiagSection>> build, CancellationToken ct)
    {
        try
        {
            return await build();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ErrorSection(key, ex.Message);
        }
    }

    private static DiagSection ErrorSection(string key, string message) =>
        new(key, [new DiagLine("error", message, DiagMark.Warn)]);

    private static (int Port, string? Error) ParsePort(string listen, string label)
    {
        try
        {
            return (Socks5Client.ParseEndPoint(listen).Port, null);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return (0, $"{label} endpoint is invalid: {ex.Message}");
        }
    }

    /// <summary>The WSL bind of the proxy; a bind that is not the current gateway address is stale
    /// (the WSL network was recreated) — WSL clients cannot reach the proxy through it.</summary>
    private DiagLine WslBindLine(IReadOnlyList<IPAddress> bound)
    {
        if (bound.Count == 0)
        {
            return new DiagLine("WSL bind", "-", DiagMark.Neutral);
        }

        var value = string.Join(", ", bound);
        IPAddress? gateway;
        try
        {
            gateway = _wslGateway();
        }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.NetworkInformationException or InvalidOperationException)
        {
            return new DiagLine("WSL bind", value, DiagMark.Good);
        }

        return gateway is not null && !bound.Contains(gateway)
            ? new DiagLine("WSL bind", $"{value} (stale: the WSL gateway is now {gateway})", DiagMark.Warn)
            : new DiagLine("WSL bind", value, DiagMark.Good);
    }

    /// <summary>External-upstream egress (socks5/http): the configured upstream and whether it answers.</summary>
    private DiagSection EgressSection(ChainState state)
    {
        var display = AppProxyEndpoint.UpstreamDisplay(config);
        var line = state.UpstreamReachable switch
        {
            true => new DiagLine($"egress ({display})", "reachable", DiagMark.Good),
            false => new DiagLine($"egress ({display})", "no route", DiagMark.Bad),
            _ => new DiagLine($"egress ({display})", "not checked", DiagMark.Neutral),
        };
        return new DiagSection("chain", [line]);
    }

    private DiagSection ChainSection(
        ChainState state,
        IReadOnlyList<TcpListenerEntry> daemonHttp,
        IReadOnlyList<TcpListenerEntry> daemonSocks)
    {
        var lines = new List<DiagLine>
        {
            new(
                $"daemon ({Socks5Client.ParseEndPoint(config.Chain.Tailscale.HttpListen).Port} http, {Socks5Client.ParseEndPoint(config.Chain.Tailscale.SocksListen).Port} socks)",
                DescribeOwners(daemonHttp.Concat(daemonSocks)),
                daemonHttp.Count > 0 ? DiagMark.Good : DiagMark.Bad),
            KeeperLine(),
            new(
                "node",
                state.BackendState ?? "no response",
                state.BackendState == "Running" ? DiagMark.Good : DiagMark.Warn),
        };
        return new DiagSection("chain", lines);
    }

    /// <summary>The watch-ipn keeper is identified the same way as in SidecarKeeper: tailscale CLI + our pipe + watch-ipn in the cmdline.</summary>
    private DiagLine KeeperLine()
    {
        var keepers = processes
            .FindByArgument("tailscale.exe", config.Chain.Tailscale.Socket)
            .Where(p => p.CommandLine.Contains("watch-ipn", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return keepers.Count > 0
            ? new DiagLine("keeper watch-ipn", $"pid {string.Join(", ", keepers.Select(k => k.Id))}", DiagMark.Good)
            : new DiagLine("keeper watch-ipn", "not found - the chain may fall (engine teardown)", DiagMark.Warn);
    }

    private DiagSection ProxySection(
        IProxyStatistics proxy,
        IReadOnlyList<TcpListenerEntry> proxyListeners,
        int proxyPort,
        bool skipped)
    {
        if (skipped)
        {
            // the local proxy does not exist in this shape: one honest line instead of the port picture
            return new DiagSection("proxy",
            [
                new DiagLine(
                    "forward proxy",
                    $"skipped — the applications point at {AppProxyEndpoint.Address(config)}",
                    DiagMark.Neutral),
                new DiagLine("listeners", "-"),
                new DiagLine("WSL bind", "-", DiagMark.Neutral),
                new DiagLine("connections", "-"),
                new DiagLine("activity", "not kept (the local proxy is skipped)"),
            ]);
        }

        var self = $"pid {Environment.ProcessId}";
        var proxyLine = proxy.IsRunningInThisProcess
            ? new DiagLine("forward proxy", $"running ({self})", DiagMark.Good)
            : proxyListeners.Count > 0
                ? new DiagLine(
                    "forward proxy",
                    $"port {proxyPort} is held by {DescribeOwners(proxyListeners)} - another process of ours",
                    DiagMark.Neutral)
                : proxy.IsRunning
                    ? new DiagLine("forward proxy", "running in another process", DiagMark.Neutral)
                    : new DiagLine("forward proxy", "stopped", DiagMark.Warn);

        // the WSL bind is the extra listener next to the configured one: a non-loopback
        // forwardProxy.listen (a LAN address) is the main listener itself, never the WSL bind
        var configured = Socks5Client.ParseEndPoint(config.ForwardProxy.Listen).Address;
        var wslBind = config.ForwardProxy.BindWslGateway
            ? proxyListeners
                .Select(l => l.Address)
                .Where(a => !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.Any) && !a.Equals(configured))
                .Distinct()
                .ToList()
            : [];
        var lines = new List<DiagLine>
        {
            proxyLine,
            new(
                "listeners",
                proxy.ListenerEndpoints.Count > 0 ? string.Join(", ", proxy.ListenerEndpoints) : "-"),
            WslBindLine(wslBind),
            new(
                "connections",
                proxy.IsRunning && proxy.CountersAreLocal
                    ? $"active {proxy.ActiveConnections}, total {proxy.TotalConnections}, failed {proxy.FailedConnections}"
                    : proxyListeners.Count > 0
                        ? "n/a (the proxy lives in another process)"
                        : "-"),
            ActivityLine(),
        };
        return new DiagSection("proxy", lines);
    }

    /// <summary>Age of the activity marker (mtime): how recently a proxied request happened.</summary>
    private DiagLine ActivityLine()
    {
        try
        {
            if (!File.Exists(config.ForwardProxy.ActivityMarkerPath))
            {
                return new DiagLine("activity", "no marker yet (no proxied requests)");
            }

            var age = _time.GetUtcNow() - File.GetLastWriteTimeUtc(config.ForwardProxy.ActivityMarkerPath);
            if (age < -ClaudeUsageProbe.FutureMarkerTolerance)
            {
                // the clock stepped back: the marker is not evidence of fresh activity (same rule as
                // the watchdog usage probe)
                return new DiagLine("activity", "marker in the future — ignored", DiagMark.Warn);
            }

            return new DiagLine("activity", $"{Math.Max(0, age.TotalSeconds):0} s ago");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DiagLine("activity", $"marker read failed: {ex.Message}");
        }
    }

    /// <summary>CONNECT roundtrip through the whole chain: time and first response line (the chain health check).</summary>
    private async Task<DiagSection> HealthSectionAsync(bool proxyListening, CancellationToken ct)
    {
        if (!proxyListening)
        {
            return new DiagSection("health", [new DiagLine("CONNECT-roundtrip", "skipped: proxy is not listening")]);
        }

        var probe = await healthProbe(ct);
        var target = $"{config.ForwardProxy.HealthCheckHost}:{config.ForwardProxy.HealthCheckPort}";
        return new DiagSection(
            "health",
            [
                probe.Ok
                    ? new DiagLine($"CONNECT-roundtrip {target}", $"OK in {probe.Milliseconds} ms ({probe.Detail})", DiagMark.Good)
                    : new DiagLine($"CONNECT-roundtrip {target}", $"failed in {probe.Milliseconds} ms: {probe.Detail}", DiagMark.Bad),
            ]);
    }

    private static DiagSection GuardsSection(LocalBanStatus ban, EgressPolicyStatus policy)
    {
        var policyLine = !policy.Managed
            ? new DiagLine("egress policy", policy.Detail ?? "not managed by this profile", DiagMark.Neutral)
            : policy.State switch
            {
                GuardState.On => new DiagLine("egress policy", GuardService.PolicyDetailText(policy), DiagMark.Good),
                GuardState.Off => new DiagLine("egress policy", "not set (Claude may go direct)", DiagMark.Bad),
                GuardState.Partial => new DiagLine("egress policy", GuardService.PolicyDetailText(policy), DiagMark.Warn),
                _ => new DiagLine("egress policy", policy.Detail ?? "unknown", DiagMark.Neutral),
            };

        var banLine = ban.State switch
        {
            GuardState.On => new DiagLine(
                "local ban",
                $"hosts: {ban.HostsEntries} names, NRPT: {ban.NrptNamespaces.Count} namespaces, firewall: {ban.FirewallRules} rules{ban.FirewallNote}",
                ban.FirewallProfilesOff.Count > 0 ? DiagMark.Warn : DiagMark.Good),
            GuardState.Partial => new DiagLine("local ban", $"partial ({ban.Detail ?? $"hosts {ban.HostsEntries}, NRPT {ban.NrptRules}, firewall {ban.FirewallRules}{ban.FirewallNote}"})", DiagMark.Warn),
            GuardState.Off => new DiagLine("local ban", "off - direct access is open", DiagMark.Bad),
            _ => new DiagLine("local ban", ban.Detail ?? "unknown", DiagMark.Neutral),
        };

        return new DiagSection("guards", [policyLine, banLine]);
    }

    /// <summary>
    /// The idle stopper is visible from the outside by its command line — the detached worker
    /// (--watchdog-worker) and the foreground `pnr watchdog` are found by the same search.
    /// </summary>
    private DiagSection WatchdogSection()
    {
        var pids = WatchdogSupervisor.FindStopperPids(processes, profile: _profile);
        var line = pids.Count > 0
            ? new DiagLine("idle supervisor", $"running (pid {string.Join(", ", pids)})", DiagMark.Good)
            : new DiagLine("idle supervisor", "not running - the chain will not stop on its own", DiagMark.Warn);
        return new DiagSection("watchdog", [line]);
    }

    private DiagSection LogsSection()
    {
        var files = logs.List();
        var line = new DiagLine(
            "logs",
            files.Count == 0
                ? $"{logs.Directory} (no files yet)"
                : $"{logs.Directory} ({files.Count} files)");
        return new DiagSection("logs", [line]);
    }

    private static string DescribeOwners(IEnumerable<TcpListenerEntry> listeners)
    {
        var owners = listeners
            .GroupBy(l => l.ProcessId)
            .Select(g => g.First().ProcessName is { } name
                ? $"pid {g.Key} ({name})"
                : $"pid {g.Key}")
            .ToList();
        return owners.Count > 0 ? string.Join(", ", owners) : "no listener";
    }
}
