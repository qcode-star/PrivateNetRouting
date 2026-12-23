using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;

namespace PrivateNetRouting.Core.Updater;

/// <summary>Result of the Codex update check: what is installed, whether the Store offers more,
/// and the offered version when OpenAI's manifest answered (it rides the live proxy chain only).</summary>
public sealed record CodexUpdateCheck(
    InstalledPackage Installed,
    bool UpdateAvailable,
    bool StoreUnavailable,
    string? OfferedVersion = null);

/// <summary>
/// Codex desktop app update through the Microsoft Store: the check asks the Store catalog
/// (no chain, no UAC, the Store CDN is not part of the ban), the update hands the package
/// family name to the Store and polls the install item until it completes. The desktop app
/// is closed first — a running app keeps the Store from registering the new package.
/// The Store answer carries no version string: the offered version is named by OpenAI's own
/// manifest (reachable only through the proxy chain), and its absence never hides an update.
/// </summary>
public sealed class CodexUpdater(
    AppConfig config,
    IAppxPackageSource appx,
    IStoreUpdateSource store,
    IClaudeProcessSource processes,
    ICodexVersionManifest versionManifest,
    FileLog log,
    TimeSpan? installedRecheckInterval = null,
    TimeSpan? statusReadTimeout = null,
    TimeSpan? appxReadTimeout = null)
{
    /// <summary>Status poll period while the Store moves the update along.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long one status query may block before the Store item counts as unresponsive.</summary>
    private static readonly TimeSpan DefaultStatusReadTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How often the installed version is re-read while the Store item is in flight: the Store
    /// installs the package itself, and its item can stop reporting progress (or stop answering)
    /// while the new version is already registered.
    /// </summary>
    private static readonly TimeSpan DefaultInstalledRecheckInterval = TimeSpan.FromSeconds(10);

    /// <summary>How long one `Get-AppxPackage` query may take.</summary>
    private static readonly TimeSpan DefaultAppxReadTimeout = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _appxReadTimeout = appxReadTimeout ?? DefaultAppxReadTimeout;

    private readonly TimeSpan _statusReadTimeout = statusReadTimeout ?? DefaultStatusReadTimeout;

    private readonly TimeSpan _installedRecheckInterval =
        installedRecheckInterval ?? DefaultInstalledRecheckInterval;

    /// <summary>Codex updater log.</summary>
    public FileLog Log => log;

    public bool IsCodexRunning() => ProcessCloser.IsRunning(processes, config.Codex.ProcessName);

    public async Task<CodexUpdateCheck> CheckAsync(CancellationToken ct)
    {
        var installed = await ReadInstalledAsync(ct, CancellationToken.None).ConfigureAwait(false)
            ?? throw new IOException(
                $"Codex desktop app is not installed as an MSIX package ({config.Codex.PackageName})");
        try
        {
            var available = await store.HasUpdateAsync(config.Codex.Update.StoreProductId, ct).ConfigureAwait(false);
            if (available)
            {
                var offered = await versionManifest.FindOfferedVersionAsync(ct).ConfigureAwait(false);
                log.Info($"codex-updater: update available (installed {installed.Version}, offered {offered ?? "?"})");
                return new CodexUpdateCheck(installed, UpdateAvailable: true, StoreUnavailable: false, offered);
            }

            log.Info($"codex-updater: installed {installed.Version} is up to date");
            return new CodexUpdateCheck(installed, UpdateAvailable: false, StoreUnavailable: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Warn($"codex-updater: Store update search failed: {ex.Message}");
            return new CodexUpdateCheck(installed, UpdateAvailable: false, StoreUnavailable: true);
        }
    }

    /// <summary>
    /// Full update: close the app, queue the Store update, poll until the Store reports the
    /// new package registered. The queued install item is handed to <paramref name="onHandle"/>
    /// as soon as it exists (the caller can cancel it); the callback runs on a thread-pool
    /// thread, so a UI caller must marshal its work to the dispatcher. The poll continues until
    /// the Store finishes or the deadline (queueing included) passes. Returns the package after the update and whether its version advanced
    /// (a Store item that completes without registering a new version is NoChange, not a success).
    /// </summary>
    public async Task<UpdateInstallResult> UpdateAsync(
        IProgress<UpdateProgress>? progress,
        CancellationToken ct,
        Action<IStoreInstallHandle>? onHandle = null)
    {
        var installed = await ReadInstalledAsync(ct, CancellationToken.None).ConfigureAwait(false)
            ?? throw new IOException(
                $"Codex desktop app is not installed as an MSIX package ({config.Codex.PackageName})");
        if (string.IsNullOrWhiteSpace(installed.PackageFamilyName))
        {
            throw new IOException($"the installed package has no PackageFamilyName — cannot address the Store update");
        }

        await CloseCodexAsync(progress, ct).ConfigureAwait(false);

        log.Info($"codex-updater: queuing the Store update for {installed.PackageFamilyName}");
        var timeoutSeconds = Math.Max(1, config.Codex.Update.UpdateTimeoutSeconds);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        using var deadlineSource = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var handle = await StartItemAsync(installed.PackageFamilyName, timeoutSeconds, ct, deadlineSource.Token)
            .ConfigureAwait(false);
        if (handle is null)
        {
            // the check saw an update, but by now the Store offers none (it may have installed it
            // itself meanwhile): Codex is closed already, so say what happened instead of failing blindly
            log.Warn($"codex-updater: the Store queued no update for {installed.PackageFamilyName}");
            throw new IOException(
                "the Store queued no update for Codex (none is offered any more — it may already be installed); "
                + "Codex was closed for the update, start it again");
        }

        var nextInstalledCheck = DateTimeOffset.UtcNow + _installedRecheckInterval;
        var statusPoller = new StatusPoller(handle, _statusReadTimeout, log);
        var itemSettled = false;
        try
        {
            onHandle?.Invoke(handle);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // null - no answer yet: a poll that may never return cannot be the only progress
                // source, so meanwhile the installed version below is the one to follow
                var status = await statusPoller.ReadAsync(ct).ConfigureAwait(false);
                if (status is not null)
                {
                    Report(progress, status);
                    switch (status.Phase)
                    {
                        case StoreInstallPhase.Completed:
                            itemSettled = true; // nothing left to cancel, however the re-read ends
                            var after = await ReadInstalledAsync(ct, CancellationToken.None).ConfigureAwait(false) ?? installed;
                            var changed = IsVersionAdvance(installed.Version, after.Version);
                            if (changed)
                            {
                                log.Info($"codex-updater: installed {installed.Version} -> {after.Version}");
                            }
                            else
                            {
                                log.Warn("codex-updater: version did not change after the Store update — the Store may need another pass");
                            }

                            progress?.Report(changed
                                ? new UpdateProgress(UpdatePhase.Done, 0, 0, $"installed {installed.Version} -> {after.Version}")
                                : new UpdateProgress(UpdatePhase.Done, 0, 0, $"installed {installed.Version}: the version did not change"));
                            return new UpdateInstallResult(after, changed);

                        case StoreInstallPhase.Error:
                            throw new IOException($"the Store failed to update Codex: {status.Error ?? "unknown error"}");

                        case StoreInstallPhase.Canceled:
                            throw new IOException("the Store canceled the Codex update");
                    }
                }

                // the Store registers the package itself: a version advance is the update having
                // happened, even when the item keeps showing the same download percentage
                if (DateTimeOffset.UtcNow >= nextInstalledCheck)
                {
                    nextInstalledCheck = DateTimeOffset.UtcNow + _installedRecheckInterval;
                    var advanced = await ReadAdvancedAsync(installed, ct, deadlineSource.Token).ConfigureAwait(false);
                    if (advanced is not null)
                    {
                        itemSettled = true;
                        return FinishObserved(progress, installed, advanced);
                    }
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    break;
                }

                await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            }

            // the deadline passed, but the Store may have installed the package without reporting
            // it: look at the registered version before canceling the queued item
            var late = await ReadAdvancedAsync(installed, ct, CancellationToken.None).ConfigureAwait(false);
            if (late is not null)
            {
                itemSettled = true;
                return FinishObserved(progress, installed, late);
            }

            itemSettled = true;
            await CancelItemAsync(handle).ConfigureAwait(false);
            log.Warn("codex-updater: the timed-out Store update was canceled");
            throw new IOException($"the Store update did not finish within {timeoutSeconds} s — check the Store app");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // the caller gave up (Stop, or the window closed): the Store item is queued in the
            // system and would keep downloading and installing without anyone watching
            if (!itemSettled)
            {
                await CancelItemAsync(handle).ConfigureAwait(false);
            }

            log.Info("codex-updater: the Store update was canceled");
            throw;
        }
        catch
        {
            if (!itemSettled)
            {
                await CancelItemAsync(handle).ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>
    /// Re-reads the installed version while the Store item is in flight; a version different from
    /// the one seen before the update means the Store has installed the package. A failed read is
    /// not an error of the run — the next check tries again.
    /// </summary>
    private async Task<InstalledPackage?> ReadAdvancedAsync(
        InstalledPackage before,
        CancellationToken ct,
        CancellationToken deadline)
    {
        try
        {
            var after = await ReadInstalledAsync(ct, deadline).ConfigureAwait(false);
            return after is not null && IsVersionAdvance(before.Version, after.Version)
                ? after
                : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Debug($"codex-updater: cannot re-read the installed package: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// One `Get-AppxPackage` query, ended by its own bound or the run's <paramref name="deadline"/>
    /// (both an <see cref="IOException"/>); the caller's cancellation stays a cancellation.
    /// </summary>
    private async Task<InstalledPackage?> ReadInstalledAsync(CancellationToken ct, CancellationToken deadline)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline);
        bound.CancelAfter(_appxReadTimeout);
        try
        {
            return await appx.GetInstalledAsync(config.Codex.PackageName, bound.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("Get-AppxPackage did not answer in time");
        }
    }

    /// <summary>Queues the Store item under the run's deadline; the source cancels an item that
    /// arrives after the token.</summary>
    private async Task<IStoreInstallHandle?> StartItemAsync(
        string packageFamilyName,
        int timeoutSeconds,
        CancellationToken ct,
        CancellationToken deadline)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline);
        try
        {
            return await store.StartUpdateAsync(packageFamilyName, bound.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            log.Warn("codex-updater: the Store did not queue the update in time");
            throw new IOException(
                $"the Store update did not finish within {timeoutSeconds} s — check the Store app; "
                + "Codex was closed for the update, start it again");
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            log.Warn("codex-updater: the Store cancelled the update before queueing it");
            throw new IOException(
                "the Store cancelled the update; Codex was closed for the update, start it again", ex);
        }
    }

    /// <summary>A version advance seen while the Store item was still in flight: the update is
    /// done, even though the item itself never reported the completion.</summary>
    private UpdateInstallResult FinishObserved(
        IProgress<UpdateProgress>? progress,
        InstalledPackage before,
        InstalledPackage after)
    {
        log.Info($"codex-updater: installed {before.Version} -> {after.Version} "
            + "(the Store item did not report the completion)");
        progress?.Report(new UpdateProgress(
            UpdatePhase.Done,
            0,
            0,
            $"installed {before.Version} -> {after.Version}"));
        return new UpdateInstallResult(after, VersionChanged: true);
    }

    /// <summary>
    /// Best-effort cancel: the item may have stopped answering, and Cancel is a synchronous Store
    /// call as well — the run must not wait on it forever.
    /// </summary>
    private async Task CancelItemAsync(IStoreInstallHandle handle)
    {
        try
        {
            await Task.Run(handle.Cancel).WaitAsync(_statusReadTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            log.Warn("codex-updater: the Store did not answer the cancel request in time");
        }
        catch (Exception ex)
        {
            log.Warn($"codex-updater: cannot cancel the Store item: {ex.Message}");
        }
    }

    /// <summary>Whether the registered version moved forward (same versions in other formats are equal).</summary>
    private static bool IsVersionAdvance(string before, string after) =>
        PackageVersion.Compare(after, before) is { } order
            ? order > 0
            : !string.Equals(after, before, StringComparison.Ordinal);

    private static void Report(IProgress<UpdateProgress>? progress, StoreInstallStatus status)
    {
        if (progress is null)
        {
            return;
        }

        var phase = status.Phase == StoreInstallPhase.Installing ? UpdatePhase.Install : UpdatePhase.Download;
        progress.Report(new UpdateProgress(phase, (long)status.TotalBytes, (long)status.DoneBytes,
            $"{status.Phase.ToString().ToLowerInvariant()} {status.Percent:0}%"));
    }

    /// <summary>
    /// Closing Codex: the shared close contract (window close, wait, tree kill, settle). Reported as
    /// the Check phase deliberately: the window moves to its install step on the first Install
    /// report and from then on ignores the Store's download progress.
    /// </summary>
    private Task CloseCodexAsync(IProgress<UpdateProgress>? progress, CancellationToken ct) =>
        ProcessCloser.CloseAsync(
            "Codex",
            "codex-updater",
            processes,
            config.Codex.ProcessName,
            UpdatePhase.Check,
            "closing Codex",
            progress,
            config.CloseWaitSeconds,
            config.KillSettleSeconds,
            log,
            ct);

    /// <summary>
    /// Status queries with a bound: the synchronous WinRT call can block while the Store service is
    /// busy with the install, and such a call must not freeze the update window past its deadline.
    /// An overdue query stays the only one in flight: blocked calls do not pile up, and the polling
    /// resumes once it returns, so a later Store error is still seen.
    /// </summary>
    private sealed class StatusPoller(IStoreInstallHandle handle, TimeSpan timeout, FileLog log)
    {
        private Task<StoreInstallStatus>? _overdue;
        private bool _warned;

        /// <summary>The current status; null — the item has not answered (yet).</summary>
        public async Task<StoreInstallStatus?> ReadAsync(CancellationToken ct)
        {
            if (_overdue is { } overdue)
            {
                if (!overdue.IsCompleted)
                {
                    return null;
                }

                _overdue = null;
                if (overdue.IsCompletedSuccessfully)
                {
                    log.Debug("codex-updater: the Store item answers status queries again");
                    return await overdue.ConfigureAwait(false);
                }

                // a query that hung first says little by failing: a fresh one decides
                log.Debug($"codex-updater: the overdue status query failed: {overdue.Exception?.GetBaseException().Message}");
            }

            var query = Task.Run(handle.GetStatus, ct);
            try
            {
                return await query.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _overdue = query;
                if (!_warned)
                {
                    _warned = true;
                    log.Warn("codex-updater: the Store item does not answer a status query — "
                        + "following the installed version until it does");
                }

                return null;
            }
        }
    }
}
