using Leaflet.Core.Files;
using Leaflet.Core.Settings;

namespace Leaflet.Core.Tests;

public sealed class FileRulesTests
{
    [Theory]
    [InlineData(false, false, FileAction.Move)]   // the same drive: move
    [InlineData(true, false, FileAction.Copy)]    // Ctrl: copy
    [InlineData(false, true, FileAction.Move)]    // Shift: move
    public void DroppingOnTheSameDrive(bool ctrl, bool shift, FileAction expected)
    {
        Assert.Equal(expected, FileRules.DropAction([@"R:\a\1.zip", @"R:\a\b"], @"R:\c", ctrl, shift));
    }

    [Fact]
    public void DroppingOnAnotherDriveCopiesUnlessShift()
    {
        Assert.Equal(FileAction.Copy, FileRules.DropAction([@"R:\a\1.zip"], @"D:\c", ctrl: false, shift: false));
        Assert.Equal(FileAction.Move, FileRules.DropAction([@"R:\a\1.zip"], @"D:\c", ctrl: false, shift: true));
        Assert.Equal(FileAction.Copy, FileRules.DropAction([@"\\nas\books\1.zip"], @"\\nas\other", ctrl: false, shift: false));
        Assert.Equal(FileAction.Move, FileRules.DropAction([@"\\nas\books\a\1.zip"], @"\\NAS\Books\b", ctrl: false, shift: false));
    }

    [Fact]
    public void NothingGoesIntoItselfOrMovesToWhereItIs()
    {
        Assert.Equal(FileAction.None, FileRules.DropAction([@"R:\a"], @"R:\a", ctrl: false, shift: false));
        Assert.Equal(FileAction.None, FileRules.DropAction([@"R:\a"], @"R:\a\b", ctrl: true, shift: false));
        Assert.Equal(FileAction.None, FileRules.DropAction([@"R:\a\1.zip"], @"R:\a\", ctrl: false, shift: false));
        // A copy into the same folder makes "- コピー" as in Explorer.
        Assert.Equal(FileAction.Copy, FileRules.DropAction([@"R:\a\1.zip"], @"R:\a", ctrl: true, shift: false));
        Assert.Equal(FileAction.None, FileRules.DropAction([], @"R:\a", ctrl: false, shift: false));
        Assert.Equal(FileAction.Move, FileRules.DropAction([@"R:\ab\1.zip"], @"R:\a", ctrl: false, shift: false));
    }

    [Fact]
    public void RelocateFollowsAMovedFolder()
    {
        Assert.Equal(@"S:\x\b\1.zip", FileRules.Relocate(@"R:\a\b\1.zip", @"R:\a", @"S:\x"));
        Assert.Equal(@"S:\x", FileRules.Relocate(@"r:\A\", @"R:\a", @"S:\x"));
        Assert.Null(FileRules.Relocate(@"R:\ab\1.zip", @"R:\a", @"S:\x"));
    }

    [Fact]
    public void SettingsFollowAMovedBook()
    {
        var now = new DateTime(2026, 12, 7);
        var settings = new AppSettings { LastLocation = @"R:\a\b" };
        settings.Remember(@"R:\a\b\1.zip", 3, "4.jpg", now);
        settings.Remember(@"R:\a\b\2.zip\inner", 1, "inner\\2.jpg", now);
        settings.Remember(@"R:\other.zip", 1, "2.jpg", now);
        settings.AddBookmark(@"R:\a\b\1.zip", 3, "4.jpg", now);

        settings.Relocate(@"R:\a\b", @"R:\c\新しい名前");

        Assert.Equal([@"R:\other.zip", @"R:\c\新しい名前\2.zip\inner", @"R:\c\新しい名前\1.zip"], settings.Positions.Select(p => p.Location));
        Assert.Equal(@"R:\c\新しい名前\1.zip", settings.Bookmarks.Single().Location);
        Assert.Equal(@"R:\c\新しい名前", settings.LastLocation);
        Assert.Equal(3, settings.ResumePage(@"R:\c\新しい名前\1.zip", ["1.jpg", "2.jpg", "3.jpg", "4.jpg", "5.jpg", "6.jpg"], 5));
    }

    [Fact]
    public void UniqueNameCountsUp()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "新しいフォルダー", "新しいフォルダー (2)" };
        Assert.Equal("新しいフォルダー (3)", FileRules.UniqueName("新しいフォルダー", taken.Contains));
        Assert.Equal("別", FileRules.UniqueName("別", taken.Contains));
    }

    [Theory]
    [InlineData("第1巻.zip", true)]
    [InlineData("a:b", false)]
    [InlineData("a?", false)]
    [InlineData("  ", false)]
    [InlineData("name.", false)]
    [InlineData("CON", false)]
    [InlineData("con.zip", false)]
    [InlineData("COM1", false)]
    [InlineData("COMICS", true)]
    public void NameProblem(string name, bool ok)
    {
        Assert.Equal(ok, FileRules.NameProblem(name) is null);
    }
}
