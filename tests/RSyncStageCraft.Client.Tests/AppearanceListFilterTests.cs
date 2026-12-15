using System.Text;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Appearances UI the lists' name search, My appearances' folder filter,
/// and the folder rule of the recorded server baseline. Text only.
/// </summary>
public sealed class AppearanceListFilterTests
{
    [Theory]
    [InlineData("Smoke P CP", "", true)]
    [InlineData("Smoke P CP", null, true)]
    [InlineData("Smoke P CP", "   ", true)]
    [InlineData("Smoke P CP", "smoke", true)]
    [InlineData("Smoke P CP", "P CP", true)]
    [InlineData("Smoke P CP", "  p cp  ", true)]
    [InlineData("Smoke P CP", "SMOKE P", true)]
    [InlineData("Smoke P CP", "Test3", false)]
    [InlineData("", "a", false)]
    [InlineData(null, "a", false)]
    [InlineData(null, "", true)]
    public void SearchMatchesTheTrimmedTextAnywhereInTheNameIgnoringCapitalization(string? name, string? query, bool matches) =>
        Assert.Equal(matches, AppearanceListFilter.Matches(name, query));

    [Fact]
    public void FoldersAreTheDistinctNonEmptyNamesWithTheirCaseSortedIgnoringCapitalization()
    {
        var folders = AppearanceListFilter.Folders(["Party", "", null, "outfits", "Party", "party", "Outfits/Summer"]);

        Assert.Equal(new[] { "outfits", "Outfits/Summer", "Party", "party" }, folders);
    }

    [Theory]
    [InlineData("Party", null, true)]
    [InlineData("", null, true)]
    [InlineData("", "", true)]
    [InlineData(null, "", true)]
    [InlineData("Party", "", false)]
    [InlineData("Party", "Party", true)]
    [InlineData("party", "Party", false)]
    [InlineData("", "Party", false)]
    public void TheFolderFilterShowsAllNoFolderOrExactlyOneFolder(string? entryFolder, string? filter, bool shown) =>
        Assert.Equal(shown, AppearanceListFilter.InFolder(entryFolder, filter));

    [Theory]
    [InlineData("")]
    [InlineData("Party")]
    [InlineData("Outfits / Summer")]
    [InlineData("Ünïcödé 名前")]
    [InlineData("a b")]
    public void AValidFolderOrTheEmptyClearIsAccepted(string folder) =>
        Assert.Null(AppearanceFolderName.Refusal(folder));

    [Fact]
    public void AFolderOfExactly128Utf8BytesIsAcceptedAndOneMoreIsRefused()
    {
        var ascii = new string('a', 128);
        Assert.Equal(128, Encoding.UTF8.GetByteCount(ascii));
        Assert.Null(AppearanceFolderName.Refusal(ascii));
        Assert.Equal("a folder can be at most 128 UTF-8 bytes", AppearanceFolderName.Refusal(ascii + "a"));
        // Bytes, not characters: 43 three-byte characters are 129 bytes.
        var wide = new string('名', 43);
        Assert.Equal(129, Encoding.UTF8.GetByteCount(wide));
        Assert.Equal("a folder can be at most 128 UTF-8 bytes", AppearanceFolderName.Refusal(wide));
        Assert.Null(AppearanceFolderName.Refusal(wide[..42] + "aa"));
    }

    [Theory]
    [InlineData(" Party", "a folder cannot start or end with a space")]
    [InlineData("Party ", "a folder cannot start or end with a space")]
    [InlineData("\tParty", "a folder cannot start or end with a space")]
    [InlineData("Par\tty", "a folder cannot hold a control character, a tab or a line break")]
    [InlineData("Par\nty", "a folder cannot hold a control character, a tab or a line break")]
    [InlineData("Par\u0000ty", "a folder cannot hold a control character, a tab or a line break")]
    [InlineData("Par\u007Fty", "a folder cannot hold a control character, a tab or a line break")]
    [InlineData("Par\u0085ty", "a folder cannot hold a control character, a tab or a line break")]
    [InlineData("Par\uFFFDty", "a folder cannot hold the replacement character (U+FFFD)")]
    public void AFolderTheServerWouldRefuseIsRefusedWithItsReason(string folder, string reason) =>
        Assert.Equal(reason, AppearanceFolderName.Refusal(folder));

    [Fact]
    public void AnUnpairedSurrogateIsRefusedAsInvalidNotAsTheReplacementCharacter()
    {
        // Built at run time: a lone surrogate in attribute data can reach the test as U+FFFD instead.
        var folder = "Par" + (char)0xD800 + "ty";
        Assert.True(char.IsHighSurrogate(folder[3]));
        Assert.DoesNotContain('\uFFFD', folder);
        Assert.Equal("a folder cannot hold an invalid character", AppearanceFolderName.Refusal(folder));
        Assert.Equal("a folder cannot hold an invalid character", AppearanceFolderName.Refusal("Par" + (char)0xDC00));
    }

    [Fact]
    public void NullIsNeverAFolderToSend() =>
        Assert.Equal("a folder is required (an empty folder clears it)", AppearanceFolderName.Refusal(null));

    [Fact]
    public void AMoveSendsOnlyTheFolder()
    {
        // The edit sets Folder only, so the name, description and publication are left as they are.
        var edit = new AppearanceBundleEdit(Folder: "Party");
        Assert.Null(edit.Name);
        Assert.Null(edit.Description);
        Assert.Null(edit.Published);
        Assert.Equal("Party", edit.Folder);
    }
}
