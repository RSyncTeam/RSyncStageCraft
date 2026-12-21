using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class BuildingShortcutTests
{
    [Fact]
    public void DuplicateDoesNotStealSelectionAfterContextChanges()
    {
        var start = new EditContext(new(Guid.NewGuid()), new(128, null), 1, 2, new(3));
        Assert.True(FurnitureWindow.CanSelectDuplicate(start, 1, start, 1));
        Assert.False(FurnitureWindow.CanSelectDuplicate(start, 1, null, 1));
        Assert.False(FurnitureWindow.CanSelectDuplicate(start, 1, start, 3));
        Assert.False(FurnitureWindow.CanSelectDuplicate(start, 1, start with { Session = 2 }, 1));
        Assert.False(FurnitureWindow.CanSelectDuplicate(start, 1, start with { Generation = 3 }, 1));
        Assert.False(FurnitureWindow.CanSelectDuplicate(start, 1, start with { Scene = null }, 1));
        Assert.False(FurnitureWindow.CanSelectDuplicate(start, 1, start with { Revision = new(4) }, 1));
    }

    [Theory]
    [InlineData(true, true, false, false, false, true)]
    [InlineData(false, true, false, false, false, false)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(true, true, true, false, false, false)]
    [InlineData(true, true, false, true, false, false)]
    [InlineData(true, true, false, false, true, false)]
    public void OnlyFocusedIdleEditorAcceptsOptInKeys(bool enabled, bool focused, bool typing, bool active, bool popup, bool expected)
    {
        Assert.Equal(expected, FurnitureWindow.CanUseShortcut(enabled, focused, typing, active, popup));
    }
}
