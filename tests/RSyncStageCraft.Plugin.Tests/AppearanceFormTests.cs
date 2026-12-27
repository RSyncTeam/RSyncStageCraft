using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class AppearanceFormTests
{
    [Fact]
    public void LocalDetailsAllowUncategorizedAndNestedNames()
    {
        Assert.Null(AppearanceForm.Check("旅人", "", ""));
        Assert.Null(AppearanceForm.Check(new string('a',64), "Town/Shops", new string('b',512)));
        Assert.Null(AppearanceForm.Check("A", "1/2/3/4/5/6/7/8", ""));
    }

    [Fact]
    public void InvalidFoldersAreFlaggedBeforeCapture()
    {
        foreach (var path in new[] {"/Shop", "Shop/", "A//B", "A/ B", "A/..", "A/#", "1/2/3/4/5/6/7/8/9", new string('a',65)})
            Assert.NotNull(AppearanceForm.Check("Look",path,""));
    }

    [Fact]
    public void NamesAndNotesHaveIndependentLimits()
    {
        foreach (var name in new[] {".","..","A/B","A:B","A#B","A\\B",new string('a',65)})
            Assert.NotNull(AppearanceForm.Check(name,"",""));
        Assert.NotNull(AppearanceForm.Check("Look","",new string('a',513)));
        Assert.NotNull(AppearanceForm.Check("Look","","two\nlines"));
    }

    [Fact]
    public void TransferWarningsKeepExistingRange()
    {
        foreach (var n in new[] {1,500,10000})
        {
            Assert.True(AppearanceForm.TryWarning(n.ToString(),out var result));
            Assert.Equal(n,result);
        }
        foreach (var s in new[] {"", "0", "-1", "10001", "12 MB", "1.5", "9999999999999"})
            Assert.False(AppearanceForm.TryWarning(s,out _));
    }
}
