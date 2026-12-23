using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Logging;

namespace PrivateNetRouting.Core.Updater;

/// <summary>
/// The shared "Chain" step of the updater pipelines: a live CONNECT roundtrip, on failure an
/// idempotent bring-up (UAC possible), then the roundtrip again. One implementation so the health
/// contract stays the same for every updater.
/// </summary>
internal static class UpdaterChain
{
    public static async Task EnsureAsync(
        Func<CancellationToken, Task<bool>> healthCheck,
        IChainSupervisor chain,
        IProgress<ChainStep>? chainProgress,
        IProgress<UpdateProgress>? progress,
        FileLog log,
        string logPrefix,
        CancellationToken ct,
        ChainRaisedLinks? raised = null)
    {
        if (await healthCheck(ct).ConfigureAwait(false))
        {
            log.Info($"{logPrefix}: chain is alive");
            progress?.Report(new UpdateProgress(UpdatePhase.Chain, 0, 0, "chain is alive"));
            return;
        }

        progress?.Report(new UpdateProgress(UpdatePhase.Chain, 0, 0, "raising the chain"));
        await chain.EnsureRunningAsync(chainProgress, raised, ct).ConfigureAwait(false);
        if (!await healthCheck(ct).ConfigureAwait(false))
        {
            throw new ChainException("health", new IOException("chain is up but the CONNECT roundtrip still fails"));
        }

        raised?.MarkBroughtUp();
        progress?.Report(new UpdateProgress(UpdatePhase.Chain, 0, 0, "chain is alive"));
    }
}
