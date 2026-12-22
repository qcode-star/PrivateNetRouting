using System.ComponentModel;
using System.Diagnostics;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Logging;

namespace PrivateNetRouting.App;

/// <summary>
/// The two bring-up steps that need the user — the UAC prompt of the daemon start and the node
/// login page — for every window that raises the chain. Feed it on the UI thread (a
/// <see cref="Progress{T}"/> created there); the hint keys carry the window's own wording.
/// </summary>
internal sealed class ChainUserSteps(FileLog log, string uacKey, string loginKey, Action<string> showHint, Action hideHint)
{
    private string? _openedAuthUrl; // the browser opens the login page once per URL

    public void Apply(ChainStep step)
    {
        var finished = step.Status is ChainStepStatus.Done or ChainStepStatus.Skipped;
        if (step.Component == "Daemon")
        {
            if (step.Status == ChainStepStatus.Active && step.NeedsUac)
            {
                showHint(uacKey);
            }
            else if (finished)
            {
                hideHint();
            }
        }

        if (step.Component == "Node")
        {
            if (!string.IsNullOrEmpty(step.AuthUrl) && step.AuthUrl != _openedAuthUrl)
            {
                _openedAuthUrl = step.AuthUrl;
                showHint(loginKey);
                OpenLoginPage(step.AuthUrl);
            }
            else if (finished)
            {
                hideHint();
            }
        }
    }

    /// <summary>The login link carries a one-time token: it never reaches the log, the shell's
    /// error text included (it quotes what it failed to start).</summary>
    private void OpenLoginPage(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            log.Info("node login: the authentication page opened in the browser");
        }
        catch (Exception ex)
        {
            var code = ex is Win32Exception win32 ? $" {win32.NativeErrorCode}" : "";
            log.Warn($"node login: failed to open the browser ({ex.GetType().Name}{code})");
        }
    }
}
