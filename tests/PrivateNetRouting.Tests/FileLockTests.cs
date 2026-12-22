using PrivateNetRouting.Core.SystemOps;

namespace PrivateNetRouting.Tests;

public sealed class FileLockTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pnr-lock-").FullName;

    [Fact]
    public async Task ALockThatCannotBeOpenedFailsWithItsOwnErrorAtOnce()
    {
        var target = Path.Combine(_dir, "missing", "package.bin");

        // a missing directory is not "held": no waiting, no "another process" message
        await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => FileLock.AcquireAsync(target, TimeSpan.FromMinutes(5), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AHeldLockIsReportedAfterTheWait()
    {
        var target = Path.Combine(_dir, "package.bin");
        using var holder = await FileLock.AcquireAsync(target, TimeSpan.Zero, CancellationToken.None);

        var error = await Assert.ThrowsAsync<IOException>(
            () => FileLock.AcquireAsync(target, TimeSpan.FromMilliseconds(100), CancellationToken.None));

        Assert.Contains("another process is holding", error.Message);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
