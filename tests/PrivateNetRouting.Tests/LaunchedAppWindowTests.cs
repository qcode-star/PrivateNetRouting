using PrivateNetRouting.Core.Launcher;
using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Tests;

public class LaunchedAppWindowTests
{
    private const int Own = 1;
    private const int App = 10;
    private const int Other = 20;

    private readonly FakeDesktop _desktop = new();

    private LaunchedAppWindow Create() => new(_desktop, TimeSpan.FromMilliseconds(5));

    private static RunningAppInfo Running(params int[] ids) =>
        new(RunningAppState.Proxied, ids.Select(id => new FoundProcess(id, "app.exe")).ToList(), null);

    [Fact]
    public async Task WaitsForTheWindowAndNotForTheProcess()
    {
        _desktop.Screens.Enqueue([new DesktopWindow(200, Other)]);
        _desktop.Screens.Enqueue([new DesktopWindow(200, Other)]);
        _desktop.Screens.Enqueue([new DesktopWindow(200, Other), new DesktopWindow(100, App)]);
        var scans = 0;

        var found = await Create().WaitAsync(
            () =>
            {
                scans++;
                return Running(App);
            },
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        Assert.Equal(new DesktopWindow(100, App), found);
        Assert.Equal(2, scans); // the unchanged screen in between costs no process scan
    }

    [Fact]
    public async Task AnAppWithoutAWindowIsNotFound()
    {
        _desktop.Screens.Enqueue([new DesktopWindow(200, Other)]);

        Assert.Null(await Create().WaitAsync(() => Running(App), TimeSpan.FromMilliseconds(40), CancellationToken.None));
    }

    [Fact]
    public async Task ACancelledWaitStops()
    {
        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Create().WaitAsync(() => Running(App), TimeSpan.FromMinutes(1), cancelled.Token));
    }

    [Fact]
    public async Task TheFocusGoesFromOurWindowToTheApp()
    {
        _desktop.Foreground = Own;

        await Create().PassFocusAsync(new DesktopWindow(100, App), Own, CancellationToken.None);

        Assert.Equal([100], _desktop.Activated);
    }

    [Fact]
    public async Task TheFocusIsNotTakenFromAnotherApplication()
    {
        _desktop.Foreground = Other;

        await Create().PassFocusAsync(new DesktopWindow(100, App), Own, CancellationToken.None);

        Assert.Empty(_desktop.Activated);
    }

    private sealed class FakeDesktop : IDesktopWindows
    {
        /// <summary>One screen per look; the last one stays.</summary>
        public Queue<IReadOnlyList<DesktopWindow>> Screens { get; } = new();

        public int Foreground { get; set; }

        public List<nint> Activated { get; } = [];

        public IReadOnlyList<DesktopWindow> OnScreen() =>
            Screens.Count > 1 ? Screens.Dequeue() : Screens.Count == 1 ? Screens.Peek() : [];

        public int ForegroundProcessId() => Foreground;

        public bool Activate(nint handle)
        {
            Activated.Add(handle);
            Foreground = App;
            return true;
        }
    }
}
