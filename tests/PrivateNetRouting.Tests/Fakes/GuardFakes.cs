using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.Tests;

// ----- guard system-part fakes -----

internal sealed class FakeEgressPolicyStore : IEgressPolicyStore
{
    public EgressPolicyValues Values { get; set; } = new(false, null, null, null);

    public string? AppliedUrl { get; private set; }

    public bool Removed { get; private set; }

    public EgressPolicyValues Read() => Values;

    public void Apply(string proxyUrl) => AppliedUrl = proxyUrl;

    public Exception? RemoveError { get; set; }

    public void Remove()
    {
        if (RemoveError is not null)
        {
            throw RemoveError;
        }

        Removed = true;
    }
}

internal sealed class FakeCodexRequirementsStore : ICodexRequirementsStore
{
    public CodexRequirementsValues Values { get; set; } = new(true, false, false, false, false);

    public bool Applied { get; private set; }

    public bool Removed { get; private set; }

    public CodexRequirementsValues Read() => Values;

    public void Apply()
    {
        Applied = true;
        Values = new CodexRequirementsValues(true, false, false, false, false);
    }

    public void Remove()
    {
        Removed = true;
        Values = CodexRequirementsValues.Missing;
    }
}

internal sealed class FakeBanSystemOps : IBanSystemOps
{
    public BanLayersState Layers { get; set; } = BanLayersState.Empty;

    /// <summary>Thrown by the status read instead of returning Layers (a broken cmdlet output).</summary>
    public Exception? StatusError { get; set; }

    public List<string> Calls { get; } = [];

    /// <summary>Calls (by their name in Calls) that throw after being recorded.</summary>
    public HashSet<string> Failing { get; } = [];

    /// <summary>The status read answers only after this completes.</summary>
    public Task? StatusGate { get; set; }

    public async Task<BanLayersState> GetLayersStateAsync(CancellationToken ct)
    {
        Calls.Add("status");
        if (StatusGate is not null)
        {
            await StatusGate;
        }

        if (StatusError is not null)
        {
            throw StatusError;
        }

        return Layers;
    }

    public Task ApplyNrptAsync(CancellationToken ct)
    {
        return Record("nrpt-on");
    }

    public Task RemoveNrptAsync(CancellationToken ct)
    {
        return Record("nrpt-off");
    }

    public Task ApplyFirewallAsync(CancellationToken ct)
    {
        return Record("fw-on");
    }

    public Task RemoveFirewallAsync(CancellationToken ct)
    {
        return Record("fw-off");
    }

    public Task FlushDnsCacheAsync(CancellationToken ct)
    {
        Calls.Add("flush");
        return Task.CompletedTask;
    }

    private Task Record(string call)
    {
        Calls.Add(call);
        return Failing.Contains(call)
            ? Task.FromException(new InvalidOperationException($"{call} failed"))
            : Task.CompletedTask;
    }
}

internal sealed class FakeSystemProxyStore : ISystemProxyStore
{
    public SystemProxyStatus Status { get; set; } = new(false, null, null);

    /// <summary>Thrown by Read instead of returning Status (an unreadable registry).</summary>
    public Exception? ReadError { get; set; }

    public (string? Server, string? Bypass)? EnabledWith { get; private set; }

    public List<string?> DisabledWith { get; } = [];

    public SystemProxyStatus Read()
    {
        if (ReadError is not null)
        {
            throw ReadError;
        }

        return Status;
    }

    public void Enable(string server, string bypass) => EnabledWith = (server, bypass);

    /// <summary>What the next turn-off reports.</summary>
    public SystemProxyDisableOutcome DisableOutcome { get; set; } = SystemProxyDisableOutcome.Cleared;

    public SystemProxyDisableOutcome Disable(string? ourServer = null)
    {
        DisabledWith.Add(ourServer);
        return DisableOutcome;
    }
}

internal sealed class FakeElevatedRunner(bool ok = true, string detail = "done") : IElevatedCommandRunner
{
    public List<string> Commands { get; } = [];

    public Task<ElevatedResult> RunAsync(string command, CancellationToken ct)
    {
        Commands.Add(command);
        return Task.FromResult(new ElevatedResult(ok, detail));
    }
}

/// <summary>wsl.exe by arguments: distro lists and canned answers to bash -s.</summary>
internal sealed class FakeWslRunner : IWslProcessRunner
{
    public List<string> Running { get; set; } = [];

    public List<string> Installed { get; set; } = [];

    /// <summary>Answer of the root pass (state read) by distro name; the completion marker is appended.</summary>
    public Func<string, string> ProbeOutput { get; set; } = _ => "SCRIPT=missing\nSETTINGS=missing\n";

    /// <summary>Output returned for the writing scripts (settings/startup/codex env); without the marker the sync must fail.</summary>
    public string WriteOutput { get; set; } = "SETTINGS=written\nSCRIPT=written\nENVFILE=written\nCODEXCFG=written\nPNR=ok\n";

    /// <summary>stdin of scripts passed to the distro: (distro, user, script).</summary>
    public List<(string Distro, string? User, string Script)> Scripts { get; } = [];

    /// <summary>stdin of the reading probes (state read), by distro.</summary>
    public List<(string Distro, string Script)> Probes { get; } = [];

    /// <summary>Thrown by the distro listing instead of returning names (wsl.exe missing).</summary>
    public Exception? ListError { get; set; }

    public Task<string> RunAsync(IReadOnlyList<string> arguments, string? standardInput, Encoding outputEncoding, CancellationToken ct)
    {
        if (arguments.Contains("--list"))
        {
            if (ListError is not null)
            {
                throw ListError;
            }

            var names = arguments.Contains("--running") ? Running : Installed;
            return Task.FromResult(string.Join("\r\n", names.Select(n => n + "\0")));
        }

        // "-d <distro> -u <user> -- bash -s"
        var distro = arguments[IndexOf(arguments, "-d") + 1];
        var user = arguments[IndexOf(arguments, "-u") + 1];
        if (standardInput is not null)
        {
            // the reading probe (… echo SETTINGS=END) answers with the canned output;
            // the writing scripts (settings/startup) are only recorded
            if (standardInput.Contains("echo SETTINGS=END") || standardInput.Contains("echo OTHERSCRIPTS="))
            {
                Probes.Add((distro, standardInput));
                return Task.FromResult(ProbeOutput(distro) + "PNR=ok\n");
            }

            Scripts.Add((distro, user, standardInput));
            return Task.FromResult(WriteOutput);
        }

        return Task.FromResult(ProbeOutput(distro) + "PNR=ok\n");
    }

    private static int IndexOf(IReadOnlyList<string> arguments, string value)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] == value)
            {
                return i;
            }
        }

        return -1;
    }
}
