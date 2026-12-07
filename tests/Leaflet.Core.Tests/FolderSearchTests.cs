using Leaflet.Core.Search;

namespace Leaflet.Core.Tests;

public sealed class FolderSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LeafletTests", Guid.NewGuid().ToString("N"));

    public FolderSearchTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("ＡＢＣ", "abc")]
    [InlineData("abc", "ＡＢＣ")]
    [InlineData("ｶﾞﾝﾀﾞﾑ", "ガンダム")]
    [InlineData("ガンダム", "ｶﾞﾝﾀﾞﾑ")]
    [InlineData("one piece", "ONEPIECE")]
    [InlineData("onepiece", "One Piece 第1巻")]
    [InlineData("１巻", "1巻")]
    public void CaseWidthAndSpacesDoNotMatter(string query, string name)
    {
        Assert.True(new NameQuery(query).Matches(NameQuery.Normalize(name)));
    }

    [Fact]
    public void SpacesSeparateWordsThatMustAllAppear()
    {
        var name = NameQuery.Normalize("[作者] タイトル 第03巻");
        Assert.True(new NameQuery("作者 03").Matches(name));
        Assert.True(new NameQuery("03　作者").Matches(name));  // a full-width space separates too
        Assert.False(new NameQuery("作者 04").Matches(name));
        Assert.True(new NameQuery("  ").IsEmpty);
    }

    [Fact]
    public void WalkListsFoldersAndArchivesInTreeOrder()
    {
        Make("b\\x 2.zip", "b\\x 10.zip", "b\\c\\y.rar", "a\\z.7z", "top.zip", "note.txt", "a\\in.jpg");

        var entries = Walk(_root);

        Assert.Equal(["a", "a\\z.7z", "b", "b\\c", "b\\c\\y.rar", "b\\x 2.zip", "b\\x 10.zip", "top.zip"], Relative(entries));
        Assert.True(entries[0].IsFolder);
        Assert.False(entries[1].IsFolder);
    }

    [Fact]
    public void SearchFindsMatchesUnderTheFolderOnly()
    {
        Make("作品A\\作品A 第1巻.zip", "作品A\\作品A 第2巻.zip", "作品B\\作品A 外伝.zip", "作品B\\zip.zip");
        var index = new FolderIndex(_root, Walk(_root), DateTime.UtcNow);

        Assert.Equal(["作品A", "作品A\\作品A 第1巻.zip", "作品A\\作品A 第2巻.zip", "作品B\\作品A 外伝.zip"],
            Relative(index.Search(_root, new NameQuery("作品ａ"))));
        Assert.Equal(["作品B\\作品A 外伝.zip"], Relative(index.Search(Path.Combine(_root, "作品B"), new NameQuery("作品A"))));
        Assert.Equal(["作品A\\作品A 第2巻.zip"], Relative(index.Search(_root, new NameQuery("a 2"))));
        // The extension of an archive is not part of its name.
        Assert.Equal(["作品B\\zip.zip"], Relative(index.Search(_root, new NameQuery("zip"))));
        Assert.Single(index.Search(_root, new NameQuery("作品"), limit: 1));
    }

    [Fact]
    public void SpliceReplacesWhatIsUnderAFolder()
    {
        Make("a\\1.zip", "b\\2.zip", "c\\3.zip");
        var index = new FolderIndex(_root, Walk(_root), DateTime.UtcNow);
        File.Delete(Path.Combine(_root, "b", "2.zip"));
        Make("b\\new\\4.zip", "b\\5.zip");

        var b = Path.Combine(_root, "b");
        var spliced = index.Splice(b, Walk(b), DateTime.UtcNow);

        Assert.Equal(["a", "a\\1.zip", "b", "b\\new", "b\\new\\4.zip", "b\\5.zip", "c", "c\\3.zip"], Relative(spliced.Entries));
    }

    [Fact]
    public void SpliceIntoAnEmptyFolderPutsItsEntriesAfterIt()
    {
        Make("a\\1.zip", "c\\3.zip");
        Directory.CreateDirectory(Path.Combine(_root, "b"));
        var index = new FolderIndex(_root, Walk(_root), DateTime.UtcNow);
        Make("b\\2.zip");

        var b = Path.Combine(_root, "b");
        var spliced = index.Splice(b, Walk(b), DateTime.UtcNow);

        Assert.Equal(["a", "a\\1.zip", "b", "b\\2.zip", "c", "c\\3.zip"], Relative(spliced.Entries));
    }

    [Fact]
    public void TheStoreGivesBackWhatItKept()
    {
        Make("a\\1.zip", "b\\2.zip");
        var store = new FolderIndexStore(Path.Combine(_root, ".store"));
        var books = Path.Combine(_root, "books");
        Directory.CreateDirectory(books);
        Make("books\\x\\1.zip");
        var walked = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        store.Write(new FolderIndex(books, Walk(books), walked));

        var read = store.TryRead(books + "\\");

        Assert.NotNull(read);
        Assert.Equal(walked, read.WalkedUtc);
        Assert.Equal(["books\\x", "books\\x\\1.zip"], Relative(read.Entries));
        Assert.Null(store.TryRead(_root));
        foreach (var file in Directory.GetFiles(store.Folder)) File.WriteAllBytes(file, [1, 2, 3]);
        Assert.Null(store.TryRead(books));
    }

    [Fact]
    public async Task TheCacheAnswersForAFolderBelowOneItRead()
    {
        Make("a\\b\\1.zip", "a\\c\\2.zip");
        var store = new FolderIndexStore(Path.Combine(_root, ".store"));
        var a = Path.Combine(_root, "a");
        await new FolderSearchCache(store, TimeSpan.FromMinutes(10)).RefreshAsync(a, null, CancellationToken.None);

        // Another session: from the disk, by the folder above.
        var cache = new FolderSearchCache(store, TimeSpan.FromMinutes(10));
        var found = cache.Find(Path.Combine(a, "b"));

        Assert.NotNull(found);
        Assert.Equal(["a\\b\\1.zip"], Relative(found.Search(Path.Combine(a, "b"), new NameQuery("1"))));
        Assert.True(cache.IsFresh(Path.Combine(a, "b"), DateTime.UtcNow));
        Assert.False(cache.IsFresh(Path.Combine(a, "b"), DateTime.UtcNow.AddHours(1)));
        Assert.Null(cache.Find(_root));
    }

    [Fact]
    public async Task ReadingAFolderAgainUpdatesTheIndexAboveIt()
    {
        Make("a\\b\\1.zip", "a\\c\\2.zip");
        var cache = new FolderSearchCache(null, TimeSpan.FromMinutes(10));
        var a = Path.Combine(_root, "a");
        await cache.RefreshAsync(a, null, CancellationToken.None);
        Make("a\\b\\3.zip");

        var updated = await cache.RefreshAsync(Path.Combine(a, "b"), null, CancellationToken.None);

        Assert.Equal(a, updated.Root);
        Assert.Equal(["a\\b", "a\\b\\1.zip", "a\\b\\3.zip", "a\\c", "a\\c\\2.zip"], Relative(cache.Find(a)!.Entries));
    }

    private List<IndexEntry> Walk(string folder) =>
        FolderWalker.WalkAsync(folder, null, CancellationToken.None).GetAwaiter().GetResult();

    private List<string> Relative(IEnumerable<IndexEntry> entries) =>
        entries.Select(e => Path.GetRelativePath(_root, e.Path)).ToList();

    private void Make(params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(_root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, []);
        }
    }
}
