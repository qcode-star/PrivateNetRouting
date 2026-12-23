using System.Runtime.InteropServices;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.Runtime;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Updater;

public enum UpdatePhase
{
    Check,
    Chain,
    Download,
    Verify,
    Install,
    Done,
}

public sealed record UpdateProgress(UpdatePhase Phase, long TotalBytes, long DoneBytes, string Message);

public sealed record UpdateOptions
{
    public static UpdateOptions Default { get; } = new();

    /// <summary>Take the package URL explicitly instead of from the AppX journal.</summary>
    public string? ManualUrl { get; init; }

    /// <summary>Ignore "version is already up to date" (self-check of download/install).</summary>
    public bool Force { get; init; }

    /// <summary>Only download and verify the package, do not install.</summary>
    public bool DownloadOnly { get; init; }

    /// <summary>Do not delete the package from the cache after install.</summary>
    public bool KeepFile { get; init; }

    /// <summary>Do not close Claude before install (the install will most likely fail).</summary>
    public bool KeepRunning { get; init; }

    /// <summary>
    /// Why a combination of the `pnr update` modes cannot run (null — it can): a flag the chosen
    /// mode would silently ignore is refused instead. --check is read-only and installs nothing,
    /// so the download/install flags mean nothing there (--url still names the package to check);
    /// --install-from installs a given file, so it never downloads (--download-only, --url).
    /// </summary>
    public string? ConflictWith(bool checkOnly, bool installFrom)
    {
        var ignored = new List<string>();
        if (checkOnly)
        {
            if (installFrom)
            {
                ignored.Add("--install-from");
            }

            AddIf(DownloadOnly, "--download-only");
            AddIf(Force, "--force");
            AddIf(KeepFile, "--keep-file");
            AddIf(KeepRunning, "--keep-running");
            return ignored.Count > 0 ? $"--check cannot be combined with {string.Join(", ", ignored)}" : null;
        }

        if (installFrom)
        {
            AddIf(DownloadOnly, "--download-only");
            AddIf(ManualUrl is not null, "--url");
            return ignored.Count > 0 ? $"--install-from cannot be combined with {string.Join(", ", ignored)}" : null;
        }

        return null;

        void AddIf(bool set, string flag)
        {
            if (set)
            {
                ignored.Add(flag);
            }
        }
    }
}

/// <summary>Version check: installed and offered, without the chain and without UAC.</summary>
public sealed record UpdateCheckResult(
    InstalledPackage? Installed,
    string? PackageUrl,
    string? OfferedVersion,
    bool UpToDate);

public enum UpdateOutcome
{
    UpToDate,
    Downloaded,
    Installed,

    /// <summary>The install/Store pass completed, but the observed version did not advance.</summary>
    NoChange,
}

public sealed record UpdateRunResult(
    UpdateOutcome Outcome,
    InstalledPackage? Installed,
    InstalledPackage? InstalledAfter,
    string? PackageFile,
    string? PackageUrl,
    bool Reinstall = false);

/// <summary>A package that passed the manifest checks together with the installed package it was checked against.</summary>
public sealed record VerifiedPackage(MsixIdentity Identity, InstalledPackage Installed);

/// <summary>
/// What an install pass left behind: the package seen afterwards and whether its version really
/// advanced. The outcome is derived from the observation, not from "the command returned", so a
/// silent AppX/Store failure is NoChange rather than a success with a run of identical versions.
/// VersionChanged means the registration reached the package's version — not merely "moved".
/// AlreadyInstalled — the package is the installed version and no reinstall was asked for
/// (--force): nothing was closed or installed, the outcome is UpToDate. Reinstall — the forced
/// pass of a package of the installed version: its NoChange is the expected end, while a NoChange
/// of a newer package stays a failed update even under --force.
/// </summary>
public sealed record UpdateInstallResult(InstalledPackage Package, bool VersionChanged, bool AlreadyInstalled = false, bool Reinstall = false)
{
    public UpdateOutcome Outcome =>
        AlreadyInstalled ? UpdateOutcome.UpToDate
        : VersionChanged ? UpdateOutcome.Installed
        : UpdateOutcome.NoChange;
}

/// <summary>
/// Manual update of Claude Desktop: version check
/// BEFORE bringing up the chain ("nothing to install" brings up nothing and asks for no UAC), then the chain
/// if needed, chunked download via its own proxy, Publisher verification,
/// closing Claude and Add-AppxPackage. The pause before install is a UI decision; the core exposes
/// separate phases and a two-phase run (downloaded -> InstallAsync on confirmation).
/// During the download it keeps the activity marker fresh so the autostop does not bring the chain down
/// under the download while Claude is closed.
/// </summary>
public sealed class ClaudeUpdater(
    AppConfig config,
    IChainSupervisor chain,
    Func<CancellationToken, Task<bool>> healthCheck,
    IAppxPackageSource appx,
    IUpdateUrlFinder urlFinder,
    IUpdateUrlFinder? feedUrlFinder,
    IMsixDownloader downloader,
    ActivityMarker activityMarker,
    IClaudeProcessSource claudeProcesses,
    FileLog log,
    Func<string, long>? freeSpaceProvider = null)
{
    /// <summary>Headroom of free space above the package size.</summary>
    private const long InstallHeadroomBytes = 300L * 1024 * 1024;

    private readonly Func<string, long> _freeSpace = freeSpaceProvider ?? GetFreeSpace;

    public FileLog Log => log;

    public bool IsClaudeRunning() => ProcessCloser.IsRunning(claudeProcesses, config.Claude.ProcessName);

    /// <summary>Step "Version check": installed package, URL from the feed/journal (or manual), comparison.</summary>
    public async Task<UpdateCheckResult> CheckAsync(UpdateOptions options, CancellationToken ct)
    {
        var installed = await appx.GetInstalledAsync(config.Claude.Update.PackageName, ct);
        if (installed is null)
        {
            return new UpdateCheckResult(null, null, null, UpToDate: false);
        }

        var url = await FindPackageUrlAsync(options, installed.Version, ct);
        var offered = url is null ? null : PackageUrl.ParseOfferedVersion(url);

        return new UpdateCheckResult(installed, url, offered, IsUpToDate(installed.Version, offered));
    }

    /// <summary>
    /// Up to date means the offered version is not newer than the installed one: a stale address
    /// of an older release (an old journal entry) is not an update. Versions that do not parse
    /// fall back to the prefix comparison.
    /// </summary>
    private static bool IsUpToDate(string installedVersion, string? offered)
    {
        if (offered is null)
        {
            return false;
        }

        return PackageVersion.Compare(installedVersion, offered) is { } order
            ? order >= 0
            : installedVersion.StartsWith(offered, StringComparison.Ordinal);
    }

    /// <summary>
    /// Package address, in order: manual; the update feed (only when the proxy is already
    /// alive — the check never brings the chain up and asks for no UAC); the AppX journal.
    /// </summary>
    private async Task<string?> FindPackageUrlAsync(UpdateOptions options, string installedVersion, CancellationToken ct)
    {
        if (options.ManualUrl is not null)
        {
            // refused here, before anything is raised for it; the download checks it again
            RequirePackageHost(options.ManualUrl);
            return options.ManualUrl;
        }

        string? url = null;
        if (feedUrlFinder is not null && await healthCheck(ct))
        {
            url = await feedUrlFinder.FindLatestPackageUrlAsync(installedVersion, ct);
        }

        return url ?? await urlFinder.FindLatestPackageUrlAsync(installedVersion, ct);
    }

    private void RequirePackageHost(string url)
    {
        if (!PackageUrl.IsTrustedPackageUrl(url, config.Claude.Update.PackageHost))
        {
            throw new IOException($"the package URL does not point at the package host '{config.Claude.Update.PackageHost}': {url}");
        }
    }

    /// <summary>Step "Chain": live CONNECT roundtrip; on failure an idempotent bring-up (UAC possible).</summary>
    public Task EnsureChainAsync(
        IProgress<ChainStep>? chainProgress,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct,
        ChainRaisedLinks? raised = null) =>
        UpdaterChain.EnsureAsync(healthCheck, chain, chainProgress, progress, log, "updater", ct, raised);

    /// <summary>Step "Download": size, disk space, chunked download; returns the path to the package.</summary>
    public async Task<string> DownloadAsync(string url, IProgress<UpdateProgress>? progress, CancellationToken ct)
    {
        var fileName = PackageUrl.ParseFileName(url);
        if (fileName.Length == 0)
        {
            throw new IOException($"the URL does not point to an .msix package: {url}");
        }

        // the last gate before the download: the feed, the journal and the manual entry all pass
        // through here, and none of them may point the download off the package host (a userinfo
        // trick like https://package.host@evil.example/x.msix would pass a substring check)
        RequirePackageHost(url);

        Directory.CreateDirectory(config.Claude.Update.CacheDir);
        var file = Path.Combine(config.Claude.Update.CacheDir, fileName);
        var total = await downloader.GetLengthAsync(url, ct);
        if (total <= 0)
        {
            throw new IOException("the server did not report the package size (Content-Length)");
        }

        activityMarker.Touch();
        var free = _freeSpace(config.Claude.Update.CacheDir);
        var needed = DownloadSpaceNeeded(file, url, total) + InstallHeadroomBytes;
        if (free >= 0 && free < needed)
        {
            throw new IOException($"not enough disk space: need {ByteSize.Format(needed)}, available {ByteSize.Format(free)}");
        }

        await downloader.DownloadAsync(url, file, total, new Progress<(long DoneBytes, long TotalBytes)>(value =>
        {
            activityMarker.Touch();
            progress?.Report(new UpdateProgress(UpdatePhase.Download, value.TotalBytes, value.DoneBytes, ""));
        }), ct);
        return file;
    }

    /// <summary>
    /// The disk the download still takes: the parts not downloaded yet, plus a second copy of the
    /// package — the assembly writes the target while every part is still on disk. Parts already
    /// there are on the disk (not in the free space): a resume needs only the rest of them, and
    /// parts of another cut that the downloader discards free as much as they held. A target the
    /// downloader reuses as is takes nothing more.
    /// </summary>
    internal static long DownloadSpaceNeeded(string file, string url, long total)
    {
        if (FragmentDownloader.IsReusable(file, url, total))
        {
            return 0;
        }

        var partsDir = file + ".parts";
        var downloaded = Directory.Exists(partsDir)
            ? Directory.EnumerateFiles(partsDir, "part*").Sum(part => new FileInfo(part).Length)
            : 0;
        return Math.Max(0, total - downloaded) + total;
    }

    /// <summary>
    /// Step "Package verification": the manifest is present, the identity matches the installed
    /// package and this machine. A package of the cache that fails it is removed (unless
    /// <paramref name="keepFile"/>): the next run downloads it anew instead of failing on the same
    /// file again; a file the user pointed at is never touched.
    /// </summary>
    public async Task<MsixIdentity> VerifyAsync(string file, CancellationToken ct, bool keepFile = false) =>
        (await VerifyWithInstalledAsync(file, ct, keepFile)).Identity;

    /// <summary>As <see cref="VerifyAsync"/>, also returning the installed package the manifest was checked against.</summary>
    public async Task<VerifiedPackage> VerifyWithInstalledAsync(string file, CancellationToken ct, bool keepFile = false)
    {
        try
        {
            return await VerifyPackageAsync(file, ct);
        }
        catch (PackageVerificationException) when (!keepFile)
        {
            DiscardDownloaded(file);
            throw;
        }
    }

    private async Task<VerifiedPackage> VerifyPackageAsync(string file, CancellationToken ct)
    {
        var identity = MsixPackage.TryReadIdentity(file)
            ?? throw new PackageVerificationException("no AppxManifest.xml in the package — this is not a standalone MSIX; it cannot be installed manually");
        var installed = await appx.GetInstalledAsync(config.Claude.Update.PackageName, ct)
            ?? throw new IOException("Claude Desktop is not installed as an MSIX package");
        if (!string.Equals(identity.Name, installed.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new PackageVerificationException(
                "package name mismatch — the package is not the installed application:\n" +
                $"  package:    {identity.Name}\n" +
                $"  installed:  {installed.Name}");
        }

        if (!string.Equals(identity.Publisher, installed.Publisher, StringComparison.OrdinalIgnoreCase))
        {
            throw new PackageVerificationException(
                "publisher mismatch — the package will not install over the existing one:\n" +
                $"  package:    {identity.Publisher}\n" +
                $"  installed:  {installed.Publisher}");
        }

        var machineArch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
        };
        if (!string.Equals(identity.Architecture, machineArch, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(identity.Architecture, "neutral", StringComparison.OrdinalIgnoreCase))
        {
            throw new PackageVerificationException(
                $"architecture mismatch — the package is built for another machine:\n" +
                $"  package:    {identity.Architecture}\n" +
                $"  machine:    {machineArch}");
        }

        // an older package cannot be installed over a newer one (0x80073D06) — find out before
        // Claude is closed, not after
        if (PackageVersion.Compare(identity.Version, installed.Version) is < 0)
        {
            throw new PackageVerificationException(
                $"the package is older than the installed one ({identity.Version} < {installed.Version}) — it cannot be installed over it");
        }

        log.Info($"updater: package verified Name={identity.Name} Version={identity.Version} Arch={identity.Architecture}");
        return new VerifiedPackage(identity, installed);
    }

    /// <summary>
    /// Step "Install" (including the two-phase run on an already downloaded file): repeated Publisher
    /// verification, closing Claude (unless KeepRunning), Add-AppxPackage, version verification,
    /// deleting the package from the cache (unless KeepFile). Returns the package after install and
    /// whether its version advanced. A package of the installed version is a reinstall only with
    /// Force; otherwise nothing is closed or installed and the result is AlreadyInstalled.
    /// </summary>
    public Task<UpdateInstallResult> InstallAsync(string file, UpdateOptions options, IProgress<UpdateProgress>? progress, CancellationToken ct) =>
        InstallAsync(file, options, progress, ct, verified: null);

    /// <summary>
    /// As the public overload, reusing a package already verified by this run (and the installed
    /// state read with it) instead of verifying and reading it a second time.
    /// </summary>
    public async Task<UpdateInstallResult> InstallAsync(
        string file,
        UpdateOptions options,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct,
        VerifiedPackage? verified)
    {
        MsixIdentity identity;
        InstalledPackage before;
        if (verified is null)
        {
            var checkedPackage = await VerifyWithInstalledAsync(file, ct, options.KeepFile);
            identity = checkedPackage.Identity;
            before = checkedPackage.Installed;
        }
        else
        {
            identity = verified.Identity;
            before = verified.Installed;
        }

        if (IsInstalledVersion(identity, before.Version) && !options.Force)
        {
            log.Info($"updater: the package is the installed version {before.Version} — nothing to install");
            if (!options.KeepFile)
            {
                DiscardDownloaded(file);
            }

            return new UpdateInstallResult(before, false, AlreadyInstalled: true);
        }

        if (!options.KeepRunning)
        {
            await CloseClaudeAsync(progress, ct);
        }

        // KeepRunning keeps Claude open: the installer must not force it closed either (without
        // the flag a copy whose files are in use fails the installation instead)
        progress?.Report(new UpdateProgress(UpdatePhase.Install, 0, 0, "Add-AppxPackage"));
        try
        {
            await appx.AddPackageAsync(file, forceApplicationShutdown: !options.KeepRunning, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !options.KeepFile && IsInCache(file))
        {
            // a package the installer refused would fail every retry the same way: the next run
            // downloads it anew
            DiscardDownloaded(file);
            throw new IOException($"{ex.Message}\nThe downloaded package was removed from the cache (--keep-file keeps it).", ex);
        }

        // only a forced pass gets here with the installed version: a reinstall, not an update
        var reinstall = IsInstalledVersion(identity, before.Version);
        var after = await appx.GetInstalledAsync(config.Claude.Update.PackageName, ct) ?? before;
        var changed = !reinstall && ReachedPackageVersion(after.Version, identity.Version);
        if (!changed && !reinstall)
        {
            log.Warn($"updater: the installed version is {after.Version} after the install, not the package's {identity.Version} — check the AppX journal");
        }

        if (!options.KeepFile)
        {
            DiscardDownloaded(file);
        }

        if (changed || reinstall)
        {
            DeleteAbandonedParts();
        }

        return new UpdateInstallResult(after, changed, Reinstall: reinstall);
    }

    /// <summary>
    /// The parts of other downloads nobody is running: after a successful update they will not be
    /// resumed. Ready packages and anything deeper in the cache stay.
    /// </summary>
    private void DeleteAbandonedParts()
    {
        var cache = config.Claude.Update.CacheDir;
        try
        {
            if (!Directory.Exists(cache))
            {
                return;
            }

            foreach (var parts in Directory.EnumerateDirectories(cache, "*.msix.parts"))
            {
                var target = parts[..^".parts".Length];
                using (var held = ExclusiveFile.TryOpen(target + ".lock", FileAccess.Read))
                {
                    if (held is null)
                    {
                        continue; // a download is running into it
                    }

                    Directory.Delete(parts, recursive: true);
                }

                FileLock.DeleteQuietly(target);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Debug($"updater: cannot remove the abandoned download parts: {ex.Message}");
        }
    }

    /// <summary>The registration reached the package (or went past it — another update landed meanwhile).</summary>
    private static bool ReachedPackageVersion(string after, string package) =>
        PackageVersion.Compare(after, package) is { } order
            ? order >= 0
            : string.Equals(after, package, StringComparison.Ordinal);

    /// <summary>
    /// The package carries the installed version: an address whose path names no version (a manual
    /// --url, a changed feed format) leaves the offered version unknown until the download, so the
    /// verified manifest is what tells a reinstall from an update.
    /// </summary>
    public static bool IsInstalledVersion(MsixIdentity identity, string installedVersion) =>
        PackageVersion.Compare(identity.Version, installedVersion) is { } order
            ? order == 0
            : string.Equals(identity.Version, installedVersion, StringComparison.Ordinal);

    /// <summary>Deletes a package the updater downloaded itself; a file the user pointed at is never touched.</summary>
    public void DiscardDownloaded(string file)
    {
        if (!IsInCache(file))
        {
            return;
        }

        try
        {
            File.Delete(file);
            log.Info($"updater: package removed from cache: {file}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"updater: cannot remove the package from cache: {ex.Message}");
        }

        try
        {
            var parts = file + ".parts";
            if (Directory.Exists(parts))
            {
                Directory.Delete(parts, recursive: true);
            }

            var meta = FragmentDownloader.CompleteManifestPath(file);
            if (File.Exists(meta))
            {
                File.Delete(meta);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Debug($"updater: cannot remove the download leftovers of {file}: {ex.Message}");
        }
    }

    /// <summary>Only a package the updater downloaded itself is ours to delete — never a file the user pointed at.</summary>
    private bool IsInCache(string file)
    {
        var cache = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.Claude.Update.CacheDir));
        return Path.GetFullPath(file).StartsWith(cache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Full cycle without a pause (CLI): check -> chain -> download -> install.</summary>
    public async Task<UpdateRunResult> RunAsync(UpdateOptions options, IProgress<UpdateProgress>? progress, IProgress<ChainStep>? chainProgress, CancellationToken ct)
    {
        progress?.Report(new UpdateProgress(UpdatePhase.Check, 0, 0, "checking versions"));
        var check = await CheckAsync(options, ct);
        if (check.Installed is null)
        {
            throw new IOException("Claude Desktop is not installed as an MSIX package — there is nothing to update");
        }

        if (check.UpToDate && !options.Force)
        {
            progress?.Report(new UpdateProgress(UpdatePhase.Done, 0, 0, $"installed {check.Installed.Version} is up to date (offered {check.OfferedVersion})"));
            return new UpdateRunResult(UpdateOutcome.UpToDate, check.Installed, check.Installed, null, null);
        }

        var packageUrl = check.PackageUrl;
        if (packageUrl is null)
        {
            // neither source has an address without the chain (the feed is unreachable, the
            // journal is empty): the run raises the chain anyway — then the feed answers
            await EnsureChainAsync(chainProgress, progress, ct);
            packageUrl = await FindPackageUrlAsync(options, check.Installed.Version, ct)
                ?? throw new IOException(
                    "package URL not found: the update feed gave nothing and the AppX journal has no fresh address. " +
                    "Pass the URL explicitly (--url)");

            // the feed was out of reach for the check: now that it has answered, the offered
            // version may well be the installed one — do not download and reinstall it
            var offered = PackageUrl.ParseOfferedVersion(packageUrl);
            if (IsUpToDate(check.Installed.Version, offered) && !options.Force)
            {
                progress?.Report(new UpdateProgress(UpdatePhase.Done, 0, 0, $"installed {check.Installed.Version} is up to date (offered {offered})"));
                return new UpdateRunResult(UpdateOutcome.UpToDate, check.Installed, check.Installed, null, null);
            }
        }

        await EnsureChainAsync(chainProgress, progress, ct);
        var file = await DownloadAsync(packageUrl, progress, ct);
        var verified = await VerifyWithInstalledAsync(file, ct, options.KeepFile);
        var identity = verified.Identity;
        if (IsInstalledVersion(identity, check.Installed.Version) && !options.Force)
        {
            // the address named no version (or one the parser does not know): the package itself
            // says it is the installed release — Claude is not closed for a reinstall nobody asked for
            if (!options.KeepFile)
            {
                DiscardDownloaded(file);
            }

            progress?.Report(new UpdateProgress(UpdatePhase.Done, 0, 0, $"installed {check.Installed.Version} is up to date (the package is the same version)"));
            return new UpdateRunResult(UpdateOutcome.UpToDate, check.Installed, check.Installed, null, packageUrl);
        }

        if (options.DownloadOnly)
        {
            progress?.Report(new UpdateProgress(UpdatePhase.Done, 0, 0, $"package ready: {file}"));
            return new UpdateRunResult(UpdateOutcome.Downloaded, check.Installed, check.Installed, file, packageUrl);
        }

        var install = await InstallAsync(file, options, progress, ct, verified);
        progress?.Report(install.VersionChanged
            ? new UpdateProgress(UpdatePhase.Done, 0, 0, $"installed {check.Installed.Version} -> {install.Package.Version}")
            : new UpdateProgress(UpdatePhase.Done, 0, 0, $"installed {check.Installed.Version}: the version did not change"));
        return new UpdateRunResult(install.Outcome, check.Installed, install.Package, file, packageUrl, install.Reinstall);
    }

    /// <summary>Closing Claude: the shared close contract (window close, wait, tree kill, settle).</summary>
    private Task CloseClaudeAsync(IProgress<UpdateProgress>? progress, CancellationToken ct) =>
        ProcessCloser.CloseAsync(
            "Claude",
            "updater",
            claudeProcesses,
            config.Claude.ProcessName,
            UpdatePhase.Install,
            "closing Claude",
            progress,
            config.CloseWaitSeconds,
            config.KillSettleSeconds,
            log,
            ct);

    private static long GetFreeSpace(string directory)
    {
        try
        {
            return new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }
}

/// <summary>The package itself failed the verification (no manifest, another name, publisher or architecture, an older version).</summary>
public sealed class PackageVerificationException(string message) : IOException(message);
