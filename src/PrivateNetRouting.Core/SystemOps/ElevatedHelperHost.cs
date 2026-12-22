using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Logging;

namespace PrivateNetRouting.Core.SystemOps;

/// <summary>
/// The shared outer shell of every elevated helper command: result-file shape check, config path
/// validation, asking-user environment expansion, pinned log, optional pinning of system
/// locations, the cancel marker check, the command body, and the ok/fail result file (a write
/// failure never escapes).
/// </summary>
internal static class ElevatedHelperHost
{
    public static int Execute(
        string command,
        string resultFile,
        string? configPath,
        IReadOnlyList<string>? profileEnvironment,
        string logFileName,
        Action<AppConfig, FileLog>? pin,
        Func<AppConfig, FileLog, string> body,
        string cancelledDetail = "cancelled before the change")
    {
        // an administrator must not write wherever the caller points: only our own result file shape
        if (!ElevatedHelperTrust.IsValidResultFile(resultFile))
        {
            return 1;
        }

        FileLog? log = null;
        try
        {
            if (configPath is not null && !ElevatedHelperTrust.IsValidConfigPath(configPath))
            {
                throw new InvalidOperationException("the config path of the elevated helper is not an absolute .json path");
            }

            // the paths are expanded with the asking user's profile variables, not the administrator's;
            // the helper only reads an existing config — it never creates one as administrator.
            // A direct in-process call (no --env list) keeps the current process environment.
            var environment = profileEnvironment is null
                ? null
                : ElevatedHelperArguments.ToProfileEnvironment(profileEnvironment);
            var config = AppConfigStore.Load(configPath, environment);
            log = ElevatedHelperTrust.OpenPinnedLog(config, logFileName);
            pin?.Invoke(config, log);
            // the asking side gave up while this helper was on its way (a UAC prompt confirmed
            // late): it has already reported that nothing was done. Checked only before the body —
            // a started command is not cut in the middle
            if (File.Exists(resultFile + ElevatedRunner.CancelSuffix))
            {
                log.Info($"elevated {command}: cancelled by the asking side — nothing is done");
                throw new IOException(cancelledDetail);
            }

            var detail = body(config, log);
            log.Info($"elevated {command}: {detail}");
            ElevatedHelperTrust.WriteResultFile(resultFile, $"ok {detail}");
            return 0;
        }
        catch (Exception ex)
        {
            log?.Error($"elevated {command}: failed: {ex.Message}");
            try
            {
                ElevatedHelperTrust.WriteResultFile(resultFile, $"fail {ex.Message}");
            }
            catch (Exception writeEx)
            {
                log?.Error($"elevated {command}: cannot write the result file: {writeEx.Message}");
            }

            return 1;
        }
    }
}
