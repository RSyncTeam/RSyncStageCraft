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

    [Fact]
    public void StationaryDragUpdatesWhenShiftChangesButNeverReplaysACompletedDrag()
    {
        Assert.True(FurnitureGizmoOverlay.ReapplyModifier(true, true, false, true));
        Assert.True(FurnitureGizmoOverlay.ReapplyModifier(true, true, true, false));
        Assert.False(FurnitureGizmoOverlay.ReapplyModifier(true, true, true, true));
        Assert.False(FurnitureGizmoOverlay.ReapplyModifier(true, false, false, true));
        Assert.False(FurnitureGizmoOverlay.ReapplyModifier(false, true, true, false));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, true, false)]
    public void ShiftBypassRespectsTextAndPopupInput(bool shift, bool typing, bool popup, bool expected)
    {
        Assert.Equal(expected, FurnitureGizmoOverlay.ShiftBypass(shift, typing, popup));
    }
}
