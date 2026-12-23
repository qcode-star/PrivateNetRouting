using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Guard;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Watchdog;

namespace PrivateNetRouting.Core.Updater;

/// <summary>One configured distro's WSL runtime: the version it reports and whether the distro
/// is running (a stopped distro is never started just to be checked). A detail is the reason the
/// version could not be read.</summary>
public sealed record CodexWslDistroStatus(string Distro, string? Version, bool Running, string? Detail = null)
{
    /// <summary>The running distro did not tell its version: neither up to date nor stale.</summary>
    public bool Unreadable => Running && Detail is not null;

    /// <summary>Whether the runtime is the version of the Windows CLI the app carries.</summary>
    public bool Matches(string? windowsVersion) =>
        Version is not null && windowsVersion is not null
        && string.Equals(Version, windowsVersion, StringComparison.Ordinal);
}

/// <summary>
/// The WSL side of the Codex app: the Windows CLI version (the target of the distro runtime) and
/// every configured distro's runtime version. A running distro whose runtime differs — or is
/// missing — needs the update; a stopped distro is reported as such, never started, and one whose
/// version cannot be read is reported with the reason, not offered an update.
/// </summary>
public sealed record CodexWslStatus(
    string? WindowsVersion,
    IReadOnlyList<CodexWslDistroStatus> Distros,
    string? Detail = null)
{
    /// <summary>Some running configured distro runs a runtime other than the Windows CLI's (missing included).</summary>
    public bool NeedsUpdate => StaleRunning.Count > 0;

    /// <summary>Checked and current: some running distro matched and none is behind or unreadable.
    /// Not the negation of <see cref="NeedsUpdate"/>, which is false with nothing checked too.</summary>
    public bool UpToDate =>
        Distros.Any(d => d.Running && !d.Unreadable && d.Matches(WindowsVersion))
        && !NeedsUpdate && Unreadable.Count == 0;

    public IReadOnlyList<CodexWslDistroStatus> StaleRunning =>
        WindowsVersion is null
            ? []
            : Distros.Where(d => d.Running && !d.Unreadable && !d.Matches(WindowsVersion)).ToList();

    /// <summary>The running distros whose version could not be read.</summary>
    public IReadOnlyList<CodexWslDistroStatus> Unreadable => Distros.Where(d => d.Unreadable).ToList();
}

/// <summary>What the update left behind: the target version and the distro states before and after.</summary>
public sealed record CodexWslUpdateResult(
    string WindowsVersion,
    IReadOnlyList<CodexWslDistroStatus> Before,
    IReadOnlyList<CodexWslDistroStatus> After);

/// <summary>
/// The Windows CLI bundled with the installed app package — its `--version` is the version the
/// distro runtime must match (the app package version itself is a different numbering).
/// </summary>
public interface IWindowsCodexCli
{
    Task<string?> ReadVersionAsync(InstalledPackage package, CancellationToken ct);
}

/// <summary>Runs `&lt;InstallLocation&gt;\&lt;codex.wsl.windowsCliPath&gt; --version`, bounded.</summary>
public sealed class WindowsCodexCli(CodexWslConfig config) : IWindowsCodexCli
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    public async Task<string?> ReadVersionAsync(InstalledPackage package, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(package.InstallLocation))
        {
            return null;
        }

        var executable = Path.Combine(package.InstallLocation, config.WindowsCliPath);
        if (!File.Exists(executable))
        {
            return null;
        }

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("--version");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        Process? process = null;
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;
        try
        {
            process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return CodexWslUpdater.ParseVersion(stdout) ?? CodexWslUpdater.ParseVersion(stderr);
        }
        catch (OperationCanceledException)
        {
            KillQuietly(process);
            await ObserveQuietlyAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            KillQuietly(process);
            await ObserveQuietlyAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void KillQuietly(Process? process)
    {
        if (process is not null)
        {
            SystemOps.ProcessOps.KillTree(process);
        }
    }

    /// <summary>Observes the reader tasks of a killed process: a fault or cancellation is not the caller's problem.</summary>
    private static async Task ObserveQuietlyAsync(Task<string>? stdoutTask, Task<string>? stderrTask)
    {
        foreach (var task in new[] { stdoutTask, stderrTask })
        {
            if (task is null)
            {
                continue;
            }

            try
            {
                await task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // cancelled, faulted, or slow to finish after the kill: abandoned on purpose
            }
        }
    }
}

/// <summary>
/// Keeps the Codex Linux CLI inside the WSL distros in step with the Windows CLI bundled with the
/// desktop app. The desktop app provisions that runtime once and never refreshes it, while the
/// model catalog the CLI receives is gated by its version — a stale runtime misses new models
/// (the desktop app's own provisioning is not triggerable, so the application does it): the Linux
/// package is downloaded from OpenAI's release CDN through the application proxy (the host is
/// under the direct-access ban), verified against the release manifest, unpacked and installed
/// with the same layout into a fresh runtime directory whose `current` symlink is then switched.
/// </summary>
public sealed partial class CodexWslUpdater(
    AppConfig config,
    IAppxPackageSource appx,
    IWindowsCodexCli windowsCli,
    IWslProcessRunner wsl,
    HttpClient http,
    IChainSupervisor chain,
    Func<CancellationToken, Task<bool>> healthCheck,
    FileLog log,
    TimeSpan? manifestTimeout = null,
    TimeSpan? probeTimeout = null)
{
    /// <summary>The release manifest is small; a slow one is a failure, not a download to wait out.</summary>
    private static readonly TimeSpan DefaultManifestTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _manifestTimeout = manifestTimeout ?? DefaultManifestTimeout;

    /// <summary>A read-only question to WSL (the distro list, a runtime version): a hung distro
    /// must not hold the check, and with it the whole update window.</summary>
    private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _probeTimeout = probeTimeout ?? DefaultProbeTimeout;

    /// <summary>The archive entries the distro runtime consists of (the app's layout).</summary>
    private static readonly string[] NeededEntries =
    [
        "bin/codex",
        "bin/codex-code-mode-host",
        "bin/codex-exec-server",
        "codex-resources/bwrap",
        "codex-path/rg",
        "codex-package.json",
    ];

    /// <summary>The youngest a staging directory left by a killed run is removed at (longer when
    /// the configured deadline is): a younger one may belong to a concurrent run.</summary>
    private static readonly TimeSpan AbandonedStageAge = TimeSpan.FromDays(1);

    /// <summary>Whether the feature is turned on and has distros to work with.</summary>
    public bool IsConfigured =>
        config.Codex.Enabled && config.Codex.Wsl.Enabled && config.Wsl.Distros.Count > 0;

    /// <summary>Codex WSL runtime log.</summary>
    public FileLog Log => log;

    /// <summary>Reads the Windows CLI version and every configured distro's runtime version.</summary>
    public async Task<CodexWslStatus> CheckAsync(CancellationToken ct)
    {
        var package = await appx.GetInstalledAsync(config.Codex.PackageName, ct).ConfigureAwait(false);
        if (package is null)
        {
            return new CodexWslStatus(null, [], "the Codex desktop app is not installed");
        }

        var windowsVersion = await windowsCli.ReadVersionAsync(package, ct).ConfigureAwait(false);
        if (windowsVersion is null)
        {
            return new CodexWslStatus(null, [], "cannot read the CLI version from the installed app package");
        }

        var running = await RunningDistrosAsync(ct).ConfigureAwait(false);
        var distros = await Task.WhenAll(config.Wsl.Distros.Select(async distro =>
        {
            if (!running.Contains(distro.Name))
            {
                return new CodexWslDistroStatus(distro.Name, null, Running: false);
            }

            try
            {
                return new CodexWslDistroStatus(
                    distro.Name,
                    await ReadRuntimeVersionAsync(distro, ct).ConfigureAwait(false),
                    Running: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                log.Warn($"codex-wsl: cannot read the runtime version in {distro.Name}: {ex.Message}");
                return new CodexWslDistroStatus(distro.Name, null, Running: true, ex.Message);
            }
        })).ConfigureAwait(false);

        return new CodexWslStatus(windowsVersion, distros);
    }

    /// <summary>
    /// Brings the distro runtimes to the Windows CLI version: the chain is raised when the proxy
    /// is down, the Linux package of the matching target is downloaded through it (verified
    /// against the release manifest) and installed into every stale running distro. Distros that
    /// are not running are left alone — the caller can start WSL and try again. A distro whose
    /// version cannot be read is skipped unless it is the one named, then it is reinstalled.
    /// </summary>
    public async Task<CodexWslUpdateResult> UpdateAsync(
        IProgress<UpdateProgress>? progress,
        IProgress<ChainStep>? chainProgress,
        CancellationToken ct,
        string? onlyDistro = null,
        ChainRaisedLinks? raised = null)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException(
                "the Codex WSL runtime is not configured (codex.enabled / codex.wsl.enabled / wsl.distros)");
        }

        progress?.Report(new UpdateProgress(UpdatePhase.Check, 0, 0, "checking the WSL Codex runtime"));
        var before = await CheckAsync(ct).ConfigureAwait(false);
        if (before.WindowsVersion is null)
        {
            throw new IOException(before.Detail ?? "cannot determine the Windows Codex CLI version");
        }

        var selected = before.Distros
            .Where(d => d.Running
                && (onlyDistro is null
                    || string.Equals(d.Distro, onlyDistro, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (selected.Count == 0)
        {
            throw new IOException(onlyDistro is null
                ? "no configured WSL distro is running — start the distro (or open a WSL project in Codex) and try again"
                : $"the distro {onlyDistro} is not running or not configured");
        }

        // naming a distro is the way to reinstall a runtime that no longer answers
        var stale = selected
            .Where(d => !d.Matches(before.WindowsVersion) && (!d.Unreadable || onlyDistro is not null))
            .ToList();
        var skipped = string.Join("; ", selected.Except(stale).Where(d => d.Unreadable)
            .Select(d => $"{d.Distro}: {d.Detail}"));
        if (stale.Count == 0)
        {
            if (skipped.Length > 0)
            {
                throw new IOException(
                    $"cannot read the runtime version ({skipped}) — updating a distro by name reinstalls its runtime");
            }

            progress?.Report(new UpdateProgress(
                UpdatePhase.Done, 0, 0, $"the WSL runtime is up to date ({before.WindowsVersion})"));
            return new CodexWslUpdateResult(before.WindowsVersion, before.Distros, before.Distros);
        }

        if (skipped.Length > 0)
        {
            progress?.Report(new UpdateProgress(UpdatePhase.Check, 0, 0, $"skipped, version unreadable: {skipped}"));
        }

        await UpdaterChain.EnsureAsync(healthCheck, chain, chainProgress, progress, log, "codex-wsl", ct, raised)
            .ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, config.Codex.Wsl.TimeoutSeconds)));
        try
        {
            var byTarget = new Dictionary<string, List<WslDistroConfig>>(StringComparer.Ordinal);
            var staleDistros = stale.Select(status => config.Wsl.Distros.First(d =>
                string.Equals(d.Name, status.Distro, StringComparison.OrdinalIgnoreCase))).ToList();
            var targets = await Task.WhenAll(staleDistros.Select(async distro =>
            {
                var target = await ReadTargetAsync(distro, timeout.Token).ConfigureAwait(false)
                    ?? throw new IOException($"unsupported architecture in the distro {distro.Name}");
                return (Distro: distro, Target: target);
            })).ConfigureAwait(false);
            foreach (var (distro, target) in targets)
            {
                if (!byTarget.TryGetValue(target, out var list))
                {
                    byTarget[target] = list = [];
                }

                list.Add(distro);
            }

            foreach (var (target, distros) in byTarget)
            {
                var package = await EnsurePackageAsync(before.WindowsVersion, target, progress, timeout.Token)
                    .ConfigureAwait(false);
                var stage = await ExtractAsync(package, before.WindowsVersion, target, timeout.Token).ConfigureAwait(false);
                try
                {
                    foreach (var distro in distros)
                    {
                        await InstallAsync(distro, stage, before.WindowsVersion, progress, timeout.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    DeleteQuietly(stage);
                }
            }

            var after = await CheckAsync(timeout.Token).ConfigureAwait(false);
            if (after.WindowsVersion is null)
            {
                throw new IOException(
                    after.Detail ?? "cannot determine the Windows Codex CLI version after the update");
            }

            foreach (var expected in stale)
            {
                var status = after.Distros.FirstOrDefault(d =>
                    string.Equals(d.Distro, expected.Distro, StringComparison.OrdinalIgnoreCase));
                if (status is null)
                {
                    throw new IOException($"the distro {expected.Distro} is not reported after the update");
                }

                if (!status.Running)
                {
                    throw new IOException($"the distro {status.Distro} stopped during the update");
                }

                if (!status.Matches(before.WindowsVersion))
                {
                    throw new IOException(
                        $"the distro {status.Distro} reports {status.Version ?? status.Detail ?? "no version"} instead of {before.WindowsVersion}");
                }
            }

            DeleteOtherVersions(before.WindowsVersion);
            progress?.Report(new UpdateProgress(
                UpdatePhase.Done, 0, 0, $"the WSL runtime is {before.WindowsVersion}"));
            return new CodexWslUpdateResult(before.WindowsVersion, before.Distros, after.Distros);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException(
                $"the WSL runtime update did not finish within {config.Codex.Wsl.TimeoutSeconds} s");
        }
    }

    // --- versions in the distro ---

    private async Task<HashSet<string>> RunningDistrosAsync(CancellationToken ct)
    {
        try
        {
            var running = await ProbeAsync(
                token => WslDistroListing.ListAsync(wsl, "--running", token), "wsl --list", ct).ConfigureAwait(false);
            return running.ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            throw new IOException($"WSL is not available: {ex.Message}");
        }
    }

    /// <summary>Bounds one question to WSL: the timeout is an <see cref="IOException"/>, the
    /// caller's own cancellation stays a cancellation.</summary>
    private async Task<T> ProbeAsync<T>(Func<CancellationToken, Task<T>> probe, string asked, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_probeTimeout);
        try
        {
            return await probe(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"{asked} did not answer within {_probeTimeout.TotalSeconds:0.#} s");
        }
    }

    /// <summary>The distro runtime version; null — the runtime is not installed. A probe that
    /// fails or names no version is an <see cref="IOException"/>.</summary>
    private async Task<string?> ReadRuntimeVersionAsync(WslDistroConfig distro, CancellationToken ct)
    {
        var script = WslConfigGuard.NormalizeLf($$"""
            set -eu
            runtime="$HOME/{{ShellQuoting.BashDoubleQuote(config.Codex.Wsl.RuntimeRoot.Trim().Trim('/'))}}/current/codex"
            if [ ! -x "$runtime" ]; then
                printf '%s\n' PNR-NOCODEX
                exit 0
            fi
            "$runtime" --version
            """);
        var result = await ProbeAsync(
            token => wsl.RunWithResultAsync(
                ["-d", distro.Name, "-u", distro.User, "--", "bash", "-s"], script, Encoding.UTF8, token),
            $"the distro {distro.Name}",
            ct).ConfigureAwait(false);
        // wsl.exe reports its own failures in UTF-16: the NULs are dropped
        var output = result.Combined.Replace("\0", "");
        if (result.ExitCode != 0)
        {
            throw new IOException($"the version probe failed (exit {result.ExitCode}): {Tail(output)}");
        }

        if (output.Contains("PNR-NOCODEX", StringComparison.Ordinal))
        {
            return null;
        }

        return ParseVersion(output)
            ?? throw new IOException($"the version probe named no version: {Tail(output)}");
    }

    /// <summary>The runtime target of the distro (the CPU architecture its package is built for).</summary>
    private async Task<string?> ReadTargetAsync(WslDistroConfig distro, CancellationToken ct)
    {
        var result = await ProbeAsync(
            token => wsl.RunWithResultAsync(
                ["-d", distro.Name, "-u", distro.User, "--", "bash", "-s"], "uname -m\n", Encoding.UTF8, token),
            $"the distro {distro.Name}",
            ct).ConfigureAwait(false);
        var arch = result.StandardOutput.Replace("\0", "").Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0);
        if (result.ExitCode != 0 || arch is null)
        {
            throw new IOException(
                $"the architecture probe of the distro {distro.Name} failed (exit {result.ExitCode}): {Tail(result.Combined.Replace("\0", ""))}");
        }

        return TargetForArch(arch);
    }

    // --- download and unpack ---

    private async Task<string> EnsurePackageAsync(
        string version,
        string target,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct)
    {
        var fileName = $"codex-package-{target}.tar.gz";
        var baseUrl = config.Codex.Wsl.ReleaseBaseUrl.TrimEnd('/');
        var releaseUrl = $"{baseUrl}/{Uri.EscapeDataString(version)}/release.json";

        string manifest;
        using (var manifestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            manifestTimeout.CancelAfter(_manifestTimeout);
            try
            {
                manifest = await http.GetStringAsync(releaseUrl, manifestTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException(
                    $"the release manifest did not arrive within {_manifestTimeout.TotalSeconds:0} s");
            }
        }

        var sha256 = FindPackageDigest(manifest, version, fileName)
            ?? throw new IOException(
                $"the release manifest of {version} names no {fileName} (or its tag/digest is wrong)");

        var directory = Path.Combine(config.Codex.Wsl.CacheDir, version);
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, fileName);
        var digestFile = file + ".sha256";
        var cacheLock = await FileLock.AcquireAsync(file, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(file))
            {
                // the sidecar records the hash the cached file was verified with: a hit skips the
                // full-file hash; a missing/different record re-hashes before deciding
                var trusted = false;
                if (File.Exists(digestFile))
                {
                    try
                    {
                        trusted = string.Equals(
                            (await File.ReadAllTextAsync(digestFile, ct).ConfigureAwait(false)).Trim(),
                            sha256,
                            StringComparison.OrdinalIgnoreCase);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }

                if (!trusted)
                {
                    trusted = string.Equals(await Sha256Async(file, ct).ConfigureAwait(false), sha256, StringComparison.OrdinalIgnoreCase);
                    if (trusted)
                    {
                        AtomicFile.Write(digestFile, sha256 + "\n");
                    }
                }

                if (trusted)
                {
                    log.Debug($"codex-wsl: reusing the cached package {file}");
                    return file;
                }

                log.Info($"codex-wsl: cached package {file} does not match its sha256 - downloading it again");
                TryDeleteFileQuietly(file);
                TryDeleteFileQuietly(digestFile);
            }

            // under the file lock no other download of this package runs: what is here was left by a killed one
            foreach (var leftover in Directory.EnumerateFiles(directory, fileName + ".*.part"))
            {
                TryDeleteFileQuietly(leftover);
            }

            var url = $"{baseUrl}/{Uri.EscapeDataString(version)}/{fileName}";
            log.Info($"codex-wsl: downloading {url}");
            using var response = await http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            var temporary = file + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var destination = File.Create(temporary))
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[81920];
                    long done = 0;
                    var lastReport = DateTimeOffset.MinValue;
                    int read;
                    while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, read);
                        done += read;
                        if (total > 0 && DateTimeOffset.UtcNow - lastReport >= TimeSpan.FromMilliseconds(250))
                        {
                            lastReport = DateTimeOffset.UtcNow;
                            progress?.Report(new UpdateProgress(UpdatePhase.Download, total, done, $"downloading {fileName}"));
                        }
                    }

                    var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
                    if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException($"the downloaded {fileName} does not match its sha256 ({actual} != {sha256})");
                    }
                }

                File.Move(temporary, file, overwrite: true);
            }
            finally
            {
                TryDeleteFileQuietly(temporary);
            }

            TryDeleteFileQuietly(file + ".part"); // a leftover of the old fixed temp name
            AtomicFile.Write(digestFile, sha256 + "\n");
            progress?.Report(new UpdateProgress(UpdatePhase.Download, total, total, $"downloaded {fileName}"));
            return file;
        }
        finally
        {
            // released first: an open lock file cannot be deleted
            await cacheLock.DisposeAsync().ConfigureAwait(false);
            FileLock.DeleteQuietly(file);
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Unpacks only the runtime entries of the package into a staging directory of this
    /// run on the Windows filesystem (the distro copies them through /mnt); a failure removes
    /// it.</summary>
    private async Task<string> ExtractAsync(string package, string version, string target, CancellationToken ct)
    {
        DeleteAbandonedStages();
        var root = Path.Combine(config.Codex.Wsl.CacheDir, version, $"{target}-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await UnpackAsync(package, root, version, target, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is InvalidDataException or EndOfStreamException or FormatException or BrokenPackageException)
        {
            // the package itself is at fault (not the disk or the staging folder): the next run downloads it anew
            DeleteQuietly(root);
            await DiscardPackageAsync(package, ct).ConfigureAwait(false);
            throw;
        }
        catch
        {
            DeleteQuietly(root);
            throw;
        }

        return root;
    }

    private async Task DiscardPackageAsync(string package, CancellationToken ct)
    {
        try
        {
            var cacheLock = await FileLock.AcquireAsync(package, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            try
            {
                log.Warn($"codex-wsl: discarding the broken package {package}");
                TryDeleteFileQuietly(package);
                TryDeleteFileQuietly(package + ".sha256");
            }
            finally
            {
                await cacheLock.DisposeAsync().ConfigureAwait(false);
                FileLock.DeleteQuietly(package);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // the unpack error is the one to report
            log.Warn($"codex-wsl: cannot discard {package}: {ex.Message}");
        }
    }

    /// <summary>The package does not hold what a runtime of this release must.</summary>
    private sealed class BrokenPackageException(string message, Exception? inner = null) : IOException(message, inner);

    /// <summary>
    /// The cache of the other releases, after a successful update. Only directories named like a
    /// version are ours; one another run still downloads into or installs from stays.
    /// </summary>
    private void DeleteOtherVersions(string current)
    {
        var cutoff = DateTime.UtcNow - AbandonedStageAge;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(config.Codex.Wsl.CacheDir))
            {
                var name = Path.GetFileName(directory);
                if (string.Equals(name, current, StringComparison.OrdinalIgnoreCase) || !VersionDirectoryName().IsMatch(name)
                    || Directory.EnumerateFiles(directory, "*.lock").Any(IsHeld)
                    || Directory.EnumerateDirectories(directory, "*-linux-musl-stage*").Any(stage => Directory.GetLastWriteTimeUtc(stage) >= cutoff))
                {
                    continue;
                }

                DeleteQuietly(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Debug($"codex-wsl: cannot clean the old releases out of the cache: {ex.Message}");
        }
    }

    private static bool IsHeld(string lockFile)
    {
        using var stream = ExclusiveFile.TryOpen(lockFile, FileAccess.Read);
        return stream is null;
    }

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?\z")]
    private static partial Regex VersionDirectoryName();

    private void DeleteAbandonedStages()
    {
        var deadline = TimeSpan.FromSeconds(config.Codex.Wsl.TimeoutSeconds);
        var cutoff = DateTime.UtcNow - (deadline > AbandonedStageAge ? deadline : AbandonedStageAge);
        try
        {
            foreach (var versionDirectory in Directory.EnumerateDirectories(config.Codex.Wsl.CacheDir))
            {
                foreach (var stage in Directory.EnumerateDirectories(versionDirectory, "*-linux-musl-stage*"))
                {
                    if (Directory.GetLastWriteTimeUtc(stage) < cutoff)
                    {
                        DeleteQuietly(stage);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Debug($"codex-wsl: cannot look for abandoned staging directories: {ex.Message}");
        }
    }

    private static async Task UnpackAsync(
        string package,
        string root,
        string version,
        string target,
        CancellationToken ct)
    {
        var wanted = new HashSet<string>(NeededEntries, StringComparer.Ordinal);
        await using (var file = File.OpenRead(package))
        await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
        using (var tar = new TarReader(gzip))
        {
            TarEntry? entry;
            while ((entry = await tar.GetNextEntryAsync(cancellationToken: ct).ConfigureAwait(false)) is not null)
            {
                var name = entry.Name.Replace('\\', '/').TrimStart('.', '/');
                if (!wanted.Contains(name)
                    || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                {
                    continue;
                }

                var path = Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? root);
                await entry.ExtractToFileAsync(path, overwrite: true, cancellationToken: ct).ConfigureAwait(false);
            }
        }

        foreach (var name in NeededEntries)
        {
            if (!File.Exists(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar))))
            {
                throw new BrokenPackageException($"the package {package} has no {name}");
            }
        }

        await VerifyPackageJsonAsync(Path.Combine(root, "codex-package.json"), version, target, ct).ConfigureAwait(false);
    }

    private static async Task VerifyPackageJsonAsync(string path, string version, string target, CancellationToken ct)
    {
        var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new BrokenPackageException($"the package describes itself with invalid JSON: {ex.Message}", ex);
        }

        using var document = parsed;
        var root = document.RootElement;
        var foundVersion = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
        var foundTarget = root.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString()
            : null;
        if (!string.Equals(foundVersion, version, StringComparison.Ordinal)
            || !string.Equals(foundTarget, target, StringComparison.Ordinal))
        {
            throw new BrokenPackageException(
                $"the package describes {foundVersion ?? "?"} / {foundTarget ?? "?"} instead of {version} / {target}");
        }
    }

    // --- install into the distro ---

    private async Task InstallAsync(
        WslDistroConfig distro,
        string stage,
        string version,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct)
    {
        log.Info($"codex-wsl: installing {version} into {distro.Name}");
        progress?.Report(new UpdateProgress(UpdatePhase.Install, 0, 0, $"installing {version} into {distro.Name}"));
        var script = BuildInstallScript(
            config.Codex.Wsl.RuntimeRoot,
            stage,
            $"runtime-{Guid.NewGuid():D}");
        var output = await wsl.RunAsync(
            ["-d", distro.Name, "-u", distro.User, "--", "bash", "-s"], script, Encoding.UTF8, ct).ConfigureAwait(false);
        if (!output.Contains("PNR-OK", StringComparison.Ordinal))
        {
            throw new IOException($"the WSL runtime install into {distro.Name} failed: {Tail(output)}");
        }

        var after = await ReadRuntimeVersionAsync(distro, ct).ConfigureAwait(false);
        if (!string.Equals(after, version, StringComparison.Ordinal))
        {
            throw new IOException(
                $"the installed runtime in {distro.Name} reports {after ?? "no version"} instead of {version}");
        }

        log.Info($"codex-wsl: {distro.Name} runs {version}");
    }

    /// <summary>
    /// The install script the desktop app itself uses: a fresh runtime directory with the five
    /// files, an atomic `current` switch, and the older runtimes dropped (each is hundreds of MB;
    /// the previous one is kept as a fallback). LF-only — a distro bash dies on CRLF while wsl.exe
    /// still exits 0.
    /// </summary>
    internal static string BuildInstallScript(string runtimeRoot, string windowsStage, string runtimeName)
    {
        var root = ShellQuoting.BashDoubleQuote(runtimeRoot.Trim().Trim('/'));
        var stage = ShellQuoting.BashSingleQuote(windowsStage);
        return WslConfigGuard.NormalizeLf($$"""
            set -eu
            umask 077
            stage=$(wslpath -u {{stage}})
            root="$HOME/{{root}}"
            install_dir="$root/{{runtimeName}}"
            mkdir -p -- "$root"
            mkdir -m 700 -- "$install_dir"
            trap 'rm -rf -- "$install_dir"' EXIT
            mkdir -p -- "$install_dir/codex-resources"
            cp -- "$stage/bin/codex" "$install_dir/codex"
            cp -- "$stage/bin/codex-code-mode-host" "$install_dir/codex-code-mode-host"
            cp -- "$stage/bin/codex-exec-server" "$install_dir/codex-exec-server"
            cp -- "$stage/codex-resources/bwrap" "$install_dir/codex-resources/bwrap"
            cp -- "$stage/codex-path/rg" "$install_dir/rg"
            chmod 755 -- "$install_dir/codex" "$install_dir/codex-code-mode-host" "$install_dir/codex-exec-server" "$install_dir/codex-resources/bwrap" "$install_dir/rg"
            version=$("$install_dir/codex" --version)
            if [ -z "$version" ]; then
                echo "the installed codex reported no version" >&2
                exit 1
            fi
            ln -s -- "$install_dir" "$install_dir/current"
            mv -Tf -- "$install_dir/current" "$root/current"
            trap - EXIT
            ls -1dt -- "$root"/runtime-* 2>/dev/null | tail -n +3 | while IFS= read -r old; do rm -rf -- "$old"; done || true
            printf 'PNR-OK %s\n' "$version"
            """);
    }

    // --- parsing helpers ---

    /// <summary>The version token of a `codex-cli X` banner (or a bare X), null when there is none.</summary>
    internal static string? ParseVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var lines = output.Split('\n').Select(line => line.Trim().Trim('\0')).ToList();
        foreach (var line in lines)
        {
            var index = line.IndexOf("codex-cli ", StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                continue;
            }

            var token = line[(index + "codex-cli ".Length)..].Trim().Split(' ', '\t')[0];
            return LooksLikeVersion(token) ? token : null;
        }

        foreach (var line in lines)
        {
            var token = line.Split(' ', '\t')[0];
            if (LooksLikeVersion(token))
            {
                return token;
            }
        }

        return null;
    }

    private static bool LooksLikeVersion(string token) =>
        token.Length > 0
        && char.IsDigit(token[0])
        && token.Contains('.')
        && token.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_');

    /// <summary>The release target of the distro CPU architecture.</summary>
    internal static string? TargetForArch(string? arch) => arch?.Trim().ToLowerInvariant() switch
    {
        "x86_64" or "amd64" => "x86_64-unknown-linux-musl",
        "aarch64" or "arm64" => "aarch64-unknown-linux-musl",
        _ => null,
    };

    /// <summary>The sha256 of the named asset from a release.json (the tag must name the version);
    /// null — the text is not that manifest, not even JSON included.</summary>
    internal static string? FindPackageDigest(string json, string version, string assetName)
    {
        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using var document = parsed;
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("tag_name", out var tag)
            || tag.ValueKind != JsonValueKind.String
            || !string.Equals(tag.GetString(), $"rust-v{version}", StringComparison.Ordinal))
        {
            return null;
        }

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object
                || !asset.TryGetProperty("name", out var name)
                || name.ValueKind != JsonValueKind.String
                || !string.Equals(name.GetString(), assetName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!asset.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var text = digest.GetString() ?? "";
            if (text.Length == 0)
            {
                return null;
            }

            const string prefix = "sha256:";
            return text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? text[prefix.Length..] : text;
        }

        return null;
    }

    private static async Task<string> Sha256Async(string file, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    private static string Tail(string output) =>
        output.Length <= 600 ? output.Trim() : "…" + output[^600..].Trim();

    private void DeleteQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Debug($"codex-wsl: cannot remove the staging directory {directory}: {ex.Message}");
        }
    }
}
