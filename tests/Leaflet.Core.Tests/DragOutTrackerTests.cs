using Leaflet.Core.Files;

namespace Leaflet.Core.Tests;

public sealed class DragOutTrackerTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);

    private static DragOutTracker Tracking(params string[] paths)
    {
        var tracker = new DragOutTracker(TimeSpan.FromMinutes(10));
        tracker.Begin(paths, Now);
        return tracker;
    }

    [Fact]
    public void AMoveWithinTheDriveIsARename()
    {
        var tracker = Tracking(@"R:\books\a", @"R:\books\b.zip");
        Assert.True(tracker.Observe(ShellChangeKind.Renamed, @"R:\books\a", @"R:\other\a"));
        Assert.False(tracker.Observe(ShellChangeKind.Renamed, @"R:\books\c", @"R:\other\c"));

        var exists = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"R:\other\a", @"R:\books\b.zip" };
        var gone = tracker.Resolve(exists.Contains, Now);

        Assert.Equal([(@"R:\books\a", (string?)@"R:\other\a")], gone);
        Assert.True(tracker.Active);  // b.zip is still where it was
    }

    [Fact]
    public void AMoveToAnotherDriveIsANewOneOfTheSameName()
    {
        var tracker = Tracking(@"R:\books\a");
        Assert.False(tracker.Observe(ShellChangeKind.Created, @"D:\x\other", null));
        Assert.True(tracker.Observe(ShellChangeKind.Created, @"D:\x\A", null));
        Assert.True(tracker.Observe(ShellChangeKind.Created, @"D:\y\a", null));  // the first one counts
        Assert.True(tracker.Observe(ShellChangeKind.Deleted, @"R:\books\a\1.jpg", null));

        var gone = tracker.Resolve(p => p is @"D:\x\A", Now);

        Assert.Equal([(@"R:\books\a", (string?)@"D:\x\A")], gone);
        Assert.False(tracker.Active);
    }

    [Fact]
    public void GoneWithNoNewPlaceOrToTheRecycleBin()
    {
        var tracker = Tracking(@"R:\books\a", @"R:\books\b");
        tracker.Observe(ShellChangeKind.Renamed, @"R:\books\b", @"R:\$Recycle.Bin\S-1-5-21\$R1234");

        var gone = tracker.Resolve(_ => false, Now);

        Assert.Equal([(@"R:\books\a", (string?)null), (@"R:\books\b", (string?)null)], gone);
    }

    [Fact]
    public void CopiesAreForgottenAfterAWhile()
    {
        var tracker = Tracking(@"R:\books\a");
        Assert.Empty(tracker.Resolve(_ => true, Now.AddMinutes(5)));
        Assert.True(tracker.Active);
        Assert.Empty(tracker.Resolve(_ => true, Now.AddMinutes(11)));
        Assert.False(tracker.Active);
    }

    [Fact]
    public void DroppedInLeafletIsForgotten()
    {
        var tracker = Tracking(@"R:\books\a\");
        tracker.Forget([@"R:\books\a"]);
        Assert.False(tracker.Active);
        Assert.Empty(tracker.Resolve(_ => false, Now));
    }
}
