using System.Diagnostics;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Tests;

/// <summary>Chain orchestration on fakes: order, idempotence, link failures.</summary>
[Collection(nameof(ElevatedHelperPinnedRoot))]
public partial class ChainSupervisorTests : IDisposable
{
    // a directory per test: the operation lock lives beside the log, and a lock in the shared temp
    // folder would make concurrent test runs wait for (or fail on) each other
    private readonly string _dir = Directory.CreateTempSubdirectory("pnr-chain-").FullName;
    private readonly List<string> _calls = [];
    private readonly List<FileLog> _logs = [];

    private readonly string _logPath;

    public ChainSupervisorTests()
    {
        _logPath = Path.Combine(_dir, "chain.log");
    }

    private ChainSupervisor Create(
        IProxyControl? proxy = null,
        FakeDaemon? daemon = null,
        FakeKeeper? keeper = null,
        FakeCli? cli = null,
        Func<CancellationToken, Task<bool>>? health = null,
        Action? chainRaised = null,
        int healthWaitSeconds = 5,
        string? mode = null,
        Func<CancellationToken, Task>? chainStopped = null,
        Func<CancellationToken, Task<bool>>? upstream = null,
        Func<CancellationToken, Task<string?>>? systemControlUrl = null,
        string? loginServer = null,
        bool proxyDisabled = false,
        int upTimeoutSeconds = 60)
    {
        var log = new FileLog(_logPath);
        _logs.Add(log);
        return new ChainSupervisor(
            new ChainConfig
            {
                HealthWaitSeconds = healthWaitSeconds,
                Mode = mode ?? "tailscale",
                Tailscale = new ChainTailscaleConfig { LoginServer = loginServer ?? "", UpTimeoutSeconds = upTimeoutSeconds },
            },
            proxy ?? new FakeProxy(_calls),
            daemon ?? new FakeDaemon(_calls),
            keeper ?? new FakeKeeper(_calls),
            cli ?? new FakeCli(_calls),
            log,
            health ?? (_ => Task.FromResult(true)),
            chainRaised,
            chainStopped,
            upstream,
            systemControlUrl,
            proxyDisabled);
    }

#pragma warning disable xUnit1031 // the point of the test is a blocking wait on a "UI thread"
#pragma warning restore xUnit1031

    /// <summary>"Blocked dispatcher" context: Post is swallowed, so any captured continuation never runs.</summary>
    private sealed class TrappedContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    // ----- http mode: the provided HTTP upstream, the local proxy never runs -----

    private sealed class FakeProxy(List<string> calls) : IProxyControl
    {
        public bool IsRunning { get; set; }

        public Exception? StartThrows { get; init; }

        public Task StartAsync(CancellationToken ct)
        {
            calls.Add("proxy.start");
            if (StartThrows is not null)
            {
                throw StartThrows;
            }

            IsRunning = true;
            return Task.CompletedTask;
        }

        /// <summary>The port stays held after the stop (a foreign listener the stop leaves alone).</summary>
        public bool PortStaysHeld { get; init; }

        public Task StopAsync()
        {
            IsRunning = PortStaysHeld;
            calls.Add("proxy.stop");
            return Task.CompletedTask;
        }

        public bool? Owned { get; set; }

        public bool IsOwned => Owned ?? IsRunning;

        public Exception? EnsureThrows { get; init; }

        public void EnsureOwnedOrFree()
        {
            if (EnsureThrows is not null)
            {
                throw EnsureThrows;
            }
        }
    }

    /// <summary>Synchronous step collector (Progress&lt;T&gt; posts asynchronously — unusable in asserts).</summary>
    private sealed class StepCollector : IProgress<ChainStep>
    {
        public List<ChainStep> Steps { get; } = [];

        public void Report(ChainStep step) => Steps.Add(step);
    }

    private sealed class FakeDaemon(List<string> calls) : ISidecarDaemon
    {
        public bool IsHttpListening { get; set; }

        public bool IsProcessAlive { get; set; }

        public Exception? EnsureThrows { get; init; }

        /// <summary>When set, EnsureStartedAsync parks until it completes (a UAC prompt that is still open).</summary>
        public TaskCompletionSource? EnsureGate { get; init; }

        public int ConcurrentEnsures { get; private set; }

        public int MaxConcurrentEnsures { get; private set; }

        public Exception? KillThrows { get; init; }

        /// <summary>A foreign process keeps holding the daemon port after the kill (the pipe is closed).</summary>
        public bool PortStaysForeignAfterKill { get; init; }

        /// <summary>The tokens the stop link received: production must hand it CancellationToken.None.</summary>
        public List<CancellationToken> KillTokens { get; } = [];

        public bool NeedsUac { get; init; }

        public bool StartNeedsUac() => NeedsUac;

        public async Task EnsureStartedAsync(IProgress<string>? progress, CancellationToken ct)
        {
            calls.Add("daemon.ensure");
            MaxConcurrentEnsures = Math.Max(MaxConcurrentEnsures, ++ConcurrentEnsures);
            try
            {
                if (EnsureGate is not null)
                {
                    await EnsureGate.Task.WaitAsync(ct);
                }

                if (EnsureThrows is not null)
                {
                    throw EnsureThrows;
                }

                IsHttpListening = true;
                IsProcessAlive = true;
            }
            finally
            {
                ConcurrentEnsures--;
            }
        }

        public Task KillAsync(CancellationToken ct)
        {
            KillTokens.Add(ct);
            ct.ThrowIfCancellationRequested(); // the fake honours the token exactly like production would
            calls.Add("daemon.kill");
            if (KillThrows is not null)
            {
                throw KillThrows;
            }

            IsProcessAlive = false;
            if (!PortStaysForeignAfterKill)
            {
                IsHttpListening = false;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakeKeeper(List<string> calls) : ISidecarKeeper
    {
        public bool IsRunning { get; set; }

        public IOException? EnsureThrows { get; init; }

        /// <summary>The kill cannot take the keeper down (production KillAsync reports that as a failure).</summary>
        public bool RefusesToDie { get; init; }

        public List<CancellationToken> KillTokens { get; } = [];

        public Task EnsureStartedAsync(CancellationToken ct)
        {
            calls.Add("keeper.ensure");
            if (EnsureThrows is not null)
            {
                throw EnsureThrows;
            }

            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task KillAsync(CancellationToken ct)
        {
            KillTokens.Add(ct);
            ct.ThrowIfCancellationRequested();
            calls.Add("keeper.kill");
            if (RefusesToDie)
            {
                IsRunning = true; // the keeper survived the kill
                throw new IOException("keeper: watch-ipn is still running after the kill");
            }

            IsRunning = false;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCli(List<string> calls) : ISidecarCli
    {
        public string? BackendState { get; set; }

        /// <summary>The states the next reads report before <see cref="BackendState"/> takes over.</summary>
        public Queue<string?> EarlierStates { get; } = new();

        public string? BackendStateAfterUp { get; set; }

        /// <summary>The authentication URL the login reports (null — none).</summary>
        public string? AuthUrl { get; init; }

        /// <summary>The login-server argument of the last login; null — the default control server.</summary>
        public string? LastLoginServer { get; private set; }

        public IOException? LoginThrows { get; init; }

        /// <summary>The tokens the stop link received: production must hand it CancellationToken.None.</summary>
        public List<CancellationToken> DownTokens { get; } = [];

        public Task<CliResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct) =>
            Task.FromResult(new CliResult(0, string.Join(' ', arguments)));

        public Task<string?> GetBackendStateAsync(CancellationToken ct) =>
            Task.FromResult(EarlierStates.TryDequeue(out var earlier) ? earlier : BackendState);

        /// <summary>The node's own ControlURL (its prefs); a login binds the node to its server.</summary>
        public string? ControlUrl { get; set; }

        /// <summary>The login-server argument of the last up; null — the default control server.</summary>
        public string? LastUpServer { get; private set; }

        public Task<string?> GetControlUrlAsync(CancellationToken ct) => Task.FromResult(ControlUrl);

        public Task<CliResult> UpAsync(string? loginServer, CancellationToken ct)
        {
            calls.Add("cli.up");
            LastUpServer = loginServer;
            BackendState = BackendStateAfterUp ?? "Running";
            return Task.FromResult(new CliResult(0, "up"));
        }

        /// <summary>Exit code the down step reports; 0 — the node went down.</summary>
        public int DownExitCode { get; init; }

        public Task<CliResult> DownAsync(CancellationToken ct)
        {
            DownTokens.Add(ct);
            ct.ThrowIfCancellationRequested();
            calls.Add("cli.down");
            if (DownExitCode == 0)
            {
                BackendState = "Stopped";
            }

            return Task.FromResult(new CliResult(DownExitCode, DownExitCode == 0 ? "down" : "down: stalled pipe"));
        }

        public Task<CliResult> LoginAsync(string? loginServer, Action<string>? onAuthUrl, CancellationToken ct)
        {
            calls.Add(loginServer is null ? "cli.login" : $"cli.login:{loginServer}");
            LastLoginServer = loginServer;
            if (LoginThrows is not null)
            {
                throw LoginThrows;
            }

            ControlUrl = loginServer;

            if (AuthUrl is not null)
            {
                onAuthUrl?.Invoke(AuthUrl);
            }

            return Task.FromResult(new CliResult(0, "login", AuthUrl));
        }
    }

    public void Dispose()
    {
        foreach (var log in _logs)
        {
            log.Dispose();
        }

        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // a leftover in the temp folder is not a test failure
        }
    }
}
