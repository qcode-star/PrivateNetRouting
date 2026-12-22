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
    public async Task CheckComparesVersionByPrefix()
    {
        var updater = Create(journalUrl: "https://downloads.claude.ai/releases/win32/x64/2.26455.1/Claude-x.msix");

        var check = await updater.CheckAsync(UpdateOptions.Default, CancellationToken.None);

        Assert.NotNull(check.Installed);
        Assert.Equal("2.26455.1", check.OfferedVersion);
        Assert.False(check.UpToDate); // 2.26454.2.0 does not start with 2.26455.1
    }

    [Fact]
    public async Task CheckMarksUpToDateByPrefix()
    {
        var updater = Create(journalUrl: "https://downloads.claude.ai/releases/win32/x64/2.26454.2/Claude-x.msix");

        var check = await updater.CheckAsync(UpdateOptions.Default, CancellationToken.None);

        Assert.True(check.UpToDate); // 2.26454.2.0.StartsWith("2.26454.2")
    }

    [Theory]
    [InlineData("2.26454.2", "2.26454.2.0", 0)]
    [InlineData("2.26454.2.0", "2.26454.2", 0)]
    [InlineData("2.26453.0", "2.26454.2.0", -1)]
    [InlineData("2.26455.1.0", "2.26454.2", 1)]
    [InlineData("2.9.0", "2.10.0", -1)] // numeric, not textual
    public void PackageVersionsAreOrderedNumericallyAcrossFormats(string left, string right, int expectedSign)
        => Assert.Equal(expectedSign, Math.Sign(PackageVersion.Compare(left, right)!.Value));

    [Fact]
    public async Task CheckTreatsAnOlderOfferedVersionAsUpToDate()
    {
        // a stale journal address of an older release is not an update
        var updater = Create(journalUrl: "https://downloads.claude.ai/releases/win32/x64/2.26453.0/Claude-old.msix");

        var check = await updater.CheckAsync(UpdateOptions.Default, CancellationToken.None);

        Assert.True(check.UpToDate);
    }

    [Fact]
    public async Task VerifyRefusesAPackageOlderThanTheInstalledOne()
    {
        _appx.Installed = new InstalledPackage("Claude", "2.26456.0.0", MatchingPublisher, @"C:\WindowsApps\Claude", "Claude_abc123");
        var package = await WritePackageAsync(MatchingPublisher); // identity 2.26455.1.0
        var updater = Create();

        var error = await Assert.ThrowsAsync<PackageVerificationException>(() => updater.VerifyAsync(package, CancellationToken.None));

        Assert.Contains("older than the installed", error.Message);
    }

    [Fact]
    public async Task CheckWithoutInstalledPackageHasNothingToUpdate()
    {
        _appx.Installed = null;
        var updater = Create();

        var check = await updater.CheckAsync(UpdateOptions.Default, CancellationToken.None);

        Assert.Null(check.Installed);
        Assert.False(check.UpToDate);
    }

    [Fact]
    public async Task ManualUrlOverridesJournal()
    {
        var updater = Create(journalUrl: "https://downloads.claude.ai/releases/win32/x64/9.9.9/Claude-old.msix");

        var check = await updater.CheckAsync(
            new UpdateOptions { ManualUrl = "https://downloads.claude.ai/releases/win32/x64/2.26460.0/Claude-new.msix" },
            CancellationToken.None);

        Assert.Equal("2.26460.0", check.OfferedVersion);
        Assert.Contains("2.26460.0", check.PackageUrl);
    }

    [Fact]
    public async Task CheckPrefersFeedWhenProxyAlive()
    {
        var feed = new FakeUrlFinder("https://downloads.claude.ai/releases/win32/x64/2.26456.0/Claude-feed.msix");
        var updater = Create(healthy: true, feed: feed);

        var check = await updater.CheckAsync(UpdateOptions.Default, CancellationToken.None);

        Assert.Equal("2.26456.0", check.OfferedVersion);
        Assert.Equal(1, feed.Calls);
        Assert.Equal(0, _journal.Calls);
    }

    [Fact]
    public async Task CheckSkipsFeedAndFallsBackToJournalWhenProxyDead()
    {
        var feed = new FakeUrlFinder("https://downloads.claude.ai/releases/win32/x64/2.26456.0/Claude-feed.msix");
        var updater = Create(healthy: false, feed: feed);

        var check = await updater.CheckAsync(UpdateOptions.Default, CancellationToken.None);

        Assert.Equal(0, feed.Calls);
        Assert.Equal(1, _journal.Calls);
        Assert.Equal("2.26455.1", check.OfferedVersion);
    }

    [Fact]
    public async Task CheckFallsBackToJournalWhenFeedGivesNothing()
    {
        var updater = Create(healthy: true, feed: new FakeUrlFinder(url: null));

        var check = await updater.CheckAsync(UpdateOptions.Default, CancellationToken.None);

        Assert.Equal(1, _journal.Calls);
        Assert.Equal("2.26455.1", check.OfferedVersion);
    }

    [Fact]
    public async Task ManualUrlConsultsNeitherFeedNorJournal()
    {
        var feed = new FakeUrlFinder("https://downloads.claude.ai/releases/win32/x64/2.26456.0/Claude-feed.msix");
        var updater = Create(healthy: true, feed: feed);

        var check = await updater.CheckAsync(
            new UpdateOptions { ManualUrl = "https://downloads.claude.ai/releases/win32/x64/2.26460.0/Claude-new.msix" },
            CancellationToken.None);

        Assert.Equal(0, feed.Calls);
        Assert.Equal(0, _journal.Calls);
        Assert.Equal("2.26460.0", check.OfferedVersion);
    }

    [Fact]
    public async Task UpToDateRunTouchesNeitherChainNorDownloader()
    {
        var updater = Create(
            healthy: false,
            journalUrl: "https://downloads.claude.ai/releases/win32/x64/2.26454.2/Claude-x.msix");

        var result = await updater.RunAsync(UpdateOptions.Default, null, null, CancellationToken.None);

        Assert.Equal(UpdateOutcome.UpToDate, result.Outcome);
        Assert.Equal(0, _chain.EnsureCalls);
        Assert.Empty(_downloader.Downloads);
    }

    [Fact]
    public async Task MissingUrlFailsAfterChainRaiseWithHintToPassUrl()
    {
        var updater = new ClaudeUpdater(
            _config, _chain, _ => Task.FromResult(true),
            _appx, new FakeUrlFinder(url: null), feedUrlFinder: null, _downloader, _marker, _claude, _log);

        var error = await Assert.ThrowsAsync<IOException>(() =>
            updater.RunAsync(UpdateOptions.Default, null, null, CancellationToken.None));

        Assert.Contains("package URL not found", error.Message);
    }

    [Fact]
    public async Task ASuccessfulUpdateRemovesTheAbandonedPartsOfOtherDownloads()
    {
        var cache = _config.Claude.Update.CacheDir;
        string Parts(string relative)
        {
            var directory = Path.Combine(cache, relative);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "part0000"), "x");
            return directory;
        }

        var abandoned = Parts("Claude-old.msix.parts");
        var live = Parts("Claude-live.msix.parts");
        var nested = Parts(Path.Combine("keep", "Claude-deep.msix.parts"));
        var ready = Path.Combine(cache, "Claude-ready.msix");
        File.WriteAllText(ready, "x");
        using var held = await FileLock.AcquireAsync(Path.Combine(cache, "Claude-live.msix"), TimeSpan.Zero, CancellationToken.None);
        var feed = new FakeUrlFinder("https://downloads.claude.ai/releases/win32/x64/2.26455.1/Claude-feed.msix");

        var result = await Create(feed: feed).RunAsync(UpdateOptions.Default, null, null, CancellationToken.None);

        Assert.Equal(UpdateOutcome.Installed, result.Outcome);
        Assert.False(Directory.Exists(abandoned));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(nested));
        Assert.True(File.Exists(ready));
    }

    [Fact]
    public async Task RunRaisesChainToAskFeedWhenUrlMissing()
    {
        // both sources are silent on a dead chain (the feed is skipped, the journal is empty);
        // the raise is needed for the URL itself — then the feed answers and the run proceeds
        var feed = new FakeUrlFinder("https://downloads.claude.ai/releases/win32/x64/2.26455.1/Claude-feed.msix");
        var updater = Create(health: () => _chain.EnsureCalls > 0, journalUrl: null, feed: feed);

        var result = await updater.RunAsync(UpdateOptions.Default, null, null, CancellationToken.None);

        Assert.Equal(UpdateOutcome.Installed, result.Outcome);
        Assert.Equal(1, _chain.EnsureCalls); // the second EnsureChainAsync sees a live chain and is a no-op
        Assert.Single(_downloader.Downloads);
    }

    [Fact]
    public async Task RunDoesNotReinstallTheInstalledVersionOfferedAfterTheChainRaise()
    {
        // the feed is unreachable for the check and the journal is empty: the chain is raised for
        // the URL itself, and the feed then offers the very version that is installed
        var feed = new FakeUrlFinder("https://downloads.claude.ai/releases/win32/x64/2.26454.2/Claude-feed.msix");
        var updater = Create(health: () => _chain.EnsureCalls > 0, journalEmpty: true, feed: feed);

        var result = await updater.RunAsync(UpdateOptions.Default, null, null, CancellationToken.None);

        Assert.Equal(UpdateOutcome.UpToDate, result.Outcome);
        Assert.Empty(_downloader.Downloads);
        Assert.Empty(_appx.AddedFiles);
    }

    [Fact]
    public async Task DeadChainIsRaisedOnceAndCheckedAfter()
    {
        // the chain is considered alive as soon as the orchestrator has raised it (EnsureRunningAsync)
        var updater = Create(health: () => _chain.EnsureCalls > 0);

        var result = await updater.RunAsync(UpdateOptions.Default, null, null, CancellationToken.None);

        Assert.Equal(UpdateOutcome.Installed, result.Outcome);
        Assert.Equal(1, _chain.EnsureCalls);
    }

    [Fact]
    public async Task ChainFailureStopsBeforeDownload()
    {
        _chain.Failure = new ChainException("daemon", new IOException("UAC declined"));
        var updater = Create(healthy: false);

        await Assert.ThrowsAsync<ChainException>(() =>
            updater.RunAsync(UpdateOptions.Default, null, null, CancellationToken.None));

        Assert.Empty(_downloader.Downloads);
    }

    [Fact]
    public async Task DownloadOnlyDoesNotInstall()
    {
        var updater = Create();

        var result = await updater.RunAsync(new UpdateOptions { DownloadOnly = true }, null, null, CancellationToken.None);

        Assert.Equal(UpdateOutcome.Downloaded, result.Outcome);
        Assert.Empty(_appx.AddedFiles);
        Assert.True(File.Exists(result.PackageFile));
    }

    [Fact]
    public async Task FullRunDownloadsVerifiesInstalls()
    {
        var updater = Create();

        var result = await updater.RunAsync(UpdateOptions.Default, null, null, CancellationToken.None);

        Assert.Equal(UpdateOutcome.Installed, result.Outcome);
        Assert.Equal("2.26454.2.0", result.Installed?.Version);
        Assert.Equal("2.26455.1.0", result.InstalledAfter?.Version);
        var file = Assert.Single(_appx.AddedFiles);
        Assert.Equal(result.PackageFile, file);
        Assert.StartsWith(_config.Claude.Update.CacheDir, file);
        Assert.False(File.Exists(file)); // the package is removed from the cache after install
    }
}
