using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Runtime;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Updater;

namespace PrivateNetRouting.Tests;

/// <summary>
/// Update orchestration: version comparison by prefix, "nothing to install" does not touch
/// the chain, manual URL, Publisher check, closing Claude, flags, disk space,
/// parsing URLs from the journal and Get-AppxPackage JSON.
/// </summary>
public partial class UpdaterTests
{
    [Fact]
    public async Task AnInstallThatKeepsTheVersionIsNoChange()
    {
        _appx.AfterInstall = _appx.Installed; // Add-AppxPackage returned, the registration did not move
        var updater = Create();
        var progress = new List<UpdateProgress>();

        var result = await updater.RunAsync(
            UpdateOptions.Default,
            new SyncProgress(progress.Add),
            null,
            CancellationToken.None);

        Assert.Equal(UpdateOutcome.NoChange, result.Outcome);
        Assert.Equal("2.26454.2.0", result.InstalledAfter?.Version);
        Assert.Contains(progress, p => p.Phase == UpdatePhase.Done && p.Message.Contains("did not change"));
        Assert.DoesNotContain(progress, p => p.Message == "installed 2.26454.2.0 -> 2.26454.2.0");
    }

    /// <summary>
    /// An address whose path names no version the parser knows leaves the offered version unknown:
    /// the downloaded package is then what tells a reinstall from an update — the installed version
    /// is up to date, Claude is not closed and nothing is installed.
    /// </summary>
    [Fact]
    public async Task APackageOfTheInstalledVersionBehindAnUnknownAddressIsUpToDate()
    {
        _appx.Installed = new InstalledPackage("Claude", "2.26455.1.0", MatchingPublisher, @"C:\WindowsApps\Claude", "Claude_abc123");
        var updater = Create(journalUrl: "https://downloads.claude.ai/somewhere/else/Claude-x.msix");

        var result = await updater.RunAsync(UpdateOptions.Default, null, null, CancellationToken.None);

        Assert.Equal(UpdateOutcome.UpToDate, result.Outcome);
        Assert.Empty(_appx.AddedFiles);
        Assert.Empty(Directory.EnumerateFiles(_config.Claude.Update.CacheDir, "*.msix")); // the useless download is not kept
    }

    [Fact]
    public async Task InstallAsyncOfTheInstalledVersionReinstallsOnlyWithForce()
    {
        _appx.Installed = new InstalledPackage("Claude", "2.26455.1.0", MatchingPublisher, @"C:\WindowsApps\Claude", "Claude_abc123");
        var package = await WritePackageAsync(MatchingPublisher); // identity 2.26455.1.0

        var plain = await Create().InstallAsync(package, new UpdateOptions { KeepFile = true }, null, CancellationToken.None);
        Assert.Equal(UpdateOutcome.UpToDate, plain.Outcome);
        Assert.Empty(_appx.AddedFiles);

        await Create().InstallAsync(package, new UpdateOptions { KeepFile = true, Force = true }, null, CancellationToken.None);
        Assert.Single(_appx.AddedFiles);
    }

    /// <summary>
    /// "Changed" is "reached the package's version": a registration that moved somewhere else (or
    /// nowhere) after installing a newer package is a failed update, and --force does not turn it
    /// into an accepted reinstall — only a package of the installed version is a reinstall.
    /// </summary>
    [Fact]
    public async Task AForcedUpdateThatDoesNotReachThePackageIsNotAReinstall()
    {
        _appx.AfterInstall = new InstalledPackage("Claude", "2.26454.3.0", MatchingPublisher, @"C:\WindowsApps\Claude", "Claude_abc123");
        var package = await WritePackageAsync(MatchingPublisher); // identity 2.26455.1.0

        var moved = await Create().InstallAsync(package, new UpdateOptions { KeepFile = true, Force = true }, null, CancellationToken.None);

        Assert.False(moved.VersionChanged);
        Assert.Equal(UpdateOutcome.NoChange, moved.Outcome);
        Assert.False(moved.Reinstall);
    }

    [Fact]
    public async Task AForcedReinstallOfTheInstalledVersionIsMarkedAsSuch()
    {
        _appx.Installed = new InstalledPackage("Claude", "2.26455.1.0", MatchingPublisher, @"C:\WindowsApps\Claude", "Claude_abc123");
        var package = await WritePackageAsync(MatchingPublisher); // identity 2.26455.1.0

        var reinstall = await Create().InstallAsync(package, new UpdateOptions { KeepFile = true, Force = true }, null, CancellationToken.None);

        Assert.Equal(UpdateOutcome.NoChange, reinstall.Outcome);
        Assert.True(reinstall.Reinstall);
    }

    [Fact]
    public async Task InstallAsyncReportsWhetherTheVersionAdvanced()
    {
        var package = await WritePackageAsync(MatchingPublisher);
        _appx.AfterInstall = _appx.Installed; // this pass does not move the version
        var unchanged = await Create().InstallAsync(package, new UpdateOptions { KeepFile = true }, null, CancellationToken.None);
        Assert.False(unchanged.VersionChanged);
        Assert.Equal(UpdateOutcome.NoChange, unchanged.Outcome);

        _appx.AfterInstall = new InstalledPackage("Claude", "2.26456.0.0", MatchingPublisher, @"C:\WindowsApps\Claude", "Claude_abc123");
        var advanced = await Create().InstallAsync(package, new UpdateOptions { KeepFile = true }, null, CancellationToken.None);
        Assert.True(advanced.VersionChanged);
        Assert.Equal(UpdateOutcome.Installed, advanced.Outcome);
        Assert.Equal("2.26456.0.0", advanced.Package.Version);
    }

    [Fact]
    public async Task InstallNeverDeletesAFileOutsideTheCache()
    {
        var updater = Create();
        var package = await WritePackageAsync(MatchingPublisher); // lives under the test root, not in CacheDir

        await updater.InstallAsync(package, UpdateOptions.Default, null, CancellationToken.None);

        Assert.True(File.Exists(package));
    }

    [Fact]
    public async Task KeepFileLeavesPackageInCache()
    {
        var updater = Create();

        var result = await updater.RunAsync(new UpdateOptions { KeepFile = true }, null, null, CancellationToken.None);

        Assert.True(File.Exists(result.PackageFile));
    }

    [Fact]
    public async Task ForceProceedsWhenUpToDate()
    {
        var updater = Create(
            healthy: true,
            journalUrl: "https://downloads.claude.ai/releases/win32/x64/2.26454.2/Claude-x.msix");

        var result = await updater.RunAsync(new UpdateOptions { Force = true }, null, null, CancellationToken.None);

        Assert.Equal(UpdateOutcome.Installed, result.Outcome);
        Assert.Single(_downloader.Downloads);
    }

    [Fact]
    public async Task PublisherMismatchStopsBeforeInstall()
    {
        _downloader.Publisher = "CN=Someone Else";
        var updater = Create();

        var error = await Assert.ThrowsAsync<PackageVerificationException>(() =>
            updater.RunAsync(UpdateOptions.Default, null, null, CancellationToken.None));

        Assert.Contains("publisher mismatch", error.Message);
        Assert.Empty(_appx.AddedFiles);
    }

    [Fact]
    public async Task InstallClosesClaudeWhenItIsRunning()
    {
        var processes = new[] { new FakeClaudeProcess(), new FakeClaudeProcess() };
        _claude.Processes = processes;
        _claude.CloseAfterRequest = true; // the processes disappear after CloseMainWindow
        var updater = Create();
        var package = await WritePackageAsync(MatchingPublisher);

        await updater.InstallAsync(package, UpdateOptions.Default, null, CancellationToken.None);

        Assert.All(processes, p => Assert.Equal(1, p.Closes));
        Assert.All(processes, p => Assert.Equal(0, p.Kills));
        Assert.All(processes, p => Assert.True(p.DisposeCalls > 0)); // every opened process handle is released
    }

    [Fact]
    public async Task StubbornClaudeIsKilled()
    {
        var processes = new[] { new FakeClaudeProcess() };
        _claude.Processes = processes;
        _claude.CloseAfterRequest = false; // it will not close on its own
        var updater = Create();
        var package = await WritePackageAsync(MatchingPublisher);

        await updater.InstallAsync(package, UpdateOptions.Default, null, CancellationToken.None);

        Assert.True(processes[0].Closes >= 1);
        Assert.Equal(1, processes[0].Kills);
    }

    [Fact]
    public async Task AProcessGoneBeforeTheKillDoesNotFailTheInstall()
    {
        var process = new FakeClaudeProcess { KillThrows = true };
        _claude.Processes = [process];
        _claude.CloseAfterRequest = false; // the kill path runs
        var updater = Create();
        var package = await WritePackageAsync(MatchingPublisher);

        await updater.InstallAsync(package, UpdateOptions.Default, null, CancellationToken.None);

        Assert.Equal(1, process.KillAttempts); // the kill ran; its exit race was swallowed
        Assert.Single(_appx.AddedFiles); // the install still went through
    }

    [Fact]
    public async Task AKillThatFailsIsWarnedAboutTogetherWithTheSurvivor()
    {
        _claude.Processes = [new FakeClaudeProcess { KillError = new AggregateException("access is denied") }];
        var updater = Create();
        var package = await WritePackageAsync(MatchingPublisher);

        await updater.InstallAsync(package, UpdateOptions.Default, null, CancellationToken.None);

        _log.Dispose();
        var text = await File.ReadAllTextAsync(Path.Combine(_root, "updater.log"));
        Assert.Contains("failed to kill", text);
        Assert.Contains("access is denied", text);
        Assert.Contains("still running after the kill", text);
    }

    [Fact]
    public async Task APackageOfAnotherApplicationIsRejectedByVerification()
    {
        var package = await WritePackageAsync(MatchingPublisher, name: "SomethingElse");
        var updater = Create();

        var error = await Assert.ThrowsAsync<PackageVerificationException>(() =>
            updater.VerifyAsync(package, CancellationToken.None));

        Assert.Contains("package name mismatch", error.Message);
        Assert.Empty(_appx.AddedFiles);
    }

    [Fact]
    public async Task APackageOfAnotherArchitectureIsRejectedByVerification()
    {
        var machine = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "x64" : "arm64";
        var package = await WritePackageAsync(MatchingPublisher, architecture: machine);
        var updater = Create();

        var error = await Assert.ThrowsAsync<PackageVerificationException>(() =>
            updater.VerifyAsync(package, CancellationToken.None));

        Assert.Contains("architecture mismatch", error.Message);
        Assert.Empty(_appx.AddedFiles);
    }

    [Fact]
    public async Task ANeutralArchitecturePackagePassesVerification()
    {
        var package = await WritePackageAsync(MatchingPublisher, architecture: "neutral");
        var updater = Create();

        var identity = await updater.VerifyAsync(package, CancellationToken.None);

        Assert.Equal("neutral", identity.Architecture);
    }

    [Fact]
    public async Task KeepRunningSkipsClosingAndStillInstalls()
    {
        _claude.Processes = [new FakeClaudeProcess()];
        var updater = Create();
        var package = await WritePackageAsync(MatchingPublisher);

        await updater.InstallAsync(package, new UpdateOptions { KeepRunning = true }, null, CancellationToken.None);

        Assert.All(_claude.Processes, p => Assert.Equal(0, p.Closes));
        Assert.Single(_appx.AddedFiles);
        Assert.Equal([false], _appx.ForcedShutdowns); // the installer must not force it closed either
    }

    [Fact]
    public async Task ADefaultInstallLetsTheInstallerCloseTheApplication()
    {
        var updater = Create();
        var package = await WritePackageAsync(MatchingPublisher);

        await updater.InstallAsync(package, UpdateOptions.Default, null, CancellationToken.None);

        Assert.Equal([true], _appx.ForcedShutdowns);
    }
}
