using System.Diagnostics;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.SystemOps;
using PrivateNetRouting.Core.Updater;

namespace PrivateNetRouting.Tests;

/// <summary>The updaters' process source: the image path narrows a shared executable name to one application.</summary>
public class ProcessSourceTests
{
    /// <summary>A cancelled operation starts nothing: the answer is the cancellation, not a launch failure.</summary>
    [Fact]
    public async Task ACancelledTokenStartsNoProcess()
    {
        const string missing = @"C:\absent\pnr-no-such-tool.exe";
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new PowerShellRunner(missing).RunScriptAsync("exit 0", cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ProcessRunner.CaptureAsync(new ProcessStartInfo(missing), TimeSpan.FromSeconds(5), cancelled.Token, "tool"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new SidecarCli(new ChainTailscaleConfig { CliPath = missing }).LoginAsync(null, null, cancelled.Token));
    }

    [Fact]
    public void WithoutAMarkerEveryProcessOfTheNameIsReturned()
    {
        using var self = Process.GetCurrentProcess();

        var found = new RunningClaudeProcessSource().Find(self.ProcessName);

        Assert.NotEmpty(found);
    }

    [Fact]
    public void AMatchingImagePathMarkerKeepsTheProcess()
    {
        using var self = Process.GetCurrentProcess();
        var folder = Path.GetDirectoryName(self.MainModule!.FileName)!;

        var found = new RunningClaudeProcessSource(folder).Find(self.ProcessName);

        Assert.NotEmpty(found);
    }

    [Fact]
    public void AForeignImagePathDropsTheProcessEvenWithTheSameName()
    {
        // an unrelated application sharing the image name (ChatGPT/Codex, claude.exe CLI/Desktop)
        using var self = Process.GetCurrentProcess();

        var found = new RunningClaudeProcessSource(@"\WindowsApps\Some.Other.Package_").Find(self.ProcessName);

        Assert.Empty(found);
    }
}
