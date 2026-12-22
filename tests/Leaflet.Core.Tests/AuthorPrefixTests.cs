using Leaflet.Core.Books;

namespace Leaflet.Core.Tests;

public sealed class AuthorPrefixTests
{
    [Theory]
    [InlineData("荒井啓", "[荒井啓] タイトル.zip", "タイトル.zip")]
    [InlineData("Arai_Kei-荒井啓", "[荒井啓] タイトル.zip", "タイトル.zip")]
    [InlineData("チーム☆ラッキー (ほしとラッキー)", "[チーム☆ラッキー (ほしとラッキー)] 本.zip", "本.zip")]
    [InlineData("ほしとラッキー", "[チーム☆ラッキー (ほしとラッキー)] 本.zip", "本.zip")]  // an author of the circle
    [InlineData("三崎 (gonza)", "[三崎 (ぶぶづけ)] 本.zip", "本.zip")]                  // the circle
    [InlineData("ＡＢＣ", "[abc]本.zip", "本.zip")]                                       // width and case
    [InlineData("荒井啓", "[別人] タイトル.zip", "[別人] タイトル.zip")]                  // another author
    [InlineData("荒井啓", "[荒井啓].zip", "[荒井啓].zip")]                                // nothing would be left
    [InlineData("荒井啓", "タイトル [荒井啓].zip", "タイトル [荒井啓].zip")]              // not at the start
    [InlineData("A作品集", "[A] 本.zip", "[A] 本.zip")]                                   // one letter: the whole name only
    [InlineData("A", "[A] 本.zip", "本.zip")]
    public void StripsTheFoldersAuthor(string folder, string name, string expected)
    {
        Assert.Equal(expected, AuthorPrefix.Strip(folder, name));
    }

    [Fact]
    public void AuthorFoldersAreSortedByTheNameShown()
    {
        var root = Path.Combine(Path.GetTempPath(), "leaflet-author-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "荒井啓");
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var name in new[] { "[荒井啓] b.zip", "[サークル (荒井啓)] a.zip", "c.zip" })
            {
                File.WriteAllBytes(Path.Combine(folder, name), []);
            }
            Assert.Equal(["a.zip", "b.zip", "c.zip"], FolderListing.Entries(folder).Select(FolderListing.ShownName));
            Assert.Equal(["a.zip", "b.zip", "c.zip"], FolderListing.Children(folder).Select(FolderListing.ShownName));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
