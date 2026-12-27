using RSyncStageCraft.Ui;
namespace RSyncStageCraft.Tests;

public sealed class FolderUiTests
{
    [Fact]
    public void FolderPathsAreDistinctAndOrderedByBranch()
    {
        Assert.Equal(new[]{"Shop","Shop/Hats","Shop2"}, AppearanceTools.Tree(["Shop/Hats","shop","Shop2"]));
        Assert.False(AppearanceTools.Inside("Shop2","Shop"));
        Assert.True(AppearanceTools.Inside("shop/Hats","Shop"));
    }

    [Fact]
    public void NestedEmptyFoldersMoveOrRetireWithTheirParent()
    {
        string[] paths=["Shop","Shop/New","Shops"];
        Assert.Equal(new[]{"City","City/New","Shops"}, AppearanceTools.Rewrite(paths,"shop","City"));
        Assert.Equal(new[]{"Shops"}, AppearanceTools.Rewrite(paths,"Shop",null));
    }

    [Fact]
    public void MoveRejectsCyclesOverflowsAndImplicitMerges()
    {
        string[] paths=["Town","Town/A","Shop/Hats"];
        Assert.NotNull(AppearanceTools.CheckMove("Town","town/B",paths));
        Assert.NotNull(AppearanceTools.CheckMove("Town","SHOP",paths));
        Assert.NotNull(AppearanceTools.CheckMove("Town","1/2/3/4/5/6/7/8",paths));
        Assert.Null(AppearanceTools.CheckMove("Town","TOWN",paths));
        Assert.Null(AppearanceTools.CheckMove("Town","City",paths));
    }
}
