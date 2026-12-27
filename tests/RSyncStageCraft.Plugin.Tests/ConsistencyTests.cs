using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class ConsistencyTests
{
    private static LibraryLook Look(string path,string name="Look") =>
        new(Guid.NewGuid(),Guid.NewGuid(),"digest",name,path,"",false,null,100,1);

    [Fact]
    public void ParentLineSurvivesChildrenAndStopsAtFormal()
    {
        var t=new LibraryTree(["R4","R4/Casual","R4/Formal","Z"],
            [Look("R4/Casual","A"),Look("R4/Casual","B")],"",false,[],true,false);
        Assert.True(t.Rows[0].Children);
        Assert.True(t.Rows[1].Children);
        Assert.True(t.Rows[1].Continues(1));
        Assert.True(t.Rows[2].Continues(1));
        Assert.True(t.Rows[2].Continues(2));
        Assert.True(t.Rows[3].Continues(1));
        Assert.False(t.Rows[3].Continues(2));
        Assert.False(t.Rows[4].Continues(1));
        Assert.False(t.Rows[4].Children);
        Assert.Equal(2,t.MaxDepth);
    }

    [Fact]
    public void HiddenSiblingsDoNotLeaveDanglingLines()
    {
        string[] paths=["A","A/B","A/C","Z","Z/B"];
        var folded=new LibraryTree(paths,[Look("A/B")],"",false,["A/B"],true,false);
        Assert.False(folded.Rows[1].Children);
        Assert.True(folded.Rows[1].Continues(1));
        Assert.False(folded.Rows[2].Continues(1));
        var filtered=new LibraryTree(paths,[Look("A/B")],"n:Look",false,[],true,false);
        Assert.Equal(3,filtered.Rows.Count);
        Assert.All(filtered.Rows,r=>Assert.Equal(0,r.Following));
    }

    [Fact]
    public void ClippedRowsMatchIndependentForwardScan()
    {
        LibraryLook[] looks=[Look(""),Look("A"),Look("A/B"),Look("A/B/C/D/E/F/G/H"),Look("A/C"),Look("Z/A")];
        var paths=AppearanceTools.Tree(looks.Select(x=>x.Folder).Append("A/B/C/D/F"));
        foreach (var first in new[]{false,true})
        {
            var t=new LibraryTree(paths,looks,"",false,[],first,false);
            Assert.Equal(8,t.MaxDepth);
            for (int i=0;i<t.Rows.Count;i++)
            {
                var row=t.Rows[i];
                Assert.Equal(i+1<t.Rows.Count && t.Rows[i+1].Depth>row.Depth,row.Children);
                for (int d=1;d<=row.Depth;d++)
                {
                    var j=i+1;
                    while (j<t.Rows.Count && t.Rows[j].Depth>d) j++;
                    Assert.Equal(j<t.Rows.Count && t.Rows[j].Depth==d,row.Continues(d));
                }
            }
        }
    }

    [Fact]
    public void DiscardPressCannotTriggerFocusLossSave()
    {
        for (int flags=0;flags<32;flags++)
        {
            bool valid=(flags&1)>0,confirm=(flags&2)>0,held=(flags&4)>0,finished=(flags&8)>0,editing=(flags&16)>0;
            var expected=valid && !held && (confirm || finished && !editing);
            Assert.Equal(expected,AppearanceLibraryPanel.SaveEdit(valid,confirm,held,finished,editing));
        }
    }

    [Fact]
    public void CountsWrapBeforeOverlap()
    {
        Assert.Equal(400f,PanelWidgets.CountOffset(500,135,100,6));
        Assert.Equal(141f,PanelWidgets.CountOffset(241,135,100,6));
        Assert.Equal(-1f,PanelWidgets.CountOffset(240,135,100,6));
    }

    [Fact]
    public void CategoryCuesRemainDistinctAndMatchActors()
    {
        var colors=new[]{SceneHere.ActorKind,SceneHere.HumanKind,SceneHere.LightKind,SceneHere.FurnitureKind}
            .Select(PanelWidgets.Category).ToArray();
        Assert.Equal(4,colors.Distinct().Count());
        Assert.Equal(AppearanceTools.Sky,colors[1]);
        Assert.Equal(AppearanceTools.Gold,colors[2]);
        Assert.True(colors[0].Y>colors[0].X);
    }
}
