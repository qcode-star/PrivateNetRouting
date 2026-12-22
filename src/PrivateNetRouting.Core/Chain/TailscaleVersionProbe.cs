using System.Diagnostics;
using System.Text.RegularExpressions;
using PrivateNetRouting.Core.Logging;

namespace PrivateNetRouting.Core.Chain;

public interface ITailscaleVersionProbe
{
    /// <summary>Parsed "tailscaled --version"; null — the binary did not run or the output did not parse.</summary>
    Version? GetVersion();
}

/// <summary>
/// Reads the daemon version by running "tailscaled --version" (a local process,
/// a fraction of a second). Used by the auto elevation mode: tailscale 1.104.1+ listens
/// on its socket pipe without administrator rights, older builds do not.
/// </summary>
public sealed partial class TailscaleVersionProbe : ITailscaleVersionProbe
{
    /// <summary>How long a failed probe is remembered before the binary is tried again.</summary>
    internal static readonly TimeSpan FailureRetryInterval = TimeSpan.FromSeconds(30);

    private readonly string _tailscaledPath;
    private readonly TimeProvider _time;
    private readonly FileLog? _log;
    private readonly Func<Version?> _probe;
    private readonly object _gate = new();
    private Version? _cachedVersion;
    private string? _cachedPath;
    private DateTime _cachedStamp;
    private string? _failedPath;
    private DateTime _failedStamp;
    private DateTimeOffset _failedUntil;

    public TailscaleVersionProbe(string tailscaledPath, TimeProvider? time = null, FileLog? log = null)
        : this(tailscaledPath, time, log, probe: null)
    {
    }

    internal TailscaleVersionProbe(string tailscaledPath, TimeProvider? time, FileLog? log, Func<Version?>? probe)
    {
        _tailscaledPath = tailscaledPath;
        _time = time ?? TimeProvider.System;
        _log = log;
        _probe = probe ?? Probe;
    }

    public Version? GetVersion()
    {
        lock (_gate)
        {
            var stamp = LastWriteUtc(_tailscaledPath);
            if (_cachedVersion is not null
                && string.Equals(_cachedPath, _tailscaledPath, StringComparison.OrdinalIgnoreCase)
                && _cachedStamp == stamp)
            {
                return _cachedVersion;
            }

            if (_cachedVersion is null
                && string.Equals(_failedPath, _tailscaledPath, StringComparison.OrdinalIgnoreCase)
                && _failedStamp == stamp
                && _time.GetUtcNow() < _failedUntil)
            {
                return null;
            }

            var version = _probe();
            if (version is not null)
            {
                _cachedVersion = version;
                _cachedPath = _tailscaledPath;
                _cachedStamp = stamp;
                _failedPath = null;
                return version;
            }

            _cachedVersion = null;
            _failedPath = _tailscaledPath;
            _failedStamp = stamp;
            _failedUntil = _time.GetUtcNow() + FailureRetryInterval;
            _log?.Warn($"tailscaled version probe failed for '{_tailscaledPath}'; retrying in {(int)FailureRetryInterval.TotalSeconds}s");
            return null;
        }
    }

    private static DateTime LastWriteUtc(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    private Version? Probe()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(_tailscaledPath, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            }) ?? throw new IOException($"failed to start {_tailscaledPath}");
            try
            {
                // the first line is read under the same limit as the exit: a hung binary must not block the caller
                var read = process.StandardOutput.ReadLineAsync();
                if (!read.Wait(Limit))
                {
                    return null;
                }

                process.WaitForExit(Limit);
                return ParseVersion(read.Result);
            }
            finally
            {
                ProcessRunner.KillIfRunning(process);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or AggregateException)
        {
            return null;
        }
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>"1.104.1 tailscale commit: ..." → 1.104.1; unparsable — null.</summary>
    internal static Version? ParseVersion(string? line)
    {
        var match = HeadVersionRegex().Match((line ?? "").Trim());
        return match.Success
            && Version.TryParse($"{match.Groups[1].Value}.{match.Groups[2].Value}.{match.Groups[3].Value}", out var version)
            ? version
            : null;
    }

    [GeneratedRegex(@"^(\d+)\.(\d+)\.(\d+)")]
    private static partial Regex HeadVersionRegex();
}
