using PrivateNetRouting.Core.SystemOps;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Updater;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.Tests;

/// <summary>The Codex Linux CLI inside WSL: version probes, the release manifest, the package
/// unpack and the distro install.</summary>
public class CodexWslTests : IDisposable
{
    private static readonly string Target = "x86_64-unknown-linux-musl";

    private readonly string _logPath = Path.Combine(Path.GetTempPath(), $"pnr-codex-wsl-{Guid.NewGuid():N}.log");
    private readonly string _cacheDir = Path.Combine(Path.GetTempPath(), $"pnr-codex-wsl-cache-{Guid.NewGuid():N}");
    private readonly FileLog _log;

    public CodexWslTests()
    {
        _log = new FileLog(_logPath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_cacheDir))
            {
                Directory.Delete(_cacheDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // the test temp directory is best effort
        }
    }

    // --- parsing ---

    [Theory]
    [InlineData("codex-cli 0.177.1", "0.177.1")]
    [InlineData("codex-cli 0.171.0-alpha.13.2\n", "0.171.0-alpha.13.2")]
    [InlineData("warning: something\ncodex-cli 0.177.1\n", "0.177.1")]
    [InlineData("0.177.1", "0.177.1")]
    [InlineData("PNR-NOCODEX", null)]
    [InlineData("", null)]
    public void CliBannerParsed(string output, string? expected)
    {
        Assert.Equal(expected, CodexWslUpdater.ParseVersion(output));
    }

    [Theory]
    [InlineData("x86_64", "x86_64-unknown-linux-musl")]
    [InlineData("amd64", "x86_64-unknown-linux-musl")]
    [InlineData("aarch64", "aarch64-unknown-linux-musl")]
    [InlineData("arm64", "aarch64-unknown-linux-musl")]
    [InlineData("riscv64", null)]
    public void ArchitecturesMapToReleaseTargets(string arch, string? expected)
    {
        Assert.Equal(expected, CodexWslUpdater.TargetForArch(arch));
    }

    [Fact]
    public void ReleaseManifestDigestNeedsTheTagAndTheAsset()
    {
        const string file = "codex-package-x86_64-unknown-linux-musl.tar.gz";
        var json = ManifestJson("0.177.1", file, "abc123");

        Assert.Equal("abc123", CodexWslUpdater.FindPackageDigest(json, "0.177.1", file));
        // a manifest of another version (a misdirected release page) is not trusted
        Assert.Null(CodexWslUpdater.FindPackageDigest(json, "0.178.0", file));
        Assert.Null(CodexWslUpdater.FindPackageDigest(json, "0.177.1", "codex-package-aarch64-unknown-linux-musl.tar.gz"));
        // non-string fields are a wrong-shaped manifest, not an exception
        Assert.Null(CodexWslUpdater.FindPackageDigest("""{"tag_name": 1, "assets": []}""", "0.177.1", file));
        Assert.Null(CodexWslUpdater.FindPackageDigest(
            """{"tag_name":"rust-v0.177.1","assets":[{"name":"codex-package-x86_64-unknown-linux-musl.tar.gz","digest":123}]}""",
            "0.177.1",
            file));
        // a stub page instead of the manifest is not JSON at all
        Assert.Null(CodexWslUpdater.FindPackageDigest("<html>sign in</html>", "0.177.1", file));
    }

    [Fact]
    public async Task AFailedDownloadLeavesNoPartFilesInTheCache()
    {
        var package = BuildPackage("0.177.1", Target);
        var http = new HttpClient(new MismatchedDigestHandler(package));
        var wsl = new FakeWsl { DistroVersion = "0.171.0-alpha.13.2" };
        var updater = CreateUpdater(http, wsl, windowsVersion: "0.177.1");

        await Assert.ThrowsAsync<IOException>(() =>
            updater.UpdateAsync(null, chainProgress: null, CancellationToken.None));

        Assert.Empty(Directory.Exists(_cacheDir)
            ? Directory.GetFiles(_cacheDir, "*.part", SearchOption.AllDirectories)
            : []);
    }

    /// <summary>The distro script must survive a CRLF checkout: bash dies on a CR while wsl.exe
    /// still reports success.</summary>
    [Fact]
    public void InstallScriptIsLfOnlyAndSwitchesCurrent()
    {
        var script = CodexWslUpdater.BuildInstallScript(
            ".local/share/codex/desktop-cli/public",
            @"C:\Temp\pnr stage\it's here",
            "runtime-00000000-0000-0000-0000-000000000000");

        Assert.DoesNotContain('\r', script);
        Assert.Contains("wslpath -u 'C:\\Temp\\pnr stage\\it'\\''s here'", script);
        Assert.Contains("root=\"$HOME/.local/share/codex/desktop-cli/public\"", script);
        Assert.Contains("/runtime-00000000-0000-0000-0000-000000000000", script);
        Assert.Contains("mv -Tf -- \"$install_dir/current\" \"$root/current\"", script);
        // the cleanup runs after the switch: its failure must not report a failed install
        Assert.Contains("while IFS= read -r old; do rm -rf -- \"$old\"; done || true\n", script);
        Assert.DoesNotContain("xargs", script); // spaces in the runtime root must survive the cleanup
        Assert.Contains("chmod 755", script);
        Assert.Contains("printf 'PNR-OK %s\\n'", script);
        // the new runtime is proven to start before `current` switches; a failure keeps the old one
        var versionCheck = script.IndexOf("version=$(\"$install_dir/codex\" --version)", StringComparison.Ordinal);
        var switchCurrent = script.IndexOf("mv -Tf -- \"$install_dir/current\" \"$root/current\"", StringComparison.Ordinal);
        var clearTrap = script.IndexOf("trap - EXIT", StringComparison.Ordinal);
        Assert.True(versionCheck >= 0 && versionCheck < switchCurrent);
        Assert.True(clearTrap > switchCurrent);
        Assert.Contains("if [ -z \"$version\" ]; then", script);
    }

    [Fact]
    public async Task UpdateFailsWhenTheWindowsCliCannotBeReadAfterTheInstall()
    {
        var package = BuildPackage("0.177.1", Target);
        var http = new HttpClient(new ReleaseHandler(package, "0.177.1", Target));
        var wsl = new FakeWsl { DistroVersion = "0.171.0-alpha.13.2" };
        var updater = new CodexWslUpdater(
            CreateConfig(),
            new FakeAppxSource { Installed = Package() },
            new FakeWindowsCli("0.177.1", null),
            wsl,
            http,
            new FakeChain(),
            _ => Task.FromResult(true),
            _log);

        var error = await Assert.ThrowsAsync<IOException>(() =>
            updater.UpdateAsync(null, chainProgress: null, CancellationToken.None));

        Assert.Contains("cannot read the CLI version", error.Message);
    }

    [Fact]
    public async Task UpdateFailsWhenADistroStoppedDuringTheInstall()
    {
        var package = BuildPackage("0.177.1", Target);
        var http = new HttpClient(new ReleaseHandler(package, "0.177.1", Target));
        var wsl = new FakeWsl
        {
            DistroVersion = "0.171.0-alpha.13.2",
            RunningAfterInstall = "",
        };
        var updater = CreateUpdater(http, wsl, windowsVersion: "0.177.1");

        var error = await Assert.ThrowsAsync<IOException>(() =>
            updater.UpdateAsync(null, chainProgress: null, CancellationToken.None));

        Assert.Contains("stopped during the update", error.Message);
    }

    [Fact]
    public async Task AManifestTimeoutIsReportedAsTheManifestTimeoutNotTheWholeUpdateTimeout()
    {
        var wsl = new FakeWsl { DistroVersion = "0.171.0-alpha.13.2" };
        var updater = CreateUpdater(
            new HttpClient(new SlowManifestHandler()), wsl, windowsVersion: "0.177.1", manifestTimeout: TimeSpan.FromMilliseconds(50));

        var error = await Assert.ThrowsAsync<IOException>(() =>
            updater.UpdateAsync(null, chainProgress: null, CancellationToken.None));

        Assert.Contains("release manifest", error.Message);
        Assert.DoesNotContain("did not finish within", error.Message);
    }

    [Fact]
    public async Task WindowsCliStartFailureReturnsNullInsteadOfThrowing()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"pnr-codex-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(directory, "codex.exe"), [1, 2, 3, 4]);
            var cli = new WindowsCodexCli(new CodexWslConfig { WindowsCliPath = "codex.exe" });

            var version = await cli.ReadVersionAsync(Package() with { InstallLocation = directory }, CancellationToken.None);

            Assert.Null(version);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // --- update ---

    [Fact]
    public async Task UpdateHandsTheRaisedLinksRecordToTheChainBringUp()
    {
        var package = BuildPackage("0.177.1", Target);
        var chain = new FakeChain();
        var alive = false;
        chain.OnEnsure = () => alive = true;
        var updater = new CodexWslUpdater(
            CreateConfig(),
            new FakeAppxSource { Installed = Package() },
            new FakeWindowsCli("0.177.1"),
            new FakeWsl { DistroVersion = "0.171.0-alpha.13.2" },
            new HttpClient(new ReleaseHandler(package, "0.177.1", Target)),
            chain,
            _ => Task.FromResult(alive),
            _log);
        var raised = new ChainRaisedLinks();

        await updater.UpdateAsync(null, chainProgress: null, CancellationToken.None, raised: raised);

        Assert.Same(raised, chain.RaisedSeen);
        Assert.True(raised.BroughtUp);
    }

    [Fact]
    public async Task UpdateInstallsTheWindowsCliVersionIntoTheRunningDistro()
    {
        var package = BuildPackage("0.177.1", Target);
        var http = new HttpClient(new ReleaseHandler(package, "0.177.1", Target));
        var wsl = new FakeWsl { DistroVersion = "0.171.0-alpha.13.2" };
        var updater = CreateUpdater(http, wsl, windowsVersion: "0.177.1");

        var progress = new SyncProgress<UpdateProgress>();
        var result = await updater.UpdateAsync(progress, chainProgress: null, CancellationToken.None);

        Assert.Equal("0.177.1", result.WindowsVersion);
        var after = Assert.Single(result.After);
        Assert.Equal("0.177.1", after.Version);
        Assert.True(after.Matches(result.WindowsVersion));
        // the install script ran once, with the package stage converted through /mnt
        var script = Assert.Single(wsl.InstallScripts);
        Assert.Contains("cp -- \"$stage/bin/codex\" \"$install_dir/codex\"", script);
        Assert.Contains(progress.Items, p => p.Phase == UpdatePhase.Download);
        Assert.Contains(progress.Items, p => p.Phase == UpdatePhase.Install);
        var cached = Path.Combine(_cacheDir, "0.177.1", $"codex-package-{Target}.tar.gz");
        Assert.True(File.Exists(cached));
        Assert.Equal(Sha256(package) + "\n", File.ReadAllText(cached + ".sha256"));
    }

    [Fact]
    public async Task UpdateIsANoOpWhenTheRuntimesMatch()
    {
        var package = BuildPackage("0.177.1", Target);
        var http = new HttpClient(new ReleaseHandler(package, "0.177.1", Target));
        var wsl = new FakeWsl { DistroVersion = "0.177.1" };
        var updater = CreateUpdater(http, wsl, windowsVersion: "0.177.1");

        var result = await updater.UpdateAsync(null, chainProgress: null, CancellationToken.None);

        Assert.Empty(wsl.InstallScripts);
        Assert.Single(result.After);
        Assert.True(result.After[0].Matches(result.WindowsVersion));
    }

    [Fact]
    public async Task UpdateRefusesWhenNoConfiguredDistroIsRunning()
    {
        var package = BuildPackage("0.177.1", Target);
        var http = new HttpClient(new ReleaseHandler(package, "0.177.1", Target));
        var wsl = new FakeWsl { Running = "" };
        var updater = CreateUpdater(http, wsl, windowsVersion: "0.177.1");

        var ex = await Assert.ThrowsAsync<IOException>(() =>
            updater.UpdateAsync(null, chainProgress: null, CancellationToken.None));

        Assert.Contains("no configured WSL distro is running", ex.Message);
    }

    [Fact]
    public async Task WindowsCliWithoutVersionFailsTheStatus()
    {
        var package = BuildPackage("0.177.1", Target);
        var http = new HttpClient(new ReleaseHandler(package, "0.177.1", Target));
        var wsl = new FakeWsl();
        var updater = CreateUpdater(http, wsl, windowsVersion: null);

        var status = await updater.CheckAsync(CancellationToken.None);

        Assert.Null(status.WindowsVersion);
        Assert.False(status.NeedsUpdate);
        Assert.NotNull(status.Detail);
    }

    [Fact]
    public async Task StatusLabelsStoppedDistrosAndCountsOnlyRunningOnes()
    {
        var package = BuildPackage("0.177.1", Target);
        var http = new HttpClient(new ReleaseHandler(package, "0.177.1", Target));
        var wsl = new FakeWsl { Running = "debian-12\n" };
        var config = CreateConfig();
        config.Wsl.Distros.Add(new WslDistroConfig { Name = "other", User = "test" });
        var updater = new CodexWslUpdater(
            config,
            new FakeAppxSource { Installed = Package() },
            new FakeWindowsCli("0.177.1"),
            wsl,
            http,
            new FakeChain(),
            _ => Task.FromResult(true),
            _log);

        var status = await updater.CheckAsync(CancellationToken.None);

        Assert.True(status.NeedsUpdate); // the running debian-12 is not provisioned
        var stopped = status.Distros.Single(d => d.Distro == "other");
        Assert.False(stopped.Running);
        Assert.True(status.Distros.Single(d => d.Distro == "debian-12").Running);
    }

    [Theory]
    [InlineData("1.0", "current", true)]
    [InlineData("1.0", "current,stopped", true)]
    [InlineData("1.0", "", false)]
    [InlineData("1.0", "stopped", false)]
    [InlineData("1.0", "current,stale", false)]
    [InlineData("1.0", "current,missing", false)]
    [InlineData("1.0", "current,unreadable", false)]
    [InlineData(null, "current", false)]
    public void StatusIsUpToDateOnlyWhenARunningRuntimeWasCheckedAndNoneIsBehind(
        string? windowsVersion, string distros, bool expected)
    {
        var states = distros.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(kind => kind switch
        {
            "current" => new CodexWslDistroStatus(kind, "1.0", Running: true),
            "stale" => new CodexWslDistroStatus(kind, "0.9", Running: true),
            "missing" => new CodexWslDistroStatus(kind, null, Running: true),
            "unreadable" => new CodexWslDistroStatus(kind, null, Running: true, "probe failed"),
            _ => new CodexWslDistroStatus(kind, null, Running: false),
        }).ToList();

        Assert.Equal(expected, new CodexWslStatus(windowsVersion, states).UpToDate);
    }

    [Fact]
    public async Task StatusWithoutThePackageReportsTheReason()
    {
        var http = new HttpClient(new ReleaseHandler([], "0.177.1", Target));
        var updater = new CodexWslUpdater(
            CreateConfig(),
            new FakeAppxSource(),
            new FakeWindowsCli("0.177.1"),
            new FakeWsl(),
            http,
            new FakeChain(),
            _ => Task.FromResult(true),
            _log);

        var status = await updater.CheckAsync(CancellationToken.None);

        Assert.Null(status.WindowsVersion);
        Assert.Contains("not installed", status.Detail);
    }

    [Fact]
    public async Task AHungDistroFailsItsProbeAndLeavesTheOthers()
    {
        var config = CreateConfig();
        config.Wsl.Distros.Add(new WslDistroConfig { Name = "other", User = "test" });
        var wsl = new FakeWsl { Running = "debian-12\nother\n", HungDistro = "other" };
        var updater = CreateProbingUpdater(config, wsl, TimeSpan.FromMilliseconds(200));

        var status = await updater.CheckAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        var hung = status.Distros.Single(d => d.Distro == "other");
        Assert.Null(hung.Version);
        Assert.Contains("did not answer", hung.Detail);
        Assert.Equal("0.171.0", status.Distros.Single(d => d.Distro == "debian-12").Version);
    }

    [Fact]
    public async Task AHungDistroListingFailsTheCheck()
    {
        var updater = CreateProbingUpdater(CreateConfig(), new FakeWsl { HungList = true }, TimeSpan.FromMilliseconds(200));

        var error = await Assert.ThrowsAsync<IOException>(
            () => updater.CheckAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Contains("did not answer", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingAHungProbeIsNotReportedAsATimeout(bool hungList)
    {
        var wsl = new FakeWsl { HungList = hungList, HungDistro = hungList ? null : "debian-12" };
        var updater = CreateProbingUpdater(CreateConfig(), wsl, TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => updater.CheckAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // --- a distro whose version cannot be read ---

    [Fact]
    public async Task AFailedVersionProbeIsReportedNotCountedAsStale()
    {
        var wsl = new FakeWsl { BrokenDistro = "debian-12" };
        var updater = CreateProbingUpdater(CreateConfig(), wsl, TimeSpan.FromSeconds(30));

        var status = await updater.CheckAsync(CancellationToken.None);

        var broken = Assert.Single(status.Distros);
        Assert.Null(broken.Version);
        Assert.Contains("exit 1", broken.Detail);
        Assert.Contains("cannot attach the disk", broken.Detail);
        Assert.False(status.NeedsUpdate);
        Assert.Empty(status.StaleRunning);
        Assert.Equal(broken, Assert.Single(status.Unreadable));
    }

    [Fact]
    public async Task AProbeThatPrintsNoVersionIsAFailedProbe()
    {
        var wsl = new FakeWsl { DistroVersion = "garbage" };
        var updater = CreateProbingUpdater(CreateConfig(), wsl, TimeSpan.FromSeconds(30));

        var status = await updater.CheckAsync(CancellationToken.None);

        Assert.NotNull(Assert.Single(status.Distros).Detail);
        Assert.False(status.NeedsUpdate);
    }

    [Fact]
    public async Task UpdateDoesNotCallAnUnreadableDistroUpToDate()
    {
        var wsl = new FakeWsl { BrokenDistro = "debian-12" };
        var updater = CreateUpdater(
            new HttpClient(new ReleaseHandler([], "0.177.1", Target)), wsl, windowsVersion: "0.177.1");

        var error = await Assert.ThrowsAsync<IOException>(
            () => updater.UpdateAsync(null, chainProgress: null, CancellationToken.None));

        Assert.Contains("cannot attach the disk", error.Message);
        Assert.Empty(wsl.InstallScripts);
    }

    [Fact]
    public async Task UpdateSkipsAnUnreadableDistroAndUpdatesTheOthers()
    {
        var config = CreateConfig();
        config.Wsl.Distros.Add(new WslDistroConfig { Name = "other", User = "test" });
        var wsl = new FakeWsl { Running = "debian-12\nother\n", BrokenDistro = "other" };
        var http = new HttpClient(new ReleaseHandler(BuildPackage("0.177.1", Target), "0.177.1", Target));
        var updater = new CodexWslUpdater(
            config,
            new FakeAppxSource { Installed = Package() },
            new FakeWindowsCli("0.177.1"),
            wsl,
            http,
            new FakeChain(),
            _ => Task.FromResult(true),
            _log);

        var result = await updater.UpdateAsync(null, chainProgress: null, CancellationToken.None);

        Assert.Single(wsl.InstallScripts);
        Assert.NotNull(result.After.Single(d => d.Distro == "other").Detail);
    }

    [Fact]
    public async Task UpdateOfANamedUnreadableDistroReinstallsIt()
    {
        // the reinstall is the repair of a runtime that no longer starts
        var wsl = new FakeWsl { BrokenDistro = "debian-12", InstallRepairs = true };
        var http = new HttpClient(new ReleaseHandler(BuildPackage("0.177.1", Target), "0.177.1", Target));
        var updater = CreateUpdater(http, wsl, windowsVersion: "0.177.1");

        await updater.UpdateAsync(null, chainProgress: null, CancellationToken.None, "debian-12");

        Assert.Single(wsl.InstallScripts);
    }

    // --- the cache directory ---

    [Fact]
    public async Task UpdateLeavesNeitherAStageNorALockInTheCache()
    {
        var http = new HttpClient(new ReleaseHandler(BuildPackage("0.177.1", Target), "0.177.1", Target));
        var updater = CreateUpdater(http, new FakeWsl { DistroVersion = "0.171.0" }, windowsVersion: "0.177.1");

        await updater.UpdateAsync(null, chainProgress: null, CancellationToken.None);

        var version = Path.Combine(_cacheDir, "0.177.1");
        Assert.Empty(Directory.GetDirectories(version));
        Assert.Empty(Directory.GetFiles(version, "*.lock"));
    }

    [Fact]
    public async Task ASuccessfulUpdateRemovesTheCacheOfOtherVersions()
    {
        var http = new HttpClient(new ReleaseHandler(BuildPackage("0.177.1", Target), "0.177.1", Target));
        var updater = CreateUpdater(http, new FakeWsl { DistroVersion = "0.171.0" }, windowsVersion: "0.177.1");
        string Cached(string directory)
        {
            var path = Path.Combine(_cacheDir, directory);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "package.tar.gz"), "x");
            return path;
        }

        var previous = Cached("0.171.0-alpha.13.2");
        var downloading = Cached("0.172.0");
        var installing = Cached("0.173.0");
        Directory.CreateDirectory(Path.Combine(installing, $"{Target}-stage-live"));
        var foreign = Cached("notes");
        using var held = await FileLock.AcquireAsync(Path.Combine(downloading, "package.tar.gz"), TimeSpan.Zero, CancellationToken.None);

        await updater.UpdateAsync(null, chainProgress: null, CancellationToken.None);

        Assert.False(Directory.Exists(previous));
        Assert.True(File.Exists(Path.Combine(downloading, "package.tar.gz")));
        Assert.True(Directory.Exists(installing));
        Assert.True(Directory.Exists(foreign));
        Assert.True(Directory.Exists(Path.Combine(_cacheDir, "0.177.1")));
    }

    [Fact]
    public async Task APackageFailingItsVerificationLeavesNoStage()
    {
        // the archive is intact, but describes another version
        var http = new HttpClient(new ReleaseHandler(BuildPackage("0.176.0", Target), "0.177.1", Target));
        var updater = CreateUpdater(http, new FakeWsl { DistroVersion = "0.171.0" }, windowsVersion: "0.177.1");

        await Assert.ThrowsAnyAsync<IOException>(
            () => updater.UpdateAsync(null, chainProgress: null, CancellationToken.None));

        Assert.Empty(Directory.GetDirectories(Path.Combine(_cacheDir, "0.177.1")));
    }

    [Fact]
    public async Task EveryRunUnpacksIntoItsOwnStage()
    {
        var stages = new List<string>();
        for (var run = 0; run < 2; run++)
        {
            var http = new HttpClient(new ReleaseHandler(BuildPackage("0.177.1", Target), "0.177.1", Target));
            var wsl = new FakeWsl { DistroVersion = "0.171.0" };
            await CreateUpdater(http, wsl, windowsVersion: "0.177.1")
                .UpdateAsync(null, chainProgress: null, CancellationToken.None);
            stages.Add(Assert.Single(wsl.InstallScripts).Split('\n').Single(line => line.StartsWith("stage=", StringComparison.Ordinal)));
        }

        Assert.NotEqual(stages[0], stages[1]);
    }

    [Fact]
    public async Task StagesAbandonedByAKilledRunAreRemovedOnceNoRunCanOwnThem()
    {
        var version = Path.Combine(_cacheDir, "0.177.1");
        var abandoned = Directory.CreateDirectory(Path.Combine(version, $"{Target}-stage-abandoned"));
        abandoned.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-2);
        var concurrent = Directory.CreateDirectory(Path.Combine(version, $"{Target}-stage-concurrent"));
        var http = new HttpClient(new ReleaseHandler(BuildPackage("0.177.1", Target), "0.177.1", Target));
        var updater = CreateUpdater(http, new FakeWsl { DistroVersion = "0.171.0" }, windowsVersion: "0.177.1");

        await updater.UpdateAsync(null, chainProgress: null, CancellationToken.None);

        Assert.Equal([concurrent.FullName], Directory.GetDirectories(version));
    }

    /// <summary>A killed process leaves its partial download behind; the next one, under the file lock, removes it.</summary>
    [Fact]
    public async Task PartialDownloadsOfAKilledRunAreRemoved()
    {
        var version = Directory.CreateDirectory(Path.Combine(_cacheDir, "0.177.1")).FullName;
        var stale = Path.Combine(version, $"codex-package-{Target}.tar.gz.0123456789abcdef.part");
        var other = Path.Combine(version, "codex-package-aarch64-unknown-linux-musl.tar.gz.0123456789abcdef.part");
        File.WriteAllText(stale, "x");
        File.WriteAllText(other, "x");
        var http = new HttpClient(new ReleaseHandler(BuildPackage("0.177.1", Target), "0.177.1", Target));
        var updater = CreateUpdater(http, new FakeWsl { DistroVersion = "0.171.0" }, windowsVersion: "0.177.1");

        await updater.UpdateAsync(null, chainProgress: null, CancellationToken.None);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(other));
    }

    /// <summary>A cached package that cannot be unpacked is dropped, or every run would fail on it again.</summary>
    [Fact]
    public async Task ABrokenPackageLeavesTheCache()
    {
        var http = new HttpClient(new ReleaseHandler(Encoding.UTF8.GetBytes("not an archive"), "0.177.1", Target));
        var updater = CreateUpdater(http, new FakeWsl { DistroVersion = "0.171.0" }, windowsVersion: "0.177.1");

        await Assert.ThrowsAnyAsync<Exception>(
            () => updater.UpdateAsync(null, chainProgress: null, CancellationToken.None));

        Assert.Empty(Directory.GetFiles(_cacheDir, "*.tar.gz*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task APackageFailingItsVerificationLeavesTheCache()
    {
        var http = new HttpClient(new ReleaseHandler(BuildPackage("0.176.0", Target), "0.177.1", Target));
        var updater = CreateUpdater(http, new FakeWsl { DistroVersion = "0.171.0" }, windowsVersion: "0.177.1");

        await Assert.ThrowsAnyAsync<IOException>(
            () => updater.UpdateAsync(null, chainProgress: null, CancellationToken.None));

        Assert.Empty(Directory.GetFiles(_cacheDir, "*.tar.gz*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ACancelledUnpackKeepsTheCachedPackage()
    {
        var http = new HttpClient(new ReleaseHandler(Encoding.UTF8.GetBytes("not an archive"), "0.177.1", Target));
        var updater = CreateUpdater(http, new FakeWsl { DistroVersion = "0.171.0" }, windowsVersion: "0.177.1");
        using var cts = new CancellationTokenSource();
        var cancelOnDownloaded = new CancelOn("downloaded ", cts);

        await Assert.ThrowsAnyAsync<Exception>(
            () => updater.UpdateAsync(cancelOnDownloaded, chainProgress: null, cts.Token));

        Assert.Equal(2, Directory.GetFiles(_cacheDir, "*.tar.gz*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData(1, "", "exit 1): cannot attach the disk")]
    [InlineData(0, "riscv64\n", "unsupported architecture in the distro debian-12")]
    public async Task TheArchitectureProbeNamesItsFailure(int exitCode, string answer, string expected)
    {
        var wsl = new FakeWsl { DistroVersion = "0.171.0", UnameResult = new WslProcessResult(exitCode, answer, exitCode == 0 ? "" : "cannot attach the disk\n") };
        var updater = CreateProbingUpdater(CreateConfig(), wsl, TimeSpan.FromSeconds(30));

        var error = await Assert.ThrowsAsync<IOException>(
            () => updater.UpdateAsync(null, chainProgress: null, CancellationToken.None));

        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task AHungArchitectureProbeIsBoundByTheProbeTimeout()
    {
        var wsl = new FakeWsl { DistroVersion = "0.171.0", HungUname = true };
        var updater = CreateProbingUpdater(CreateConfig(), wsl, TimeSpan.FromMilliseconds(200));

        var error = await Assert.ThrowsAsync<IOException>(
            () => updater.UpdateAsync(null, chainProgress: null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Contains("debian-12 did not answer within", error.Message);
    }

    // --- helpers ---

    private CodexWslUpdater CreateProbingUpdater(AppConfig config, FakeWsl wsl, TimeSpan probeTimeout) =>
        new(
            config,
            new FakeAppxSource { Installed = Package() },
            new FakeWindowsCli("0.177.1"),
            wsl,
            new HttpClient(new ReleaseHandler([], "0.177.1", Target)),
            new FakeChain(),
            _ => Task.FromResult(true),
            _log,
            probeTimeout: probeTimeout);

    private CodexWslUpdater CreateUpdater(
        HttpClient http,
        FakeWsl wsl,
        string? windowsVersion,
        TimeSpan? manifestTimeout = null) =>
        new(
            CreateConfig(),
            new FakeAppxSource { Installed = Package() },
            new FakeWindowsCli(windowsVersion),
            wsl,
            http,
            new FakeChain(),
            _ => Task.FromResult(true),
            _log,
            manifestTimeout);

    private AppConfig CreateConfig()
    {
        var config = new AppConfig();
        config.Codex.PackageName = "OpenAI.Codex";
        config.Codex.Wsl.ReleaseBaseUrl = "https://releases.example/codex";
        config.Codex.Wsl.CacheDir = _cacheDir;
        config.Wsl.Distros = [new WslDistroConfig { Name = "debian-12", User = "test" }];
        return config;
    }

    private static InstalledPackage Package() =>
        new("OpenAI.Codex", "26.1209.2770.0", "CN=OpenAI", @"C:\Program Files\WindowsApps\OpenAI.Codex", "OpenAI.Codex_2p2nqsd0c76g0");

    private static string ManifestJson(string version, string asset, string sha256) =>
        JsonSerializer.Serialize(new
        {
            tag_name = $"rust-v{version}",
            assets = new[] { new { name = asset, digest = $"sha256:{sha256}" } },
        });

    private static byte[] BuildPackage(string version, string target)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            void Add(string name, string text)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)),
                };
                tar.WriteEntry(entry);
            }

            Add("bin/codex", $"#!/bin/sh\necho codex-cli {version}\n");
            Add("bin/codex-code-mode-host", "host");
            Add("bin/codex-exec-server", "server");
            Add("codex-resources/bwrap", "bwrap");
            Add("codex-path/rg", "rg");
            Add("codex-package.json", JsonSerializer.Serialize(new { version, target }));
        }

        return memory.ToArray();
    }

    private static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>Cancels as the run reports a detail starting with the given text.</summary>
    private sealed class CancelOn(string detail, CancellationTokenSource source) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value)
        {
            if (value.Message.StartsWith(detail, StringComparison.Ordinal))
            {
                source.Cancel();
            }
        }
    }

    private sealed class SyncProgress<T> : IProgress<T>
    {
        public List<T> Items { get; } = [];

        public void Report(T value) => Items.Add(value);
    }

    private sealed class FakeWindowsCli : IWindowsCodexCli
    {
        private readonly Queue<string?> _versions;

        public FakeWindowsCli(params string?[] versions) =>
            _versions = new Queue<string?>(versions.Length > 0 ? versions : [null]);

        public Task<string?> ReadVersionAsync(InstalledPackage package, CancellationToken ct) =>
            Task.FromResult(_versions.Count > 1 ? _versions.Dequeue() : _versions.Peek());
    }

    private sealed class SlowManifestHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }


    /// <summary>The distro side: the distro list, the version probes, uname and the install script.
    /// The probe answers with the target version once the install script has run.</summary>
    private sealed class FakeWsl : IWslProcessRunner
    {
        public string Running { get; set; } = "debian-12\n";

        public string DistroVersion { get; set; } = "0.171.0";

        /// <summary>Replaces <see cref="Running"/> once the install script ran.</summary>
        public string? RunningAfterInstall { get; set; }

        public List<string> InstallScripts { get; } = [];

        /// <summary>`wsl --list` never answers (until the caller gives up).</summary>
        public bool HungList { get; set; }

        /// <summary>Every script of this distro never answers (until the caller gives up).</summary>
        public string? HungDistro { get; set; }

        private bool _installed;

        /// <summary>The version probe of this distro exits non-zero.</summary>
        public string? BrokenDistro { get; set; }

        /// <summary>The install script mends <see cref="BrokenDistro"/>.</summary>
        public bool InstallRepairs { get; set; }

        /// <summary>Answers `uname -m` instead of x86_64.</summary>
        public WslProcessResult? UnameResult { get; set; }

        public bool HungUname { get; set; }

        public async Task<WslProcessResult> RunWithResultAsync(
            IReadOnlyList<string> arguments,
            string? standardInput,
            Encoding outputEncoding,
            CancellationToken ct)
        {
            if (standardInput?.Contains("uname -m", StringComparison.Ordinal) == true)
            {
                if (HungUname)
                {
                    await HangAsync(ct);
                }

                if (UnameResult is not null)
                {
                    return UnameResult;
                }
            }

            var probe = standardInput?.Contains("PNR-NOCODEX", StringComparison.Ordinal) == true;
            return probe && BrokenDistro is not null && arguments.Contains(BrokenDistro)
                && !(InstallRepairs && _installed)
                    ? new WslProcessResult(1, "", "cannot attach the disk\n")
                    : new WslProcessResult(0, await RunAsync(arguments, standardInput, outputEncoding, ct), "");
        }

        public Task<string> RunAsync(
            IReadOnlyList<string> arguments,
            string? standardInput,
            Encoding outputEncoding,
            CancellationToken ct)
        {
            var isList = arguments.Count > 0 && arguments[0] == "--list";
            if (isList ? HungList : HungDistro is not null && arguments.Contains(HungDistro))
            {
                return HangAsync(ct);
            }

            if (isList)
            {
                return Task.FromResult(Running);
            }

            var script = standardInput ?? "";
            if (script.Contains("uname -m", StringComparison.Ordinal))
            {
                return Task.FromResult("x86_64\n");
            }

            if (script.Contains("PNR-NOCODEX", StringComparison.Ordinal))
            {
                return Task.FromResult(_installed
                    ? "codex-cli 0.177.1\n"
                    : $"codex-cli {DistroVersion}\n");
            }

            InstallScripts.Add(script);
            _installed = true;
            if (RunningAfterInstall is not null)
            {
                Running = RunningAfterInstall;
            }

            return Task.FromResult("PNR-OK codex-cli 0.177.1\n");
        }

        private static async Task<string> HangAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        }
    }


    private sealed class MismatchedDigestHandler(byte[] package) : HttpMessageHandler
    {
        private const string Target = "x86_64-unknown-linux-musl";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var fileName = $"codex-package-{Target}.tar.gz";
            if (path.EndsWith("/release.json", StringComparison.Ordinal))
            {
                var json = ManifestJson("0.177.1", fileName, new string('0', 64));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(package),
            });
        }
    }

    private sealed class ReleaseHandler(byte[] package, string version, string target) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var fileName = $"codex-package-{target}.tar.gz";
            if (path.EndsWith("/release.json", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ManifestJson(version, fileName, Sha256(package))),
                });
            }

            if (path.EndsWith("/" + fileName, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(package),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
