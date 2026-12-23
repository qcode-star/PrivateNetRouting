using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Tests;

/// <summary>
/// Daemon liveness via named-pipe responsiveness (WMI cmdline of an elevated process
/// is invisible to a non-elevated reader — Windows 11 24H2+).
/// </summary>
public class SidecarDaemonTests
{
    [Fact]
    public void PipeProbeDetectsLiveServer()
    {
        var name = $"pnr-test-{Guid.NewGuid():N}";
        using var pipe = new AnsweringPipe(name);

        Assert.True(SidecarDaemon.ProbePipe($@"\\.\pipe\{name}", TimeSpan.FromSeconds(2)));
    }

    /// <summary>A pipe this user may not open still exists: the daemon is there, not gone.</summary>
    [Fact]
    public void PipeProbeCountsAForbiddenPipeAsAlive()
    {
        var name = $"pnr-test-denied-{Guid.NewGuid():N}";
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        using var server = NamedPipeServerStreamAcl.Create(
            name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);

        Assert.True(SidecarDaemon.ProbePipe($@"\\.\pipe\{name}", TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void PipeProbeFailsOnMissingServer() =>
        Assert.False(SidecarDaemon.ProbePipe($@"\\.\pipe\pnr-test-absent-{Guid.NewGuid():N}", TimeSpan.FromMilliseconds(200)));

    [Fact]
    public void PipeProbeRejectsNonPipePath() =>
        Assert.False(SidecarDaemon.ProbePipe(@"C:\somewhere\socket", TimeSpan.FromMilliseconds(200)));
}

/// <summary>The auto elevation rule: tailscale 1.104.1+ listens without elevation, older and unknown — not.</summary>
public class DaemonElevationDecisionTests
{
    [Theory]
    [InlineData("1.104.1", "1.104.1")]
    [InlineData("1.105.3", "1.105.3")]
    [InlineData("1.104.1-t7f4efe814-g8da26756c", "1.104.1")]
    [InlineData("  1.102.4  ", "1.102.4")]
    public void ParseVersionReadsTheHeadOfTheOutput(string line, string expected)
    {
        var parsed = TailscaleVersionProbe.ParseVersion(line);
        Assert.Equal(new Version(expected), parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a version")]
    [InlineData("1.104")]
    public void ParseVersionRejectsUnparsableLines(string? line) =>
        Assert.Null(TailscaleVersionProbe.ParseVersion(line));

    [Theory]
    [InlineData(null, true)]
    [InlineData("1.102.4", true)]
    [InlineData("1.104.0", true)]
    [InlineData("1.104.1", false)]
    [InlineData("1.105.0", false)]
    public void AutoModeElevatesOnlyBelowTheFixVersion(string? version, bool expected) =>
        Assert.Equal(expected, SidecarDaemon.VersionNeedsElevation(version is null ? null : new Version(version)));

    [Fact]
    public void MinNonElevatedVersionIsTheSddlFixRelease() =>
        Assert.Equal(new Version(1, 104, 1), SidecarDaemon.MinNonElevatedVersion);

    [Theory]
    [InlineData("auto", DaemonElevationMode.Auto)]
    [InlineData("never", DaemonElevationMode.Never)]
    [InlineData("always", DaemonElevationMode.Always)]
    [InlineData(" ALWAYS ", DaemonElevationMode.Always)]
    [InlineData("bogus", DaemonElevationMode.Auto)]
    [InlineData(null, DaemonElevationMode.Auto)]
    public void ElevationSettingIsNormalized(string? text, DaemonElevationMode expected) =>
        Assert.Equal(expected, DaemonElevationParser.Parse(text));
}

/// <summary>
/// The version probe's cache: a success sticks while the binary is unchanged, a failure is
/// retried after a short window with a single warning instead of sticking forever.
/// </summary>
public class TailscaleVersionProbeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pnr-version-probe-{Guid.NewGuid():N}");

    public TailscaleVersionProbeTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void AFailedProbeIsRetriedAfterTheFailureWindowAndWarnsOnce()
    {
        var time = new ManualTimeProvider();
        var logPath = Path.Combine(_dir, "probe.log");
        var calls = 0;
        var answers = new Queue<Version?>(new Version?[] { null, new Version(1, 104, 1) });
        using var log = new FileLog(logPath);
        var probe = new TailscaleVersionProbe(Path.Combine(_dir, "missing.exe"), time, log, () =>
        {
            calls++;
            return answers.Dequeue();
        });

        Assert.Null(probe.GetVersion());
        Assert.Null(probe.GetVersion()); // the failure is cached, not re-probed on every call
        Assert.Equal(1, calls);
        Assert.Contains("probe failed", File.ReadAllText(logPath));
        Assert.Equal(1, File.ReadAllLines(logPath).Count(line => line.Contains("probe failed")));

        time.Advance(TailscaleVersionProbe.FailureRetryInterval + TimeSpan.FromSeconds(1));
        Assert.Equal(new Version(1, 104, 1), probe.GetVersion());
        Assert.Equal(2, calls);

        time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(new Version(1, 104, 1), probe.GetVersion()); // a success stays cached
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ASuccessfulProbeIsRepeatedWhenTheBinaryChanges()
    {
        var binary = Path.Combine(_dir, "tailscaled.exe");
        File.WriteAllText(binary, "stub");
        var time = new ManualTimeProvider();
        var calls = 0;
        var probe = new TailscaleVersionProbe(binary, time, null, () =>
        {
            calls++;
            return calls == 1 ? new Version(1, 102, 4) : new Version(1, 104, 1);
        });

        Assert.Equal(new Version(1, 102, 4), probe.GetVersion());
        time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(new Version(1, 102, 4), probe.GetVersion());
        Assert.Equal(1, calls);

        File.SetLastWriteTimeUtc(binary, File.GetLastWriteTimeUtc(binary).AddMinutes(1));
        Assert.Equal(new Version(1, 104, 1), probe.GetVersion());
        Assert.Equal(2, calls);
    }
}

/// <summary>
/// The daemon and keeper start through cmd.exe with values from the user-writable config: a value
/// that could close the argument and append a command must be refused before the line is built.
/// </summary>
public class TailscaleCommandLineTests
{
    private static ChainTailscaleConfig ValidConfig() => new()
    {
        TailscaledPath = @"C:\Program Files\Tailscale\tailscaled.exe",
        CliPath = @"C:\Program Files\Tailscale\tailscale.exe",
        StateDir = @"C:\ProgramData\pnr-test\sidecar",
        Socket = @"\\.\pipe\pnr-sidecar",
        SocksListen = "127.0.0.1:18083",
        HttpListen = "127.0.0.1:18082",
    };

    [Theory]
    [InlineData(@"\\.\pipe\pnr-sidecar", true)]
    [InlineData(@"\\.\pipe\pnr-sidecar.v2_a-b", true)]
    [InlineData(@"\\.\pipe\", false)]
    [InlineData(@"\\.\pipe\has space", false)]
    [InlineData(@"\\.\pipe\x"" & echo pwned", false)]
    [InlineData(@"C:\somewhere\socket", false)]
    [InlineData(@"\\server\share\socket", false)]
    public void SocketMustBeALocalNamedPipe(string socket, bool valid) =>
        Assert.Equal(valid, CommandLineSafety.IsValidPipePath(socket));

    [Fact]
    public void DaemonLineRefusesAValueThatWouldBreakOutOfItsArgument()
    {
        var config = ValidConfig();
        config.Socket = @"\\.\pipe\x"" & echo pwned";

        var error = Assert.Throws<InvalidDataException>(() => SidecarDaemon.BuildStartCommandLine(config, devMode: true));

        Assert.Contains("chain.tailscale.socket", error.Message);
    }

    [Fact]
    public void KeeperLineRefusesAValueThatWouldBreakOutOfItsArgument()
    {
        var config = ValidConfig();
        config.CliPath = @"C:\tools\"" & echo pwned\tailscale.exe";

        var error = Assert.Throws<InvalidDataException>(() => SidecarKeeper.BuildStartCommandLine(config));

        Assert.Contains("chain.tailscale.cliPath", error.Message);
    }

    [Fact]
    public void DaemonLineStillQuotesPathsWithSpaces()
    {
        var config = ValidConfig();
        config.StateDir = @"C:\Program Data\pnr sidecar";

        var line = SidecarDaemon.BuildStartCommandLine(config, devMode: true);

        // every argument is one quoted token: cmd never re-interprets anything inside it
        Assert.Contains(@"""--statedir=C:\Program Data\pnr sidecar""", line);
        Assert.Contains(@"""--socket=\\.\pipe\pnr-sidecar""", line);
        Assert.DoesNotContain("\"\"", line);
    }

    [Fact]
    public void DaemonLineDoesNotLetATrailingBackslashEscapeTheStatedirQuote()
    {
        var config = ValidConfig();
        config.StateDir = @"C:\ProgramData\pnr-test\sidecar\";

        var line = SidecarDaemon.BuildStartCommandLine(config, devMode: true);

        Assert.Contains(@"""--statedir=C:\ProgramData\pnr-test\sidecar""", line);
        Assert.DoesNotContain(@"sidecar\""", line);
    }

    [Fact]
    public void KeeperLineCarriesTheSocketAsOneQuotedArgument()
    {
        var line = SidecarKeeper.BuildStartCommandLine(ValidConfig());

        Assert.Contains(@"""--socket=\\.\pipe\pnr-sidecar""", line);
        Assert.EndsWith("debug watch-ipn", line);
    }
}

/// <summary>
/// A stop decides the daemon's death by its pipe, never by the port: a foreign process holding
/// the daemon port is a warning, not a stop failure.
/// </summary>
public class DaemonStopTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pnr-daemon-{Guid.NewGuid():N}");

    public DaemonStopTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static ChainTailscaleConfig Config() => new()
    {
        TailscaledPath = @"C:\Program Files\Tailscale\tailscaled.exe",
        CliPath = @"C:\Program Files\Tailscale\tailscale.exe",
        StateDir = @"C:\ProgramData\pnr-test\sidecar",
        Socket = @"\\.\pipe\pnr-test-sidecar",
        SocksListen = "127.0.0.1:18083",
        HttpListen = "127.0.0.1:18082",
        Elevation = "never",
    };

    /// <summary>
    /// The elevated stop of an already stopped chain: no daemon answers on the pipe, so there is
    /// nothing to stop and no UAC prompt (a declined one would fail a stop of a stopped chain).
    /// </summary>
    [Fact]
    public async Task AnElevatedStopWithADeadPipeAsksNoElevation()
    {
        var config = Config();
        config.Elevation = "always";
        config.Socket = $@"\\.\pipe\pnr-test-{Guid.NewGuid():N}"; // nobody listens
        var elevatedRuns = 0;
        using var log = new FileLog(Path.Combine(_dir, "daemon.log"));
        var daemon = new SidecarDaemon(
            config,
            new FakePortProbe(),
            new FakeFinderByName(),
            log,
            new ElevatedRunner(config, log, elevatedBypass: true, executor: (_, _) =>
            {
                elevatedRuns++;
                return 1; // a declined UAC
            }),
            new FakeVersionProbe());

        await daemon.KillAsync(CancellationToken.None);

        Assert.Equal(0, elevatedRuns);
    }

    [Fact]
    public async Task AnElevatedStopWithALivePipeGoesThroughElevation()
    {
        var name = $"pnr-test-{Guid.NewGuid():N}";
        var config = Config();
        config.Elevation = "always";
        config.Socket = $@"\\.\pipe\{name}";
        using var pipe = new AnsweringPipe(name);
        var elevatedRuns = 0;
        using var log = new FileLog(Path.Combine(_dir, "daemon.log"));
        var daemon = new SidecarDaemon(
            config,
            new FakePortProbe(),
            new FakeFinderByName(),
            log,
            new ElevatedRunner(config, log, elevatedBypass: true, executor: (_, _) =>
            {
                elevatedRuns++;
                pipe.Dispose(); // the elevated stop made the pipe go silent
                return 0;
            }),
            new FakeVersionProbe());

        await daemon.KillAsync(CancellationToken.None);

        Assert.Equal(1, elevatedRuns);
    }

    [Fact]
    public async Task AnElevatedStopWhosePipeStillAnswersFails()
    {
        var name = $"pnr-test-{Guid.NewGuid():N}";
        var config = Config();
        config.Elevation = "always";
        config.Socket = $@"\\.\pipe\{name}";
        using var pipe = new AnsweringPipe(name);
        using var log = new FileLog(Path.Combine(_dir, "daemon.log"));
        var daemon = new SidecarDaemon(
            config,
            new FakePortProbe(),
            new FakeFinderByName(),
            log,
            new ElevatedRunner(config, log, elevatedBypass: true, executor: (_, _) => 0),
            new FakeVersionProbe());

        var error = await Assert.ThrowsAsync<IOException>(() => daemon.KillAsync(CancellationToken.None));

        Assert.Contains("still alive", error.Message);
    }

    /// <summary>
    /// The start line carries the statedir without its trailing separator: the search for our own
    /// daemon must use that same spelling, or a started daemon could never be stopped.
    /// </summary>
    [Fact]
    public async Task ADaemonOfAStateDirWithATrailingSeparatorIsFoundByTheStop()
    {
        var config = Config();
        config.StateDir += @"\";
        config.Socket = $@"\\.\pipe\pnr-test-{Guid.NewGuid():N}";
        using var child = StartIdleChild();
        try
        {
            var finder = new FakeFinderByName();
            finder.ByName["tailscaled.exe"] = [new FoundProcess(child.Id, SidecarDaemon.BuildStartCommandLine(config, devMode: true))];
            using var log = new FileLog(Path.Combine(_dir, "daemon.log"));
            var daemon = new SidecarDaemon(
                config,
                new FakePortProbe(),
                finder,
                log,
                new ElevatedRunner(config, log, elevatedBypass: true, executor: (_, _) => 0),
                new FakeVersionProbe());

            await daemon.KillAsync(CancellationToken.None);

            Assert.True(child.WaitForExit(5000));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }
        }
    }

    /// <summary>A harmless process of our own that a test may kill in place of a daemon.</summary>
    private static System.Diagnostics.Process StartIdleChild() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;

    /// <summary>
    /// A daemon that lost its pipe while still holding its port is ours, not a foreign listener:
    /// the start kills our hung processes before judging the port.
    /// </summary>
    [Fact]
    public async Task AHungDaemonThatLostItsPipeIsKilledBeforeTheStart()
    {
        using var child = StartIdleChild();
        try
        {
            Assert.False(child.HasExited); // a live hung process for the duration of the check
            var config = Config();
            config.Socket = $@"\\.\pipe\pnr-test-{Guid.NewGuid():N}"; // no pipe server: IsProcessAlive false
            var finder = new FakeFinderByName();
            finder.ByName["tailscaled.exe"] = [new FoundProcess(child.Id, $@"tailscaled.exe ""--statedir={config.StateDir}""")];
            var ports = new FakePortProbe { Listening = true }; // the hung daemon still holds its port
            using var log = new FileLog(Path.Combine(_dir, "daemon.log"));
            var daemon = new SidecarDaemon(
                config,
                ports,
                finder,
                log,
                new ElevatedRunner(config, log, elevatedBypass: true, executor: (_, _) => 0),
                new FakeVersionProbe());

            var error = await Assert.ThrowsAsync<IOException>(() => daemon.EnsureStartedAsync(null, CancellationToken.None));

            Assert.Contains("foreign process", error.Message);
            Assert.True(child.WaitForExit(5000)); // our hung process was killed before the port was judged
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }
        }
    }

    [Fact]
    public async Task AForeignListenerOnTheDaemonPortIsAWarnNotAStopFailure()
    {
        var config = Config();
        var ports = new FakePortProbe { Listening = true }; // a foreign process on the daemon port
        using var log = new FileLog(Path.Combine(_dir, "daemon.log"));
        var daemon = new SidecarDaemon(
            config,
            ports,
            new FakeFinderByName(), // nothing of ours found, nothing killed
            log,
            new ElevatedRunner(config, log, elevatedBypass: true, executor: (_, _) => 0),
            new FakeVersionProbe());

        await daemon.KillAsync(CancellationToken.None); // must not throw

        Assert.Contains("foreign process", File.ReadAllText(Path.Combine(_dir, "daemon.log")));
    }

    [Fact]
    public async Task ARespondingPipeAfterTheKillFailsTheStop()
    {
        var name = $"pnr-test-{Guid.NewGuid():N}";
        var config = Config();
        config.Socket = $@"\\.\pipe\{name}";
        using var pipe = new AnsweringPipe(name);
        var ports = new FakePortProbe();
        using var log = new FileLog(Path.Combine(_dir, "daemon.log"));
        var daemon = new SidecarDaemon(
            config,
            ports,
            new FakeFinderByName(),
            log,
            new ElevatedRunner(config, log, elevatedBypass: true, executor: (_, _) => 0),
            new FakeVersionProbe());

        await Assert.ThrowsAsync<IOException>(() => daemon.KillAsync(CancellationToken.None));
    }

    private sealed class FakeVersionProbe : ITailscaleVersionProbe
    {
        public Version? GetVersion() => new(1, 104, 1);
    }
}

/// <summary>The keeper's stop is confirmed: a survivor is a failure, a quiet kill is a success.</summary>
public class KeeperStopTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pnr-keeper-{Guid.NewGuid():N}");

    public KeeperStopTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task AKeeperStillListedAfterTheKillFailsTheStop()
    {
        var finder = new FakeFinderByName();
        finder.ByName["tailscale.exe"] =
        [
            new FoundProcess(999_999, @"tailscale.exe ""--socket=\\.\pipe\pnr-test-sidecar"" debug watch-ipn"),
        ];
        using var log = new FileLog(Path.Combine(_dir, "keeper.log"));
        var keeper = new SidecarKeeper(
            new ChainTailscaleConfig { Socket = @"\\.\pipe\pnr-test-sidecar" },
            finder,
            log,
            TimeSpan.FromMilliseconds(400));

        var error = await Assert.ThrowsAsync<IOException>(() => keeper.KillAsync(CancellationToken.None));

        Assert.Contains("still running", error.Message);
    }

    [Fact]
    public async Task ADeadKeeperFinishesTheKill()
    {
        using var log = new FileLog(Path.Combine(_dir, "keeper.log"));
        var keeper = new SidecarKeeper(
            new ChainTailscaleConfig { Socket = @"\\.\pipe\pnr-test-sidecar" },
            new FakeFinderByName(),
            log,
            TimeSpan.FromMilliseconds(400));

        await keeper.KillAsync(CancellationToken.None); // nothing listed: no throw
    }
}
