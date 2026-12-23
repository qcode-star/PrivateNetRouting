using System.Net;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Net.Proxy;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Tests;

// ----- proxy supervisor fakes -----

internal sealed class FakePortProbe : IPortProbe
{
    public bool Listening;

    public Exception? Error;

    public bool IsListening(int port) => Error is null ? Listening : throw Error;
}

internal sealed class FakeProxyInstance : IForwardProxyInstance
{
    public int StartCount;

    public int StopCount;

    public bool IsRunning { get; set; }

    public bool IsOwned => IsRunning;

    public void EnsureOwnedOrFree()
    {
    }

    public IReadOnlyList<string> ListenerEndpoints { get; set; } = [];

    public int ActiveConnections { get; set; }

    public long TotalConnections { get; set; }

    public long FailedConnections { get; set; }

    public Task StartAsync(CancellationToken ct)
    {
        StartCount++;
        IsRunning = true;
        return Task.CompletedTask;
    }

    /// <summary>Runs inside the stop before the instance counts as stopped (a test can hold the stop here).</summary>
    public Func<Task>? OnStop { get; set; }

    public async Task StopAsync()
    {
        if (OnStop is not null)
        {
            await OnStop();
        }

        StopCount++;
        IsRunning = false;
    }
}

/// <summary>Lookup by PID: canned command lines (Find/FindByNameContains are empty).</summary>
internal sealed class FakeFinderById : IProcessFinder
{
    public Dictionary<int, string> CommandLineById { get; } = [];

    public IReadOnlyList<FoundProcess> Find(string processName, string commandLineContains) => [];

    public IReadOnlyList<FoundProcess> FindByNameContains(string namePart) => [];

    public FoundProcess? FindById(int processId) =>
        CommandLineById.TryGetValue(processId, out var commandLine)
            ? new FoundProcess(processId, commandLine)
            : null;
}

public sealed class ForwardProxySupervisorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "pnr-supervisor-" + Guid.NewGuid().ToString("N"));

    public ForwardProxySupervisorTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static TcpListenerEntry Entry(int pid, string? name = null, IPAddress? address = null) =>
        new(address ?? IPAddress.Loopback, 18082, pid, name);

    private static readonly IPAddress WslGateway = IPAddress.Parse("10.0.2.2");

    private ForwardProxySupervisor Make(
        ForwardProxyConfig config,
        FakeProxyInstance inner,
        FakePortProbe ports,
        FakeTcpTable tcp,
        FakeFinderById processes,
        Func<string, string?, string, int?>? spawn = null,
        Action<int>? kill = null,
        string exePath = @"C:\app\pnr.exe",
        IProxyStopChannel? channel = null,
        Func<int, bool>? alive = null,
        ProfileContext? profile = null) =>
        new(
            config,
            inner,
            ports,
            tcp,
            processes,
            new FileLog(Path.Combine(_tempDir, $"supervisor-{Guid.NewGuid():N}.log")),
            spawn,
            kill,
            () => exePath,
            stopChannel: channel,
            processAlive: alive ?? (_ => true),
            profile: profile);

    [Fact]
    public async Task Start_InProcess_WhenDetachedOffAndPortFree()
    {
        var inner = new FakeProxyInstance();
        var supervisor = Make(new ForwardProxyConfig(), inner, new FakePortProbe(), new FakeTcpTable(), new FakeFinderById());

        await supervisor.StartAsync(CancellationToken.None);

        Assert.Equal(1, inner.StartCount);
        Assert.True(supervisor.IsRunning);
    }

    [Fact]
    public async Task Start_IsIdempotent_WhileRunning()
    {
        var inner = new FakeProxyInstance();
        var supervisor = Make(new ForwardProxyConfig(), inner, new FakePortProbe(), new FakeTcpTable(), new FakeFinderById());

        await supervisor.StartAsync(CancellationToken.None);
        await supervisor.StartAsync(CancellationToken.None);

        Assert.Equal(1, inner.StartCount);
    }

    [Fact]
    public async Task Start_SkipsBind_WhenPortAlreadyHeld()
    {
        // port is busy (GUI in the tray, detached worker or a foreign process), so the second instance does not bind
        var inner = new FakeProxyInstance();
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18082] = [Entry(7, "PrivateNetRouting.App")];
        var supervisor = Make(new ForwardProxyConfig(), inner, ports, tcp, new FakeFinderById());

        await supervisor.StartAsync(CancellationToken.None);

        Assert.Equal(0, inner.StartCount);
        Assert.True(supervisor.IsRunning);
    }

    [Fact]
    public async Task Counters_AreLocal_OnlyWhenNoOtherProcessHoldsTheListener()
    {
        // an in-process listener and a free port: the counters are this process's own
        var inner = new FakeProxyInstance();
        var ports = new FakePortProbe();
        var supervisor = Make(new ForwardProxyConfig(), inner, ports, new FakeTcpTable(), new FakeFinderById());
        Assert.True(supervisor.CountersAreLocal);
        await supervisor.StartAsync(CancellationToken.None);
        ports.Listening = true;
        Assert.True(supervisor.CountersAreLocal);

        // a worker (or a foreign process) holds the port: the idle inner instance reads 0 and must not be shown
        var idle = new FakeProxyInstance();
        var held = Make(new ForwardProxyConfig(), idle, new FakePortProbe { Listening = true }, new FakeTcpTable(), new FakeFinderById());
        Assert.True(held.IsRunning);
        Assert.False(held.CountersAreLocal);
    }

    [Fact]
    public async Task Start_Detached_SpawnsWorkerWithMarkerAndWaitsForListener()
    {
        var inner = new FakeProxyInstance();
        var ports = new FakePortProbe();
        var spawns = new List<(string CommandLine, string? Stdout, string Stderr)>();
        var supervisor = Make(
            new ForwardProxyConfig { Detached = true },
            inner,
            ports,
            new FakeTcpTable(),
            new FakeFinderById(),
            spawn: (commandLine, stdoutPath, stderrPath) =>
            {
                spawns.Add((commandLine, stdoutPath, stderrPath));
                ports.Listening = true; // the worker "came up"
                return 4242;
            },
            exePath: @"C:\app with space\pnr.exe");

        await supervisor.StartAsync(CancellationToken.None);

        var spawn = Assert.Single(spawns);
        Assert.Equal(@"""C:\app with space\pnr.exe"" --proxy-worker --listen 127.0.0.1:18081", spawn.CommandLine);
        Assert.Null(spawn.Stdout);
        Assert.EndsWith("forward-proxy.err.log", spawn.Stderr);
        Assert.Equal(0, inner.StartCount);
        Assert.True(supervisor.IsRunning);
    }

    [Fact]
    public async Task Start_Detached_CarriesTheProfileInTheWorkerCommandLine()
    {
        var inner = new FakeProxyInstance();
        var ports = new FakePortProbe();
        var spawns = new List<string>();
        var supervisor = Make(
            new ForwardProxyConfig { Detached = true },
            inner,
            ports,
            new FakeTcpTable(),
            new FakeFinderById(),
            spawn: (commandLine, _, _) =>
            {
                spawns.Add(commandLine);
                ports.Listening = true;
                return 4242;
            },
            profile: AppProfile.Resolve("codex"));

        await supervisor.StartAsync(CancellationToken.None);

        Assert.Equal(
            @"""C:\app\pnr.exe"" --proxy-worker --listen 127.0.0.1:18081 --profile codex",
            Assert.Single(spawns));
    }

    /// <summary>
    /// A named profile never adopts a listener of another profile (that would route its clients
    /// through the wrong chain silently): a busy port with a foreign worker is an explicit error.
    /// </summary>
    [Fact]
    public async Task Start_NamedProfile_RefusesAListenerOfAnotherProfile()
    {
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18081] = [new TcpListenerEntry(IPAddress.Loopback, 18081, 91, "pnr.exe")];
        var processes = new FakeFinderById();
        processes.CommandLineById[91] = @"""C:\app\pnr.exe"" --proxy-worker --listen 127.0.0.1:18081 --profile other";
        var supervisor = Make(
            new ForwardProxyConfig(),
            new FakeProxyInstance(),
            ports,
            tcp,
            processes,
            profile: AppProfile.Resolve("codex"));

        var error = await Assert.ThrowsAsync<PortTakenException>(() => supervisor.StartAsync(CancellationToken.None));

        Assert.Contains("another process", error.Message);
        Assert.Contains("codex", error.Message);
    }

    /// <summary>The same profile's worker is the normal handover from a previous run: it is adopted.</summary>
    [Fact]
    public async Task Start_NamedProfile_AdoptsItsOwnWorker()
    {
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18081] = [new TcpListenerEntry(IPAddress.Loopback, 18081, 92, "pnr.exe")];
        var processes = new FakeFinderById();
        processes.CommandLineById[92] = @"""C:\app\pnr.exe"" --proxy-worker --listen 127.0.0.1:18081 --profile codex";
        var inner = new FakeProxyInstance();
        var supervisor = Make(
            new ForwardProxyConfig(),
            inner,
            ports,
            tcp,
            processes,
            profile: AppProfile.Resolve("codex"));

        await supervisor.StartAsync(CancellationToken.None);

        Assert.Equal(0, inner.StartCount);
        Assert.True(supervisor.IsRunning);
    }

    /// <summary>
    /// The listener hosted by the profile's own GUI is this profile's, seen from another process of
    /// it (`pnr`, the idle stopper): the state counts it and a bring-up reuses it. The GUI of
    /// another profile on the port stays foreign.
    /// </summary>
    [Theory]
    [InlineData("codex", true)]
    [InlineData("other", false)]
    public async Task NamedProfileRecognizesTheInProcessListenerOfItsOwnGui(string ownerProfile, bool owned)
    {
        var tcp = new FakeTcpTable();
        tcp.Listeners[18081] = [new TcpListenerEntry(IPAddress.Loopback, 18081, 93, "PrivateNetRouting.App")];
        var processes = new FakeFinderById();
        processes.CommandLineById[93] = $@"""C:\app\PrivateNetRouting.App.exe"" --profile {ownerProfile}";
        var inner = new FakeProxyInstance();
        var supervisor = Make(
            new ForwardProxyConfig(),
            inner,
            new FakePortProbe { Listening = true },
            tcp,
            processes,
            channel: new FakeStopChannel { OwnerProfile = ownerProfile },
            profile: AppProfile.Resolve("codex"));

        Assert.Equal(owned, supervisor.IsOwned);
        if (owned)
        {
            supervisor.EnsureOwnedOrFree();
            await supervisor.StartAsync(CancellationToken.None);
            Assert.Equal(0, inner.StartCount);
        }
        else
        {
            Assert.Throws<PortTakenException>(supervisor.EnsureOwnedOrFree);
        }
    }

    /// <summary>The default profile reuses its own listener: a worker of a previous run, or the one its GUI hosts.</summary>
    [Theory]
    [InlineData(@"""C:\app\pnr.exe"" --proxy-worker --listen 127.0.0.1:18081", null)]
    [InlineData(@"""C:\app\PrivateNetRouting.App.exe""", AppProfile.DefaultName)]
    public async Task DefaultProfileReusesItsOwnListener(string commandLine, string? inProcessOwner)
    {
        var inner = new FakeProxyInstance();
        var supervisor = HeldByPid94(inner, commandLine, new FakeStopChannel { OwnerProfile = inProcessOwner });

        supervisor.EnsureOwnedOrFree();
        await supervisor.StartAsync(CancellationToken.None);

        Assert.True(supervisor.IsOwned);
        Assert.Equal(0, inner.StartCount);
    }

    /// <summary>Another profile's proxy or a foreign program on the port would carry this profile's traffic.</summary>
    [Theory]
    [InlineData(@"""C:\app\pnr.exe"" --proxy-worker --listen 127.0.0.1:18081 --profile other")]
    [InlineData(@"""C:\app\PrivateNetRouting.App.exe"" --profile other")]
    [InlineData(@"C:\tools\other-proxy.exe --port 18081")]
    public async Task DefaultProfileRefusesAForeignListener(string commandLine)
    {
        var supervisor = HeldByPid94(new FakeProxyInstance(), commandLine, new FakeStopChannel());

        var error = await Assert.ThrowsAsync<PortTakenException>(() => supervisor.StartAsync(CancellationToken.None));

        Assert.Equal(18081, error.Port);
        Assert.Contains("another process", error.Message);
        Assert.Contains("holder.exe(94)", error.Message);
        Assert.Contains("forwardProxy.listen", error.Message);
        Assert.Throws<PortTakenException>(supervisor.EnsureOwnedOrFree);
        Assert.False(supervisor.IsOwned);
    }

    /// <summary>An elevated process shows no command line: it may be this profile's own proxy, so it is reused with a warning.</summary>
    [Fact]
    public async Task DefaultProfileReusesAnUnreadableListenerWithAWarning()
    {
        var supervisor = HeldByPid94(new FakeProxyInstance(), commandLine: "", new FakeStopChannel());

        await supervisor.StartAsync(CancellationToken.None);

        Assert.True(supervisor.IsOwned);
        var log = Directory.GetFiles(_tempDir, "supervisor-*.log").Single();
        using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        Assert.Contains("WARN", reader.ReadToEnd());
    }

    private ForwardProxySupervisor HeldByPid94(FakeProxyInstance inner, string commandLine, IProxyStopChannel channel)
    {
        var tcp = new FakeTcpTable();
        tcp.Listeners[18081] = [new TcpListenerEntry(IPAddress.Loopback, 18081, 94, "holder.exe")];
        var processes = new FakeFinderById();
        processes.CommandLineById[94] = commandLine;
        return Make(new ForwardProxyConfig(), inner, new FakePortProbe { Listening = true }, tcp, processes, channel: channel);
    }

    [Fact]
    public async Task Start_Detached_DoesNotSpawn_WhenPortAlreadyHeld()
    {
        var inner = new FakeProxyInstance();
        var ports = new FakePortProbe { Listening = true };
        var spawns = new List<(string CommandLine, string? Stdout, string Stderr)>();
        var supervisor = Make(
            new ForwardProxyConfig { Detached = true },
            inner,
            ports,
            new FakeTcpTable(),
            new FakeFinderById(),
            spawn: (commandLine, stdoutPath, stderrPath) =>
            {
                spawns.Add((commandLine, stdoutPath, stderrPath));
                return 4242;
            });

        await supervisor.StartAsync(CancellationToken.None);

        Assert.Empty(spawns);
        Assert.Equal(0, inner.StartCount);
    }

    [Fact]
    public async Task Start_Detached_Fails_WhenWorkerNeverListens()
    {
        var supervisor = Make(
            new ForwardProxyConfig { Detached = true, WorkerStartWaitSeconds = 0 },
            new FakeProxyInstance(),
            new FakePortProbe(),
            new FakeTcpTable(),
            new FakeFinderById());

        var error = await Assert.ThrowsAsync<IOException>(() => supervisor.StartAsync(CancellationToken.None));
        Assert.Contains("did not start listening", error.Message);
    }

    /// <summary>A worker that died at once (config error, busy port) is reported without waiting out the deadline.</summary>
    [Fact]
    public async Task Start_Detached_Fails_AtOnce_WhenTheWorkerExitsEarly()
    {
        var started = DateTime.UtcNow;
        var supervisor = Make(
            new ForwardProxyConfig { Detached = true, WorkerStartWaitSeconds = 30 },
            new FakeProxyInstance(),
            new FakePortProbe(),
            new FakeTcpTable(),
            new FakeFinderById(),
            spawn: (_, _, _) => 4242,
            alive: _ => false);

        var error = await Assert.ThrowsAsync<IOException>(() => supervisor.StartAsync(CancellationToken.None));

        Assert.Contains("exited before it started listening", error.Message);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    /// <summary>A worker that never listened must not bind the port after the bring-up failed.</summary>
    [Fact]
    public async Task Start_Detached_KillsTheSpawnedWorker_WhenItNeverListens()
    {
        var kills = new List<int>();
        var supervisor = Make(
            new ForwardProxyConfig { Detached = true, WorkerStartWaitSeconds = 0 },
            new FakeProxyInstance(),
            new FakePortProbe(),
            new FakeTcpTable(),
            new FakeFinderById(),
            spawn: (_, _, _) => 4242,
            kill: kills.Add);

        await Assert.ThrowsAsync<IOException>(() => supervisor.StartAsync(CancellationToken.None));

        Assert.Equal([4242], kills);
    }

    [Fact]
    public async Task Start_Detached_KillsTheSpawnedWorker_WhenCancelled()
    {
        var kills = new List<int>();
        using var cts = new CancellationTokenSource();
        var supervisor = Make(
            new ForwardProxyConfig { Detached = true, WorkerStartWaitSeconds = 30 },
            new FakeProxyInstance(),
            new FakePortProbe(),
            new FakeTcpTable(),
            new FakeFinderById(),
            spawn: (_, _, _) =>
            {
                cts.Cancel(); // the owner gives up while the worker is still starting
                return 4242;
            },
            kill: kills.Add);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.StartAsync(cts.Token));

        Assert.Equal([4242], kills);
    }

    /// <summary>A port that started listening is not proof that the listener is the spawned worker.</summary>
    [Theory]
    [InlineData(@"C:\other\server.exe", false)]
    [InlineData(null, true)] // an unreadable command line is the normal case, not a refusal
    public async Task Start_Detached_ChecksWhoTookThePort(string? holderCommandLine, bool accepted)
    {
        var ports = new FakePortProbe();
        var tcp = new FakeTcpTable();
        var processes = new FakeFinderById();
        if (holderCommandLine is not null)
        {
            processes.CommandLineById[777] = holderCommandLine;
        }

        var kills = new List<int>();
        var supervisor = Make(
            new ForwardProxyConfig { Detached = true },
            new FakeProxyInstance(),
            ports,
            tcp,
            processes,
            spawn: (_, _, _) =>
            {
                ports.Listening = true;
                tcp.Listeners[18081] = [Entry(777, "server")];
                return 4242;
            },
            kill: kills.Add);

        var error = await Record.ExceptionAsync(() => supervisor.StartAsync(CancellationToken.None));

        if (accepted)
        {
            Assert.Null(error);
            Assert.Empty(kills);
        }
        else
        {
            Assert.Contains("server(777)", Assert.IsType<IOException>(error).Message);
            Assert.Equal([4242], kills);
        }
    }

    [Fact]
    public async Task Start_Detached_KillsTheSpawnedWorker_WhenTheWaitFails()
    {
        var ports = new FakePortProbe();
        var kills = new List<int>();
        var supervisor = Make(
            new ForwardProxyConfig { Detached = true },
            new FakeProxyInstance(),
            ports,
            new FakeTcpTable(),
            new FakeFinderById(),
            spawn: (_, _, _) =>
            {
                ports.Error = new InvalidOperationException("probe failed");
                return 4242;
            },
            kill: kills.Add);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.StartAsync(CancellationToken.None));

        Assert.Equal("probe failed", error.Message);
        Assert.Equal([4242], kills);
    }

    [Fact]
    public async Task Start_Detached_DoesNotKillAWorkerThatListens()
    {
        var ports = new FakePortProbe();
        var kills = new List<int>();
        var supervisor = Make(
            new ForwardProxyConfig { Detached = true },
            new FakeProxyInstance(),
            ports,
            new FakeTcpTable(),
            new FakeFinderById(),
            spawn: (_, _, _) =>
            {
                ports.Listening = true;
                return 4242;
            },
            kill: kills.Add);

        await supervisor.StartAsync(CancellationToken.None);

        Assert.Empty(kills);
    }

    [Fact]
    public async Task Detach_StopsInner_AndSpawnsWorker()
    {
        // the tray "Exit" with the chain kept: the in-process listener must survive the process
        var inner = new FakeProxyInstance();
        var ports = new FakePortProbe();
        var spawns = new List<(string CommandLine, string? Stdout, string Stderr)>();
        var supervisor = Make(
            new ForwardProxyConfig(),
            inner,
            ports,
            new FakeTcpTable(),
            new FakeFinderById(),
            spawn: (commandLine, stdoutPath, stderrPath) =>
            {
                spawns.Add((commandLine, stdoutPath, stderrPath));
                ports.Listening = true; // the worker "came up"
                return 4242;
            });
        await supervisor.StartAsync(CancellationToken.None); // in-process

        await supervisor.DetachAsync(CancellationToken.None);

        var spawn = Assert.Single(spawns);
        Assert.Contains(" --proxy-worker --listen ", spawn.CommandLine);
        Assert.Equal(1, inner.StopCount);
        Assert.True(supervisor.IsRunning);
    }

    [Fact]
    public async Task Detach_LeavesRunningWorker_AsIs()
    {
        // the listener is already held by our detached worker — nothing to hand over
        var inner = new FakeProxyInstance();
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18082] = [Entry(42, "pnr")];
        var processes = new FakeFinderById { CommandLineById = { { 42, @"""C:\app\pnr.exe"" --proxy-worker" } } };
        var spawns = new List<(string CommandLine, string? Stdout, string Stderr)>();
        var supervisor = Make(
            new ForwardProxyConfig { Listen = "127.0.0.1:18082" }, // pinned: the fake table has this port
            inner,
            ports,
            tcp,
            processes,
            spawn: (commandLine, stdoutPath, stderrPath) =>
            {
                spawns.Add((commandLine, stdoutPath, stderrPath));
                return 1;
            });

        await supervisor.DetachAsync(CancellationToken.None);

        Assert.Empty(spawns);
        Assert.Equal(0, inner.StopCount);
    }

    [Fact]
    public async Task Detach_NoListener_IsNoop()
    {
        var inner = new FakeProxyInstance();
        var spawns = new List<(string CommandLine, string? Stdout, string Stderr)>();
        var supervisor = Make(
            new ForwardProxyConfig(),
            inner,
            new FakePortProbe(),
            new FakeTcpTable(),
            new FakeFinderById(),
            spawn: (commandLine, stdoutPath, stderrPath) =>
            {
                spawns.Add((commandLine, stdoutPath, stderrPath));
                return 1;
            });

        await supervisor.DetachAsync(CancellationToken.None);

        Assert.Empty(spawns);
        Assert.Equal(0, inner.StopCount);
    }

    [Fact]
    public async Task Detach_Fails_WhenWorkerNeverListens()
    {
        // the handover stopped the in-process listener, the worker never came up: the process is
        // still alive, so the in-process listener is restored before the failure surfaces
        var inner = new FakeProxyInstance();
        var supervisor = Make(
            new ForwardProxyConfig { WorkerStartWaitSeconds = 0 },
            inner,
            new FakePortProbe(),
            new FakeTcpTable(),
            new FakeFinderById());
        await supervisor.StartAsync(CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => supervisor.DetachAsync(CancellationToken.None));

        Assert.Equal(1, inner.StopCount);
        Assert.Equal(2, inner.StartCount);
        Assert.True(supervisor.IsRunning);
    }

    [Fact]
    public async Task Stop_StopsInnerInstance_WhenInProcess()
    {
        var inner = new FakeProxyInstance();
        var supervisor = Make(new ForwardProxyConfig(), inner, new FakePortProbe(), new FakeTcpTable(), new FakeFinderById());
        await supervisor.StartAsync(CancellationToken.None);

        await supervisor.StopAsync();

        Assert.Equal(1, inner.StopCount);
    }

    [Fact]
    public async Task Stop_KillsIdentifiedWorker_AndWaitsForPortRelease()
    {
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        // both listeners (localhost + WSL gateway) belong to one owner
        tcp.Listeners[18082] = [Entry(42, "pnr"), Entry(42, "pnr", WslGateway)];
        var processes = new FakeFinderById { CommandLineById = { { 42, @"""C:\app\pnr.exe"" --proxy-worker" } } };
        var kills = new List<int>();
        var supervisor = Make(
            new ForwardProxyConfig { Listen = "127.0.0.1:18082" }, // pinned: the fake table has this port
            new FakeProxyInstance(),
            ports,
            tcp,
            processes,
            kill: pid =>
            {
                kills.Add(pid);
                ports.Listening = false;
            });

        await supervisor.StopAsync();

        Assert.Equal([42], kills);
    }

    /// <summary>
    /// The idle stopper is a separate process and the GUI hosts the proxy in-process: it asks the
    /// owner through the stop channel instead of leaving a half-stopped chain behind.
    /// </summary>
    [Fact]
    public async Task Stop_AsksAnInProcessOwnerToStopThroughTheChannel()
    {
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18082] = [Entry(7, "PrivateNetRouting.App")];
        var processes = new FakeFinderById { CommandLineById = { { 7, @"""C:\app\PrivateNetRouting.App.exe""" } } };
        var channel = new FakeStopChannel { OnRequest = () => ports.Listening = false };
        var kills = new List<int>();
        var supervisor = Make(
            new ForwardProxyConfig { Listen = "127.0.0.1:18082" },
            new FakeProxyInstance(),
            ports,
            tcp,
            processes,
            kill: kills.Add,
            channel: channel);

        await supervisor.StopAsync();

        Assert.Equal([18082], channel.Requested);
        Assert.Empty(kills); // the owner is asked, never killed
        Assert.False(ports.Listening);
    }

    [Fact]
    public async Task Stop_WithNoOwnerListeningOnTheChannelStillLeavesAForeignOwnerAlone()
    {
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18082] = [Entry(7, "somebody-else")];
        var channel = new FakeStopChannel { Answers = false };
        var supervisor = Make(
            new ForwardProxyConfig { Listen = "127.0.0.1:18082", WorkerStopWaitSeconds = 0 },
            new FakeProxyInstance(),
            ports,
            tcp,
            new FakeFinderById(),
            channel: channel);

        await supervisor.StopAsync();

        Assert.Equal([18082], channel.Requested);
        Assert.True(ports.Listening);
    }

    /// <summary>An in-process proxy listens for stop requests while it runs and stops itself on one.</summary>
    [Fact]
    public async Task InProcessProxyStopsItselfOnAStopRequest()
    {
        var inner = new FakeProxyInstance();
        var channel = new FakeStopChannel();
        var supervisor = Make(new ForwardProxyConfig(), inner, new FakePortProbe(), new FakeTcpTable(), new FakeFinderById(), channel: channel);
        await supervisor.StartAsync(CancellationToken.None);
        Assert.NotNull(channel.Handler);

        await channel.Handler!();

        Assert.Equal(1, inner.StopCount);
        Assert.True(channel.ListenerDisposed); // one request is enough, the listening ends with the listener

        // a normal stop ends the listening too
        var inner2 = new FakeProxyInstance();
        var channel2 = new FakeStopChannel();
        var second = Make(new ForwardProxyConfig(), inner2, new FakePortProbe(), new FakeTcpTable(), new FakeFinderById(), channel: channel2);
        await second.StartAsync(CancellationToken.None);
        await second.StopAsync();
        Assert.True(channel2.ListenerDisposed);
    }

    /// <summary>An elevated owner's event cannot be opened (ACCESS_DENIED): it is a foreign owner, not a failed stop.</summary>
    [Fact]
    public async Task Stop_AnOwnerThatCannotBeSignalledIsLeftAloneAsForeign()
    {
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18082] = [Entry(7, "PrivateNetRouting.App")];
        var channel = new FakeStopChannel { Throws = new UnauthorizedAccessException("Access to the path is denied.") };
        var kills = new List<int>();
        var supervisor = Make(
            new ForwardProxyConfig { Listen = "127.0.0.1:18082", WorkerStopWaitSeconds = 0 },
            new FakeProxyInstance(),
            ports,
            tcp,
            new FakeFinderById(),
            kill: kills.Add,
            channel: channel);

        await supervisor.StopAsync(); // does not throw

        Assert.Equal([18082], channel.Requested);
        Assert.Empty(kills);
        Assert.True(ports.Listening);
    }

    /// <summary>A stop request queued for a listener that a stop and a restart replaced must not take down the new one.</summary>
    [Fact]
    public async Task AStaleStopRequestDoesNotStopTheRestartedListener()
    {
        var inner = new FakeProxyInstance();
        var channel = new FakeStopChannel();
        var supervisor = Make(new ForwardProxyConfig(), inner, new FakePortProbe(), new FakeTcpTable(), new FakeFinderById(), channel: channel);
        await supervisor.StartAsync(CancellationToken.None);
        var staleHandler = channel.Handler!;
        await supervisor.StopAsync();
        await supervisor.StartAsync(CancellationToken.None);

        await staleHandler();

        Assert.True(inner.IsRunning);
        Assert.Equal(1, inner.StopCount);
    }

    /// <summary>A stop request and a start are serialized: the request waits for the running start to finish.</summary>
    [Fact]
    public async Task AStopRequestWaitsForARunningStart()
    {
        var inner = new FakeProxyInstance();
        var channel = new FakeStopChannel();
        var supervisor = Make(new ForwardProxyConfig(), inner, new FakePortProbe(), new FakeTcpTable(), new FakeFinderById(), channel: channel);
        await supervisor.StartAsync(CancellationToken.None);
        var handler = channel.Handler!;

        var stopGate = new TaskCompletionSource();
        inner.OnStop = () => stopGate.Task;
        var stop = supervisor.StopAsync(); // holds the lifecycle while the inner stop hangs
        var request = handler();
        await Task.Delay(100);
        Assert.False(request.IsCompleted);

        stopGate.SetResult();
        await stop;
        await request.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, inner.StopCount); // the request found the listener gone and did nothing
    }

    [Fact]
    public async Task NamedEventChannelDeliversARequestToTheListeningOwner()
    {
        var port = StopChannelPort.Next(); // not a real listener: the channel is keyed by number only
        var channel = new NamedEventProxyStopChannel();
        Assert.False(channel.Request(ProfileContext.Default, port)); // nobody listens yet
        Assert.False(channel.HasOwner(ProfileContext.Default, port));
        var requested = new TaskCompletionSource();
        using (channel.Listen(ProfileContext.Default, port, () =>
        {
            requested.TrySetResult();
            return Task.CompletedTask;
        }))
        {
            Assert.True(channel.HasOwner(ProfileContext.Default, port));
            Assert.False(channel.HasOwner(AppProfile.Resolve("codex"), port)); // another profile's name
            Assert.False(requested.Task.IsCompleted); // the probe signals nothing
            Assert.True(channel.Request(ProfileContext.Default, port));
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.False(channel.Request(ProfileContext.Default, port)); // the listening ended with the listener
    }

    [Fact]
    public async Task Stop_NamedProfileDoesNotSignalAnotherProfilesInProcessOwner()
    {
        var port = StopChannelPort.Next();
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[port] = [new TcpListenerEntry(IPAddress.Loopback, port, 7, "PrivateNetRouting.App")];
        var processes = new FakeFinderById { CommandLineById = { { 7, @"""C:\app\PrivateNetRouting.App.exe""" } } };
        var channel = new NamedEventProxyStopChannel();
        var foreignSignalled = false;
        using var foreign = channel.Listen(ProfileContext.Default, port, () =>
        {
            foreignSignalled = true;
            ports.Listening = false;
            return Task.CompletedTask;
        });
        var supervisor = Make(
            new ForwardProxyConfig { Listen = $"127.0.0.1:{port}", WorkerStopWaitSeconds = 0 },
            new FakeProxyInstance(),
            ports,
            tcp,
            processes,
            channel: channel,
            profile: AppProfile.Resolve("codex"));

        await supervisor.StopAsync();
        await Task.Delay(100);

        Assert.False(foreignSignalled);
        Assert.True(ports.Listening);
    }

    private sealed class FakeStopChannel : IProxyStopChannel
    {
        public List<int> Requested { get; } = [];

        public List<(string Profile, int Port)> Requests { get; } = [];

        public bool Answers { get; init; } = true;

        public Action? OnRequest { get; init; }

        public Func<Task>? Handler { get; private set; }

        public bool ListenerDisposed { get; private set; }

        public IDisposable Listen(ProfileContext profile, int port, Func<Task> onStopRequested)
        {
            Handler = onStopRequested;
            return new Disposer(this);
        }

        public Exception? Throws { get; init; }

        /// <summary>The profile whose in-process owner listens on the port; null - nobody.</summary>
        public string? OwnerProfile { get; init; }

        public bool HasOwner(ProfileContext profile, int port) => profile.Name == OwnerProfile;

        public bool Request(ProfileContext profile, int port)
        {
            Requested.Add(port);
            Requests.Add((profile.Name, port));
            OnRequest?.Invoke();
            if (Throws is not null)
            {
                throw Throws;
            }

            return Answers;
        }

        private sealed class Disposer(FakeStopChannel owner) : IDisposable
        {
            public void Dispose() => owner.ListenerDisposed = true;
        }
    }

    [Fact]
    public async Task Stop_LeavesForeignOwner_Alone()
    {
        // the GUI holds the port (no marker): chain shutdown does not kill it, only logs a warning
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18082] = [Entry(7, "PrivateNetRouting.App")];
        var processes = new FakeFinderById { CommandLineById = { { 7, @"""C:\app\PrivateNetRouting.App.exe""" } } };
        var kills = new List<int>();
        var supervisor = Make(
            new ForwardProxyConfig(),
            new FakeProxyInstance(),
            ports,
            tcp,
            processes,
            kill: kills.Add);

        await supervisor.StopAsync();

        Assert.Empty(kills);
        Assert.True(ports.Listening);
    }

    [Fact]
    public async Task Stop_NoOwners_IsNoop()
    {
        var inner = new FakeProxyInstance();
        var kills = new List<int>();
        var supervisor = Make(
            new ForwardProxyConfig(),
            inner,
            new FakePortProbe(),
            new FakeTcpTable(),
            new FakeFinderById(),
            kill: kills.Add);

        await supervisor.StopAsync();

        Assert.Empty(kills);
        Assert.Equal(0, inner.StopCount);
    }

    [Fact]
    public async Task Stop_WarnsWhenPortStaysBusy_AfterKill()
    {
        var ports = new FakePortProbe { Listening = true };
        var tcp = new FakeTcpTable();
        tcp.Listeners[18082] = [Entry(42, "pnr")];
        var processes = new FakeFinderById { CommandLineById = { { 42, @"""C:\app\pnr.exe"" --proxy-worker" } } };
        var supervisor = Make(
            new ForwardProxyConfig { WorkerStopWaitSeconds = 0 },
            new FakeProxyInstance(),
            ports,
            tcp,
            processes,
            kill: _ => { }); // the port is not released

        await supervisor.StopAsync(); // does not throw, only warns to the log

        Assert.True(ports.Listening);
    }

    [Fact]
    public void ListenerEndpoints_ComeFromTcpTable_WhenInnerIsStopped()
    {
        var tcp = new FakeTcpTable();
        tcp.Listeners[18082] = [Entry(42, "pnr"), Entry(42, "pnr", WslGateway)];
        var supervisor = Make(
            new ForwardProxyConfig { Listen = "127.0.0.1:18082" }, // pinned: the fake table has this port
            new FakeProxyInstance(),
            new FakePortProbe { Listening = true },
            tcp,
            new FakeFinderById());

        var endpoints = supervisor.ListenerEndpoints.OrderBy(endpoint => endpoint).ToList();

        Assert.Equal(["10.0.2.2:18082", "127.0.0.1:18082"], endpoints);
    }

    [Fact]
    public void ListenerEndpoints_ComeFromInner_WhileRunning()
    {
        var inner = new FakeProxyInstance { IsRunning = true, ListenerEndpoints = ["127.0.0.1:18082"] };
        var supervisor = Make(new ForwardProxyConfig(), inner, new FakePortProbe(), new FakeTcpTable(), new FakeFinderById());

        Assert.Equal(["127.0.0.1:18082"], supervisor.ListenerEndpoints);
    }
}
