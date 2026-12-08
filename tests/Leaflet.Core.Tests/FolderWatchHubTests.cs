using Leaflet.Core.Files;

namespace Leaflet.Core.Tests;

public sealed class FolderWatchHubTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LeafletTests", Guid.NewGuid().ToString("N"));

    public FolderWatchHubTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void AWatchedFolderDoesNotKeepTheFoldersAboveItFromMoving()
    {
        // A FileSystemWatcher on a\b would make the rename of a fail ("access denied").
        Directory.CreateDirectory(Combine(@"a\b"));
        var hub = new FolderWatchHub();
        using var watch = hub.Watch(Combine(@"a\b"), () => { });
        Assert.NotNull(watch);

        Directory.Move(Combine("a"), Combine("moved"));
        Directory.Delete(Combine("moved"), recursive: true);
    }

    [Fact]
    public void OnlyChangesDirectlyInTheFolderAreTold()
    {
        Directory.CreateDirectory(Combine(@"a\b\c"));
        var hub = new FolderWatchHub();
        using var told = new SemaphoreSlim(0);
        using var watch = hub.Watch(Combine(@"a\b") + "\\", () => told.Release());

        File.WriteAllText(Combine(@"a\b\c\deeper.txt"), "");  // below: not told
        File.WriteAllText(Combine(@"a\other.txt"), "");  // above: not told
        Assert.False(told.Wait(TimeSpan.FromMilliseconds(500)));

        Directory.CreateDirectory(Combine(@"a\b\new"));
        Assert.True(told.Wait(TimeSpan.FromSeconds(5)));
        Drain(told);
        File.Move(Combine(@"a\b\c\deeper.txt"), Combine(@"a\b\in.txt"));  // moved in
        Assert.True(told.Wait(TimeSpan.FromSeconds(5)));
        Drain(told);
        Directory.Move(Combine(@"a\b\new"), Combine(@"a\b\renamed"));
        Assert.True(told.Wait(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void TheDrivesWatcherClosesWithItsLastWatch()
    {
        Directory.CreateDirectory(Combine("a"));
        Directory.CreateDirectory(Combine("b"));
        var hub = new FolderWatchHub();
        var first = hub.Watch(Combine("a"), () => { });
        var second = hub.Watch(Combine("b"), () => { });
        Assert.Equal(1, hub.WatchedRoots);  // one watcher for the drive
        first!.Dispose();
        Assert.Equal(1, hub.WatchedRoots);
        second!.Dispose();
        Assert.Equal(0, hub.WatchedRoots);
        second.Dispose();  // twice is harmless
    }

    private static void Drain(SemaphoreSlim told)
    {
        // Events come in bursts: wait for the rest of this one before the next step.
        while (told.Wait(TimeSpan.FromMilliseconds(300)))
        {
        }
    }

    private string Combine(string relative) => Path.Combine(_root, relative);
}
