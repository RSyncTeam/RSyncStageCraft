using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The polish items' shared texts. Each disabled action
/// names why, a list tells empty from no results, and a destructive
/// confirmation names what it affects, bounded.
/// </summary>
public sealed class UiTextTests
{
    [Fact]
    public void NoNamesGiveAnEmptyFragment() => Assert.Equal(string.Empty, UiText.Names(Array.Empty<string>()));

    [Theory]
    [InlineData(new[] { "A" }, "\"A\"")]
    [InlineData(new[] { "A", "B" }, "\"A\" and \"B\"")]
    [InlineData(new[] { "A", "B", "C" }, "\"A\", \"B\" and \"C\"")]
    [InlineData(new[] { "A", "B", "C", "D", "E" }, "\"A\", \"B\", \"C\", \"D\" and \"E\"")]
    [InlineData(new[] { "A", "B", "C", "D", "E", "F" }, "\"A\", \"B\", \"C\", \"D\", \"E\" and 1 more")]
    public void NamesAreQuotedJoinedAndBounded(string[] names, string expected) => Assert.Equal(expected, UiText.Names(names));

    [Fact]
    public void ALongListShowsOnlyTheBoundAndCountsTheRest()
    {
        var names = Enumerable.Range(1, 40).Select(index => "look " + index).ToArray();
        var text = UiText.Names(names);
        Assert.Contains("\"look 5\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"look 6\"", text, StringComparison.Ordinal);
        Assert.EndsWith("and 35 more", text, StringComparison.Ordinal);
        Assert.Equal("\"look 1\", \"look 2\" and 38 more", UiText.Names(names, 2));
    }

    [Fact]
    public void ABoundBelowOneIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => UiText.Names(new[] { "A" }, 0));
        Assert.Throws<ArgumentNullException>(() => UiText.Names(null!));
    }

    [Theory]
    [InlineData(0, 0, "Add one.", "No saved looks yet. Add one.")]
    [InlineData(0, 0, "", "No saved looks yet.")]
    [InlineData(4, 0, "Add one.", "No saved looks match the search.")]
    [InlineData(4, 4, "Add one.", "4 saved looks")]
    [InlineData(4, 2, "Add one.", "2 of 4 saved looks")]
    public void TheListLineTellsEmptyFromNoResults(int total, int shown, string hint, string expected) =>
        Assert.Equal(expected, UiText.ListLine("saved looks", total, shown, hint));

    [Fact]
    public void TheListsAreMarkedNotCurrentOnlyWhileRefused()
    {
        Assert.Null(UiText.NotCurrent(null));
        var text = UiText.NotCurrent("Connect to the RSC server first");
        Assert.NotNull(text);
        Assert.Contains("not current", text, StringComparison.Ordinal);
        Assert.Contains("Connect to the RSC server first", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, true, false, UiText.NotConnected)]
    [InlineData(false, false, true, UiText.NotConnected)]
    [InlineData(true, true, true, UiText.ActorPending)]
    [InlineData(true, false, true, UiText.ActorPending)]
    [InlineData(true, false, false, UiText.ActorBusy)]
    [InlineData(true, true, false, null)]
    public void AnActorRowNamesWhyItIsLocked(bool connected, bool canEdit, bool pending, string? expected) =>
        Assert.Equal(expected, UiText.ActorBlock(connected, canEdit, pending));

    [Theory]
    [InlineData(true, true, UiText.LooksLoading)]
    [InlineData(true, false, UiText.LooksLoading)]
    [InlineData(false, false, UiText.AppearancesUnavailable)]
    [InlineData(false, true, null)]
    public void LoadingLooksNamesWhyItIsDisabled(bool loading, bool available, string? expected) =>
        Assert.Equal(expected, UiText.LoadLooksBlock(loading, available));

    [Theory]
    [InlineData(false, false, UiText.InvalidName)]
    [InlineData(false, true, UiText.InvalidName)]
    [InlineData(true, true, UiText.SameName)]
    [InlineData(true, false, null)]
    public void RenameNamesWhyItIsDisabled(bool valid, bool unchanged, string? expected) =>
        Assert.Equal(expected, UiText.RenameBlock(valid, unchanged));

    [Fact]
    public void AConfirmationNamesItsScope()
    {
        Assert.Equal("In the default folder", UiText.RootScope(null));
        Assert.Equal(@"At the data root D:\RSC", UiText.RootScope(@"D:\RSC"));
    }

    [Fact]
    public void DeletingAnEntryNamesItAndSaysThisPcIsNotChanged()
    {
        var text = UiText.DeleteEntryQuestion("Evening dress");
        Assert.Contains("\"Evening dress\"", text, StringComparison.Ordinal);
        Assert.Contains("on the server", text, StringComparison.Ordinal);
        Assert.Contains("Saved looks on this PC are not changed", text, StringComparison.Ordinal);
    }

    [Fact]
    public void RemovingLooksCountsAllAndNamesAtMostTheBound()
    {
        var labels = Enumerable.Range(1, 7).Select(index => "L" + index).ToArray();
        var text = UiText.RemoveLooksQuestion(labels);
        Assert.StartsWith("Removes 7 saved look(s) from this PC: ", text, StringComparison.Ordinal);
        Assert.Contains("\"L5\" and 2 more", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"L6\"", text, StringComparison.Ordinal);
        Assert.Contains("published copies and placed actors are not changed", text, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryReasonIsASentenceWithOneAction()
    {
        foreach (var text in new[]
                 {
                     UiText.ActorPending, UiText.NotConnected, UiText.ActorBusy, UiText.LooksLoading, UiText.AppearancesUnavailable,
                     UiText.UsedHere, UiText.AlreadySavedSetting, UiText.InvalidName, UiText.SameName, UiText.PlaceNote,
                 })
        {
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.True(char.IsUpper(text[0]), text);
            Assert.EndsWith(".", text, StringComparison.Ordinal);
        }
    }
}
