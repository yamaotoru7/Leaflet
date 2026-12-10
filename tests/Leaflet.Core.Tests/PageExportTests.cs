using System.IO.Compression;
using System.Text;
using Leaflet.Core.Books;

namespace Leaflet.Core.Tests;

public sealed class PageExportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "LeafletTests", Guid.NewGuid().ToString("N"));

    public PageExportTests()
    {
        Directory.CreateDirectory(_dir);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void PagesOfTheSameNameInDifferentFoldersGetNumbered()
    {
        PageEntry[] pages = [new(@"a\1.jpg", 1, null), new(@"b\1.jpg", 1, null), new(@"c\1.JPG", 1, null), new("2.png", 1, null)];

        Assert.Equal(["1.jpg", "1 (2).jpg", "1 (3).JPG", "2.png"], PageExport.FileNames(pages));
    }

    [Fact]
    public void PagesOfAnArchiveAreWrittenAsFiles()
    {
        var zip = Path.Combine(_dir, "book.zip");
        WriteZip(zip, Encoding.UTF8, @"a\1.jpg", @"b\1.jpg", "表紙.jpg");
        using var book = new ArchiveBook(zip);

        var written = PageExport.Write(book, [0, 1, 2], Path.Combine(_dir, "out"));

        Assert.Equal(["表紙.jpg", "1.jpg", "1 (2).jpg"], written.Select(Path.GetFileName));
        Assert.Equal(@"b\1.jpg", File.ReadAllText(written[2]));
        Assert.Null(PageExport.OwnFiles(book, [0]));
    }

    [Fact]
    public void PagesOfAFolderAreTheirOwnFiles()
    {
        File.WriteAllBytes(Path.Combine(_dir, "1.jpg"), [1]);
        using var book = new FolderBook(_dir);

        Assert.Equal([Path.Combine(_dir, "1.jpg")], PageExport.OwnFiles(book, [0]));
    }

    [Fact]
    public void ATitleImageBecomesTheFirstPageOfAZipKeepingTheOtherEntries()
    {
        var zip = Path.Combine(_dir, "sjis.zip");
        WriteZip(zip, Encoding.GetEncoding(932), "001.jpg", @"第2話\002.jpg");
        var before = File.ReadAllBytes(zip);

        Assert.True(ZipTitle.CanWrite(zip));
        Assert.Equal("_title.png", ZipTitle.Write(zip, ".PNG", [1, 2, 3]));

        using (var book = new ArchiveBook(zip))
        {
            Assert.Equal(["_title.png", "001.jpg", @"第2話\002.jpg"], book.Pages.Select(p => p.Name));
            Assert.Equal([1, 2, 3], book.ReadPage(0));
            Assert.Equal(@"第2話\002.jpg", Encoding.UTF8.GetString(book.ReadPage(2)));
        }
        Assert.Equal("_title.png", ArchiveBook.ReadFirstPage(zip, long.MaxValue)!.Value.Name);
        // Another ZIP reader agrees (CRC included).
        using (var other = ZipFile.Open(zip, ZipArchiveMode.Read, Encoding.GetEncoding(932)))
        {
            Assert.Equal(3, other.Entries.Count);
            using var s = other.GetEntry("_title.png")!.Open();
            var buffer = new MemoryStream();
            s.CopyTo(buffer);
            Assert.Equal([1, 2, 3], buffer.ToArray());
        }
        // The entries that were there keep their bytes.
        var after = File.ReadAllBytes(zip);
        var entriesEnd = FirstCentralRecord(before);
        Assert.True(before.AsSpan(0, entriesEnd).SequenceEqual(after.AsSpan(0, entriesEnd)));
    }

    [Fact]
    public void ATitleImageReplacesTheOldOne()
    {
        var zip = Path.Combine(_dir, "book.cbz");
        WriteZip(zip, Encoding.UTF8, "1.jpg");
        ZipTitle.Write(zip, ".jpg", [1]);

        ZipTitle.Write(zip, ".png", [2]);

        using var book = new ArchiveBook(zip);
        Assert.Equal(["_title.png", "1.jpg"], book.Pages.Select(p => p.Name));
        Assert.Equal([2], book.ReadPage(0));
    }

    [Fact]
    public void OnlyAZipGetsATitleImage()
    {
        var fake = Path.Combine(_dir, "fake.rar");
        File.WriteAllBytes(fake, [0x52, 0x61, 0x72, 0x21, 0, 0, 0, 0]);

        Assert.False(ZipTitle.CanWrite(fake));
        Assert.Throws<NotSupportedException>(() => ZipTitle.Write(fake, ".jpg", [1]));
        Assert.Equal([0x52, 0x61, 0x72, 0x21, 0, 0, 0, 0], File.ReadAllBytes(fake));
    }

    [Fact]
    public void ATitleImageIsTheFirstPageOfAFolder()
    {
        File.WriteAllBytes(Path.Combine(_dir, "001.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(_dir, "_title.jpg"), [2]);

        using var book = new FolderBook(_dir);

        Assert.Equal(["_title.jpg", "001.jpg"], book.Pages.Select(p => p.Name));
    }

    private static int FirstCentralRecord(byte[] zip)
    {
        for (var i = 0; i < zip.Length - 4; i++)
        {
            if (BitConverter.ToUInt32(zip, i) == 0x02014b50) return i;
        }
        throw new InvalidDataException();
    }

    private static void WriteZip(string path, Encoding nameEncoding, params string[] names)
    {
        using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create, leaveOpen: false, nameEncoding);
        foreach (var name in names)
        {
            using var s = zip.CreateEntry(name.Replace('\\', '/'), CompressionLevel.Optimal).Open();
            s.Write(Encoding.UTF8.GetBytes(name));
        }
    }
}
