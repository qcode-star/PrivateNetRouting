using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Updater;

namespace PrivateNetRouting.Tests;

/// <summary>The shared chain fake: the full-up state by default; tests may override state, ensure/stop behaviour and events.</summary>
internal sealed class FakeChain : IChainSupervisor
{
    public ChainState State { get; set; } = new(
        DaemonHttpListening: true, DaemonProcessAlive: true, KeeperRunning: true,
        BackendState: "Running", ProxyRunning: true, ProxyHealthy: true);

    public Exception? StateError { get; set; }

    public int EnsureCalls { get; private set; }

    public ChainException? Failure { get; set; }

    public Action? OnEnsure { get; set; }

    public List<string>? Events { get; set; }

    public ChainException? StopThrows { get; set; }

    /// <summary>How many stops throw before they start succeeding; 0 — every stop throws.</summary>
    public int StopFailures { get; set; }

    /// <summary>How many idle-stop attempts answer false (a concurrent operation) before stopping.</summary>
    public int IdleStopRefusals { get; set; }

    private int _stopCalls;

    private int _idleStopCalls;

    public FakeChain()
    {
    }

    /// <summary>The watchdog shape: a stopped chain recording its stop into <paramref name="events"/>.</summary>
    public FakeChain(List<string> events)
    {
        Events = events;
        State = new ChainState(false, false, false, null, false, false);
    }

    public Task<ChainState> GetStateAsync(CancellationToken ct) =>
        StateError is null ? Task.FromResult(State) : Task.FromException<ChainState>(StateError);

    public Task EnsureRunningAsync(IProgress<ChainStep>? progress, CancellationToken ct)
    {
        EnsureCalls++;
        OnEnsure?.Invoke();
        return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
    }

    /// <summary>The record object of the last bring-up that asked for one.</summary>
    public ChainRaisedLinks? RaisedSeen { get; private set; }

    public Task EnsureRunningAsync(IProgress<ChainStep>? progress, ChainRaisedLinks? raised, CancellationToken ct)
    {
        RaisedSeen = raised;
        return EnsureRunningAsync(progress, ct);
    }

    public Task StopAsync(IProgress<ChainStep>? progress, CancellationToken ct)
    {
        Events?.Add("chain.stop");
        _stopCalls++;
        if (StopThrows is not null && (StopFailures == 0 || _stopCalls <= StopFailures))
        {
            throw StopThrows;
        }

        return Task.CompletedTask;
    }

    public async Task<bool> TryStopIdleAsync(Func<bool> stillIdle, IProgress<ChainStep>? progress, CancellationToken ct)
    {
        _idleStopCalls++;
        if (_idleStopCalls <= IdleStopRefusals || !stillIdle())
        {
            return false;
        }

        await StopAsync(progress, ct);
        return true;
    }
}

/// <summary>The shared process finder fake returning the configured process list.</summary>
internal sealed class FakeProcessFinder : IProcessFinder
{
    public List<FoundProcess> Processes { get; set; } = [];

    public IReadOnlyList<FoundProcess> Find(string processName, string commandLineContains) => Processes;

    /// <summary>Thrown by the name scan instead of answering (a broken WMI).</summary>
    public Exception? ScanError { get; set; }

    public IReadOnlyList<FoundProcess> FindByNameContains(string namePart) => ScanError is null ? Processes : throw ScanError;

    public FoundProcess? FindById(int processId) => Processes.FirstOrDefault(process => process.Id == processId);
}

/// <summary>The shared PowerShell executor fake with a canned exit code/output.</summary>
internal sealed class FakePowerShell : IPowerShellExecutor
{
    public int Calls { get; private set; }

    public string LastScript { get; private set; } = "";

    public int Code { get; set; }

    public string Output { get; set; } = "PNR=ok";

    public Task<(int Code, string Output)> RunScriptAsync(string script, CancellationToken ct)
    {
        Calls++;
        LastScript = script;
        return Task.FromResult((Code, Output));
    }
}

/// <summary>
/// The shared AppX package source fake: records installs and failures. A Store-updated package
/// advances to <see cref="AfterInstall"/> on the second read when <see cref="AdvanceOnSecondRead"/>
/// is set; a direct AddPackage updates the installed package itself.
/// </summary>
internal sealed class FakeAppxSource : IAppxPackageSource
{
    public InstalledPackage? Installed { get; set; }

    public InstalledPackage? AfterInstall { get; set; }

    public bool AdvanceOnSecondRead { get; set; }

    public List<string> AddedFiles { get; } = [];

    public List<bool> ForcedShutdowns { get; } = [];

    public Exception? AddFailure { get; set; }

    public int GetInstalledCalls { get; private set; }

    /// <summary>From this read on (0-based) the query never answers, until the caller gives up.</summary>
    public int? HangFromRead { get; set; }

    public async Task<InstalledPackage?> GetInstalledAsync(string packageName, CancellationToken ct)
    {
        var read = GetInstalledCalls++;
        if (read >= HangFromRead)
        {
            await Task.Delay(Timeout.Infinite, ct);
        }

        return AdvanceOnSecondRead && read > 0 ? AfterInstall ?? Installed : Installed;
    }

    public Task AddPackageAsync(string packageFile, bool forceApplicationShutdown, CancellationToken ct)
    {
        AddedFiles.Add(packageFile);
        ForcedShutdowns.Add(forceApplicationShutdown);
        if (AddFailure is not null)
        {
            return Task.FromException(AddFailure);
        }

        if (AfterInstall is not null)
        {
            Installed = AfterInstall;
        }

        return Task.CompletedTask;
    }
}
