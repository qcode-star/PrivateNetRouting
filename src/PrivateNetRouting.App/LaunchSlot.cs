namespace PrivateNetRouting.App;

/// <summary>
/// The main window's single-operation slot, held by a launch started from an update window: while
/// it is held the launch, stop and chain actions of the main window see a launch in progress.
/// </summary>
public sealed class LaunchSlot(CancellationToken cancelled, Action release) : IDisposable
{
    /// <summary>Cancelled by the main window: its "Stop" on the chain card, or the application exit.</summary>
    public CancellationToken Cancelled => cancelled;

    public void Dispose() => release();
}
