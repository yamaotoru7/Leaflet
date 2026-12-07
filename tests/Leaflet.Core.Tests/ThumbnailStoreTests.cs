using Leaflet.Core.Thumbnails;

namespace Leaflet.Core.Tests;

public sealed class ThumbnailStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LeafletTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void WhatIsWrittenIsReadBack()
    {
        var store = new ThumbnailStore(_root);
        store.Write("a.zip|10|20", [1, 2, 3], 42);

        var read = store.TryRead("a.zip|10|20");
        Assert.NotNull(read);
        Assert.Equal([1, 2, 3], read.Value.Jpeg);
        Assert.Equal(42, read.Value.PageCount);
        Assert.NotNull(store.TryRead("A.ZIP|10|20"));  // file names are not case-sensitive on Windows
        Assert.Null(store.TryRead("a.zip|10|21"));
    }

    [Fact]
    public void NoFolderOrABrokenFileIsAMiss()
    {
        var store = new ThumbnailStore(_root);
        Assert.Null(store.TryRead("x"));

        store.Write("x", [9], 1);
        foreach (var file in Directory.GetFiles(_root)) File.WriteAllBytes(file, [0, 1, 2]);
        Assert.Null(store.TryRead("x"));
    }

    [Fact]
    public void PruningDeletesTheFilesUsedLongestAgo()
    {
        var store = new ThumbnailStore(_root, maxBytes: 250);
        var picture = new byte[92];  // 100 bytes a file with the header
        store.Write("old", picture, 1);
        store.Write("used", picture, 1);
        store.Write("new", picture, 1);
        var files = Directory.GetFiles(_root);
        for (var i = 0; i < files.Length; i++) File.SetLastWriteTimeUtc(files[i], DateTime.UtcNow.AddHours(-10));
        File.SetLastWriteTimeUtc(PathFor(store, "old"), DateTime.UtcNow.AddHours(-20));
        File.SetLastWriteTimeUtc(PathFor(store, "new"), DateTime.UtcNow.AddHours(-1));
        Assert.NotNull(store.TryRead("used"));  // reading touches it

        store.Prune();

        Assert.Null(store.TryRead("old"));
        Assert.NotNull(store.TryRead("used"));
        Assert.NotNull(store.TryRead("new"));
    }

    /// <summary>The file of a key: the only file that appears when the key is written to an empty store.</summary>
    private string PathFor(ThumbnailStore store, string key)
    {
        var probe = new ThumbnailStore(Path.Combine(_root, "probe"));
        probe.Write(key, [0], 0);
        var name = Path.GetFileName(Directory.GetFiles(probe.Folder).Single());
        Directory.Delete(probe.Folder, recursive: true);
        return Path.Combine(store.Folder, name);
    }
}
