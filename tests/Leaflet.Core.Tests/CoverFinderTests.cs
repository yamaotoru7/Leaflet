using System.IO.Compression;
using System.Text;
using Leaflet.Core.Books;
using Leaflet.Core.Thumbnails;

namespace Leaflet.Core.Tests;

public sealed class CoverFinderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LeafletTests", Guid.NewGuid().ToString("N"));

    public CoverFinderTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void AnArchiveIsItsOwnCover()
    {
        Zip("a.zip", "1.jpg");
        AssertCover(Combine("a.zip"), true, CoverFinder.Find(Combine("a.zip")));
    }

    [Fact]
    public void AFolderWithImagesShowsItsFirstImageInNaturalOrder()
    {
        Image("f\\10.jpg");
        Image("f\\2.jpg");
        Zip("f\\0.zip", "1.jpg");
        AssertCover(Combine("f\\2.jpg"), false, CoverFinder.Find(Combine("f")));
    }

    [Fact]
    public void AFolderWithATitleImageShowsIt()
    {
        // "[" comes before "_": the title image is not the first image, but wins all the same.
        Image(@"f\[a] 1.jpg");
        Image(@"f\_TITLE.png");
        Zip(@"f\0.zip", "1.jpg");
        var cover = CoverFinder.Find(Combine("f"));
        AssertCover(Combine(@"f\_TITLE.png"), false, cover);
        Assert.Equal(2, cover!.PageCount);
    }

    [Fact]
    public void AFolderWithoutImagesBorrowsTheTitleImageOfItsChild()
    {
        Image(@"f\g\1.jpg");
        Image(@"f\g\_title.jpg");
        AssertCover(Combine(@"f\g\_title.jpg"), false, CoverFinder.Find(Combine("f")));
    }

    [Fact]
    public void OnlyTheExactNameIsATitle()
    {
        Assert.True(CoverFinder.IsTitle("_title.jpg"));
        Assert.True(CoverFinder.IsTitle("_Title.WEBP"));
        Assert.False(CoverFinder.IsTitle("_title2.jpg"));
        Assert.False(CoverFinder.IsTitle("title.jpg"));
        Assert.False(CoverFinder.IsTitle("_title.zip"));
    }

    [Fact]
    public void AnImageFileIsItsOwnCover()
    {
        Image(@"f\1.jpg");
        Image(@"f\2.jpg");
        File.WriteAllText(Combine(@"f\readme.txt"), "");
        AssertCover(Combine(@"f\2.jpg"), false, CoverFinder.Find(Combine(@"f\2.jpg")));
        // The same picture as the folder it is the cover of: one file in the disk cache.
        Assert.Equal(CoverFinder.Find(Combine("f"))!.Key, CoverFinder.Find(Combine(@"f\1.jpg"))!.Key);
        Assert.Null(CoverFinder.Find(Combine(@"f\readme.txt")));
    }

    [Fact]
    public void TheThumbnailListShowsTheTitleThenFoldersThenFilesInNaturalOrder()
    {
        Image(@"f\b10.jpg");
        Image(@"f\b2.jpg");
        Image(@"f\_title.jpg");
        Zip(@"f\a.zip", "1.jpg");
        Directory.CreateDirectory(Combine(@"f\z"));
        File.WriteAllText(Combine(@"f\b3.txt"), "");  // cannot be opened, but is listed
        File.WriteAllText(Combine(@"f\desktop.ini"), "");
        File.SetAttributes(Combine(@"f\desktop.ini"), FileAttributes.Hidden);
        Assert.Equal(["_title.jpg", "z", "a.zip", "b2.jpg", "b3.txt", "b10.jpg"], FolderListing.Entries(Combine("f")).Select(e => e.Name));
        // The tree and the walk to the next book hold only what can be opened.
        Assert.Equal(["z", "a.zip"], FolderListing.Children(Combine("f")).Select(e => e.Name));
    }

    [Fact]
    public void ATitleIsMadeFromAnArchiveAnImageOrASubfolder()
    {
        Zip(@"f\a.zip", "2.png", "1.webp");
        Image(@"f\b.JPG");
        Image(@"f\sub\x.gif");

        var archive = TitleImage.ReadSource(Combine(@"f\a.zip"));
        Assert.Equal(".webp", archive?.Extension);
        Assert.Equal(Encoding.UTF8.GetBytes("1.webp"), archive?.Bytes);
        Assert.Equal(".JPG", TitleImage.ReadSource(Combine(@"f\b.JPG"))?.Extension);
        Assert.Equal(".gif", TitleImage.ReadSource(Combine(@"f\sub"))?.Extension);
        Assert.Null(TitleImage.ReadSource(Combine(@"f\missing.zip")));
    }

    [Fact]
    public void AWrittenTitleBecomesTheCoverOfItsFolder()
    {
        Image(@"f\1.jpg");
        Image(@"f\_title.png");
        Assert.Equal([Combine(@"f\_title.png")], TitleImage.Existing(Combine("f")));

        var written = TitleImage.Write(Combine("f"), ".JPG", [7, 8]);
        Assert.Equal(Combine(@"f\_title.jpg"), written);
        Assert.Equal([7, 8], File.ReadAllBytes(written));
        Assert.Equal(2, TitleImage.Existing(Combine("f")).Count);  // the old one is the caller's to remove
        File.Delete(Combine(@"f\_title.png"));
        AssertCover(written, false, CoverFinder.Find(Combine("f")));

        TitleImage.Write(Combine("f"), ".jpg", [9]);  // written again over the same name
        Assert.Equal([9], File.ReadAllBytes(written));
        Assert.Equal(["1.jpg", "_title.jpg"], Directory.GetFiles(Combine("f")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AFolderWithoutImagesBorrowsFromItsFirstChildFoldersFirst()
    {
        // f\  1.zip  2\  (the folder 2 comes first, as in the tree)  2\3\x.jpg
        Zip("f\\1.zip", "1.jpg");
        Image("f\\2\\3\\x.jpg");
        AssertCover(Combine("f\\2\\3\\x.jpg"), false, CoverFinder.Find(Combine("f")));
    }

    [Fact]
    public void AnEmptyChildIsPassedOver()
    {
        Directory.CreateDirectory(Combine("f\\1"));
        Zip("f\\2.zip", "1.jpg");
        AssertCover(Combine("f\\2.zip"), true, CoverFinder.Find(Combine("f")));
    }

    [Fact]
    public void TheSearchStopsAtTheDepthLimit()
    {
        Image("f\\1\\2\\3\\x.jpg");  // three levels below f: found
        Image("g\\1\\2\\3\\4\\x.jpg");  // four levels below g: too deep
        Assert.NotNull(CoverFinder.Find(Combine("f")));
        Assert.Null(CoverFinder.Find(Combine("g")));
    }

    [Fact]
    public void AnEmptyFolderHasNoCover()
    {
        Directory.CreateDirectory(Combine("empty"));
        Assert.Null(CoverFinder.Find(Combine("empty")));
    }

    [Fact]
    public void TheFirstPageOfAnArchiveIsTheFirstPageOfTheBook()
    {
        // Files before subfolders, natural order: as ArchiveBook orders its pages.
        Zip("a.zip", "vol2/1.jpg", "vol10/1.jpg", "b/2.jpg", "x.txt");
        Zip("b.zip", "vol1/1.jpg", "cover.jpg");

        Assert.Equal("b\\2.jpg", ArchiveBook.ReadFirstPage(Combine("a.zip"), CoverFinder.SolidLimit)?.Name);
        Assert.Equal("cover.jpg", ArchiveBook.ReadFirstPage(Combine("b.zip"), CoverFinder.SolidLimit)?.Name);
        using var book = new ArchiveBook(Combine("a.zip"));
        Assert.Equal(book.Pages[0].Name, ArchiveBook.ReadFirstPage(Combine("a.zip"), CoverFinder.SolidLimit)?.Name);
        var cover = CoverFinder.Read(CoverFinder.Find(Combine("b.zip"))!);
        Assert.Equal(Encoding.UTF8.GetBytes("cover.jpg"), cover?.Bytes);
        Assert.Equal(2, cover?.PageCount);
    }

    [Fact]
    public void AnArchiveWithoutImagesHasNoFirstPage()
    {
        Zip("a.zip", "readme.txt");
        Assert.Null(CoverFinder.Read(CoverFinder.Find(Combine("a.zip"))!));
    }

    [Fact]
    public void ABrokenArchiveThrowsAndDoesNotHang()
    {
        File.WriteAllBytes(Combine("broken.zip"), [1, 2, 3, 4]);
        Assert.ThrowsAny<Exception>(() => CoverFinder.Read(CoverFinder.Find(Combine("broken.zip"))!));
    }

    [Fact]
    public void AnImageCoverCountsTheImagesOfItsFolder()
    {
        Image(@"f\1.jpg");
        Image(@"f\2.jpg");
        var cover = CoverFinder.Find(Combine("f"))!;
        Assert.Equal(2, cover.PageCount);
        Assert.Equal(Combine("f"), cover.Book);
        Assert.Equal(2, CoverFinder.Read(cover)?.PageCount);
    }

    [Fact]
    public void TheKeyDoesNotDependOnWhereTheBookIs()
    {
        Zip(@"x\book.zip", "1.jpg");
        Image(@"x\vol\1.jpg");
        var archive = CoverFinder.Find(Combine(@"x\book.zip"))!.Key;
        var image = CoverFinder.Find(Combine(@"x\vol"))!.Key;

        // Move both somewhere else, under another parent folder name.
        Directory.Move(Combine("x"), Combine("y"));
        Assert.Equal(archive, CoverFinder.Find(Combine(@"y\book.zip"))!.Key);
        Assert.Equal(image, CoverFinder.Find(Combine(@"y\vol"))!.Key);
        Assert.DoesNotContain(_root, archive, StringComparison.OrdinalIgnoreCase);

        // The image's own folder name is part of its key: "vol\1.jpg" is not "other\1.jpg".
        Directory.Move(Combine(@"y\vol"), Combine(@"y\other"));
        Assert.NotEqual(image, CoverFinder.Find(Combine(@"y\other"))!.Key);
    }

    private static void AssertCover(string path, bool isArchive, Cover? cover)
    {
        Assert.NotNull(cover);
        Assert.Equal(path, cover.Path);
        Assert.Equal(isArchive, cover.IsArchive);
    }

    private string Combine(string relative) => Path.Combine(_root, relative);

    /// <summary>A ZIP whose entries hold their own names as bytes.</summary>
    private void Zip(string relative, params string[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Combine(relative))!);
        using var zip = new ZipArchive(File.Create(Combine(relative)), ZipArchiveMode.Create, false, Encoding.UTF8);
        foreach (var name in entries)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(Encoding.UTF8.GetBytes(Path.GetFileName(name)));
        }
    }

    private void Image(string relative)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Combine(relative))!);
        File.WriteAllBytes(Combine(relative), [1]);
    }
}
