using System.Diagnostics;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Core.Watchdog;

/// <summary>
/// Lifecycle of the idle stopper as seen from the outside. The GUI toggle starts a detached
/// worker — the same executable with the --watchdog-worker marker, spawned through cmd with
/// file redirection — that outlives the application and switches itself off after the idle
/// stop (WatchdogWorker); the foreground `pnr watchdog` command is the same stopper in a
/// terminal. Liveness is read from process command lines; the stop kills only the processes
/// identified this way. The stopper is never registered for autostart (rule #4 of AGENTS.md):
/// it exists only after an explicit start and disappears after doing its job.
/// </summary>
public sealed class WatchdogSupervisor(
    WatchdogConfig config,
    IProcessFinder processes,
    FileLog log,
    Func<string, string?, string, int?>? spawnWorker = null,
    Action<int>? killProcess = null,
    Func<string?>? currentExePath = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    ProfileContext? profile = null)
{
    /// <summary>Marker of the detached worker in the command line; the same marker identifies the worker on stop.</summary>
    public const string WorkerMarker = "--watchdog-worker";

    /// <summary>The foreground CLI stopper: the `pnr watchdog` process (as in diagnostics).</summary>
    public const string CliProcessName = "pnr.exe";

    /// <summary>Executables of this installation that can host the worker (the GUI exe and the CLI exe); WMI names carry the extension.</summary>
    public static readonly IReadOnlyList<string> WorkerHostNames = ["PrivateNetRouting.App.exe", CliProcessName];

    private readonly ProfileContext _profile = profile ?? ProfileContext.Default;

    private readonly Func<string, string?, string, int?> _spawnWorker =
        spawnWorker ?? ((commandLine, stdoutPath, stderrPath) => ProcessOps.StartViaCmd(commandLine, stdoutPath, stderrPath)?.Id ?? 0);

    /// <summary>Test seam; null in production — the stop pins the OS process handle instead.</summary>
    private readonly Action<int>? _killProcess = killProcess;

    private readonly Func<string?> _currentExePath =
        currentExePath ?? (() => Environment.ProcessPath);

    /// <summary>How often a start looks for the freshly spawned worker.</summary>
    private static readonly TimeSpan StartPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <summary>The CLI command of the foreground stopper (`pnr watchdog`).</summary>
    public const string CliCommand = "watchdog";

    /// <summary>
    /// Pids of the running stoppers: our executables with the worker marker, plus the CLI form. A
    /// static helper — diagnostics reads the same truth. The WMI lookup is a substring prefilter;
    /// the command line is then split into arguments and must carry the marker as an argument of its
    /// own (the GUI exe takes it anywhere, pnr — as its first argument after the global options) or
    /// be `pnr watchdog` — `pnr logs show watchdog` is not a stopper. The stopper's executable must
    /// also live in this installation, and the stopper must belong to the same profile: another
    /// profile's stopper carries the same image name and marker.
    /// </summary>
    public static IReadOnlyList<int> FindStopperPids(IProcessFinder finder, string? ourDirectory = null, string? profile = null) =>
        FindStoppers(finder, ourDirectory, profile).Select(stopper => stopper.Pid).ToList();

    /// <summary>The running stoppers (as FindStopperPids) with their form: the foreground `pnr watchdog` or a detached worker.</summary>
    public static IReadOnlyList<RunningStopper> FindStoppers(IProcessFinder finder, string? ourDirectory = null, string? profile = null)
    {
        var names = WorkerHostNames.Append(CliProcessName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var directory = ourDirectory ?? Path.GetDirectoryName(Environment.ProcessPath);
        var stoppers = new List<RunningStopper>();
        foreach (var process in finder.FindByNames(names))
        {
            var name = ProcessNameOf(process.CommandLine);
            if (name is null
                || !IsStopperCommandLine(name, process.CommandLine)
                || !IsOurInstallation(process.CommandLine, directory)
                || !BelongsToProfile(process.CommandLine, profile)
                || stoppers.Any(stopper => stopper.Pid == process.Id))
            {
                continue;
            }

            stoppers.Add(new RunningStopper(process.Id, IsForegroundCommandLine(name, process.CommandLine)));
        }

        return stoppers;
    }

    private static string? ProcessNameOf(string commandLine)
    {
        var arguments = SplitArguments(commandLine);
        if (arguments.Count == 0)
        {
            return null;
        }

        var name = Path.GetFileName(arguments[0]);
        return name.Length > 0 && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name + ".exe"
            : name;
    }

    /// <summary>
    /// The stopper belongs to the profile: its command line names them (a worker spawned by a
    /// profile) or carries none (the default profile). This is what keeps one profile's Stop, the
    /// chain-stopped hook and the GUI status off another profile's stopper.
    /// </summary>
    internal static bool BelongsToProfile(string commandLine, string? profile)
    {
        var owner = AppProfile.NameFromArguments(SplitArguments(commandLine)) ?? AppProfile.DefaultName;
        return string.Equals(owner, profile ?? AppProfile.DefaultName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The foreground CLI form: `pnr watchdog` (the CLI with the worker marker is a detached worker).</summary>
    internal static bool IsForegroundCommandLine(string processName, string commandLine)
    {
        var arguments = AppProfile.WithoutOption(SplitArguments(commandLine));
        return string.Equals(processName, CliProcessName, StringComparison.OrdinalIgnoreCase)
            && arguments.Count >= 2
            && arguments[1] == CliCommand;
    }

    /// <summary>
    /// The stopper's executable lives in this installation (the same directory as this process's
    /// exe). A command line without a directory (started through PATH) or with a relative one
    /// cannot be told apart — it is accepted.
    /// </summary>
    internal static bool IsOurInstallation(string commandLine, string? ourDirectory)
    {
        if (string.IsNullOrWhiteSpace(ourDirectory))
        {
            return true;
        }

        var directory = Path.GetDirectoryName(SplitArguments(commandLine)[0]);
        return string.IsNullOrEmpty(directory)
            || !Path.IsPathFullyQualified(directory)
            || directory.Equals(ourDirectory, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsStopperCommandLine(string processName, string commandLine)
    {
        // the global --profile option may stand before the verb; the identity checks below look
        // at the arguments the dispatcher actually sees
        var arguments = AppProfile.WithoutOption(SplitArguments(commandLine));
        if (arguments.Count < 2)
        {
            return false;
        }

        if (string.Equals(processName, CliProcessName, StringComparison.OrdinalIgnoreCase))
        {
            // the CLI dispatches on its first argument after the global options, exactly
            return arguments[1] == WorkerMarker || arguments[1] == CliCommand;
        }

        // the GUI host recognizes the marker anywhere among its arguments (HeadlessHost)
        return arguments.Skip(1).Any(argument => string.Equals(argument, WorkerMarker, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Splits a command line the way the C runtime does — the one parser of the assembly (see <see cref="ProcessMatch.SplitArguments"/>).</summary>
    internal static IReadOnlyList<string> SplitArguments(string commandLine) => ProcessMatch.SplitArguments(commandLine);

    public IReadOnlyList<int> FindStopperPids() =>
        FindStopperPids(processes, Path.GetDirectoryName(_currentExePath()), _profile.Name);

    /// <summary>The running stoppers of this installation and this profile with their form.</summary>
    public IReadOnlyList<RunningStopper> FindStoppers() =>
        FindStoppers(processes, Path.GetDirectoryName(_currentExePath()), _profile.Name);

    public bool IsRunning() => FindStopperPids().Count > 0;

    /// <summary>
    /// The auto-start of the last chain raise (still pending or done). The raise itself fires it
    /// and forgets it, but a command-line process exits right after the raise — it awaits this
    /// task first, or the worker spawn dies with the process and the stopper is never armed.
    /// </summary>
    public Task LastAutoStart { get; private set; } = Task.CompletedTask;

    /// <summary>Chain-raised hook: arms the stopper off the raise path (watchdog.autoStart).</summary>
    public void TrackAutoStart() =>
        LastAutoStart = Task.Run(() => AutoStartAsync(CancellationToken.None));

    /// <summary>
    /// Idempotent start: a running stopper is left alone; otherwise the same executable with the
    /// marker is spawned through cmd (stdout to NUL, stderr to a file) and the start is confirmed
    /// by the process list — the same truth the chain card row reads.
    /// </summary>
    public async Task StartAsync(CancellationToken ct)
    {
        // check -> spawn -> wait-for-visibility is one critical section across processes: the GUI
        // and a CLI raise close together would otherwise both see "no stopper" during the gap
        // between the spawn and the worker showing up in the process list, and arm two of them
        using var spawnLock = await AcquireSpawnLockAsync(ct).ConfigureAwait(false);
        var existing = FindStopperPids();
        if (existing.Count > 0)
        {
            log.Info($"watchdog: stopper is already running (pid {string.Join(", ", existing)}) — not starting another one");
            return;
        }

        var exe = _currentExePath()
            ?? throw new IOException("cannot resolve the current executable path to spawn the watchdog worker");
        var workerErrorLog = Path.Combine(
            Path.GetDirectoryName(log.FilePath) ?? AppContext.BaseDirectory,
            "watchdog.err.log");
        // (command line, stdout -> NUL, stderr); a named profile's worker carries its name, so the
        // stopper search of one profile never claims (or kills) another profile's stopper
        var profileArgument = _profile.IsDefault ? "" : $" {AppProfile.Option} {_profile.Name}";
        var pid = _spawnWorker($"{ProcessOps.Quote(exe)} {WorkerMarker}{profileArgument}", null, workerErrorLog);
        log.Info($"watchdog: worker spawned via cmd, pid={pid}");

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(config.WorkerStartWaitSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (IsRunning())
            {
                log.Info("watchdog: worker is running");
                return;
            }

            await _delay(StartPollInterval, ct).ConfigureAwait(false);
        }

        throw new IOException($"watchdog worker did not start within {config.WorkerStartWaitSeconds}s; log: {workerErrorLog}");
    }

    /// <summary>How long a start waits for another start (this or another process) to finish its spawn.</summary>
    private static readonly TimeSpan SpawnLockWait = TimeSpan.FromSeconds(45);

    /// <summary>
    /// An exclusive file next to the logs - async-safe, unlike a named mutex (thread-affine), and
    /// shared between the GUI and the CLI. Fails open: a lock that cannot be taken in time is logged
    /// and the start goes on, a stuck lock file must never keep the chain without its stopper.
    /// </summary>
    private async Task<IDisposable> AcquireSpawnLockAsync(CancellationToken ct)
    {
        var path = Path.Combine(
            Path.GetDirectoryName(log.FilePath) ?? AppContext.BaseDirectory,
            "watchdog.spawn.lock");
        var deadline = DateTime.UtcNow + SpawnLockWait;
        while (true)
        {
            try
            {
                if (ExclusiveFile.TryOpen(path, options: FileOptions.DeleteOnClose) is { } stream)
                {
                    return stream;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Warn($"watchdog: the spawn lock {path} cannot be opened, starting without it: {ex.Message}");
                return NoLock.Instance;
            }

            if (DateTime.UtcNow >= deadline)
            {
                log.Warn($"watchdog: the spawn lock {path} is still held after {SpawnLockWait.TotalSeconds:0}s, starting without it");
                return NoLock.Instance;
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private sealed class NoLock : IDisposable
    {
        public static readonly NoLock Instance = new();

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Automatic arming after a chain raise (watchdog.autoStart, default on): a running stopper
    /// is left alone, failures are logged and swallowed — the raise must not fail because of it.
    /// Never throws: it is invoked fire-and-forget from the chain orchestrator.
    /// </summary>
    public async Task AutoStartAsync(CancellationToken ct)
    {
        try
        {
            if (!config.AutoStart)
            {
                log.Debug("watchdog: auto start is off (watchdog.autoStart)");
                return;
            }

            if (IsRunning())
            {
                log.Debug("watchdog: stopper is already running — auto start skipped");
                return;
            }

            log.Info("watchdog: auto start after the chain raise");
            await StartAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.Warn($"watchdog: auto start failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Stops the running stoppers (killing by pid from the command-line search) and waits for them
    /// to disappear. The calling stopper is left alone: the worker reaches this stop through its
    /// own chain stop (WatchdogService) and exits right after — killing itself here would cut the
    /// final log lines and the CLI form's exit.
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        // a raise right before this stop may still be spawning its worker, which is not in the
        // process list yet: let the spawn finish, or the worker would outlive the chain it guards
        try
        {
            await LastAutoStart.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.Warn($"watchdog: the pending auto start failed: {ex.Message}");
        }

        var self = Environment.ProcessId;
        // one snapshot per stop: the identity of each found process is re-checked against the
        // process table only when that process is about to be killed
        var stoppers = FindStoppers().Where(stopper => stopper.Pid != self).ToList();
        if (stoppers.Count == 0)
        {
            return;
        }

        foreach (var stopper in stoppers)
        {
            if (!IsStillStopper(stopper))
            {
                log.Debug($"watchdog: stopper pid={stopper.Pid} is already gone");
                continue;
            }

            try
            {
                if (_killProcess is { } kill)
                {
                    kill(stopper.Pid);
                }
                else
                {
                    KillPinned(stopper);
                }

                log.Info($"watchdog: stopped stopper pid={stopper.Pid}");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                or System.ComponentModel.Win32Exception or AggregateException)
            {
                log.Warn($"watchdog: failed to stop stopper pid={stopper.Pid}: {ex.Message}");
            }
        }

        // the calling stopper is not waited for either: it is still alive, by design, until the
        // stop returns
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(config.WorkerStopWaitSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (OtherStopperPids().Count == 0)
            {
                return;
            }

            await _delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }

        log.Warn($"watchdog: stoppers are still alive {config.WorkerStopWaitSeconds}s after the kill: {string.Join(", ", OtherStopperPids())}");

        List<int> OtherStopperPids() => FindStopperPids().Where(pid => pid != self).ToList();
    }

    /// <summary>
    /// Pins the OS process handle, re-checks the identity of THAT handle (the command line is read
    /// again while the handle keeps the PID from being reused), and kills the same process object.
    /// </summary>
    private void KillPinned(RunningStopper stopper)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(stopper.Pid);
        }
        catch (ArgumentException)
        {
            return; // gone already
        }

        using (process)
        {
            try
            {
                ProcessOps.PinHandle(process);
            }
            catch (InvalidOperationException)
            {
                return; // exited between the lookup and the open
            }

            if (process.HasExited || !IsStillStopper(stopper))
            {
                return;
            }

            process.Kill(entireProcessTree: true);
        }
    }

    /// <summary>The pid still carries a stopper command line of this installation and profile in the same form.</summary>
    private bool IsStillStopper(RunningStopper stopper)
    {
        var current = processes.FindById(stopper.Pid);
        if (current is null)
        {
            return false;
        }

        var name = ProcessNameOf(current.CommandLine);
        return name is not null
            && IsForegroundCommandLine(name, current.CommandLine) == stopper.Foreground
            && IsStopperCommandLine(name, current.CommandLine)
            && IsOurInstallation(current.CommandLine, Path.GetDirectoryName(_currentExePath()))
            && BelongsToProfile(current.CommandLine, _profile.Name);
    }
}

/// <summary>A running idle stopper: its pid and whether it is the foreground `pnr watchdog` (otherwise a detached worker).</summary>
public sealed record RunningStopper(int Pid, bool Foreground);
