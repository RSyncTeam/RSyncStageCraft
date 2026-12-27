using System.Diagnostics;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Ui;
using Xunit.Abstractions;

namespace RSyncStageCraft.Tests;

public sealed class LibraryMoveTests(ITestOutputHelper output)
{
    private static LibraryLook Look(string folder,string name="A") =>
        new(Guid.NewGuid(),Guid.NewGuid(),"digest",name,folder,"Notes",true,null,100,1);

    [Fact]
    public void TargetLookMeansItsParentAndNeverReplacesIt()
    {
        var a=Look("Left");
        var b=Look("Right","B");
        var move=new LibraryMove(a.Folder,a);
        var tree=new LibraryTree(["Left","Right"],[a,b],"",false,[],true,true);
        var path=tree.Rows.Single(r=>r.Look==b).Path;
        Assert.Equal("Right",move.Destination(path));
        Assert.Null(move.Refusal(path,["Left","Right"],[a,b]));
        Assert.NotNull(move.Refusal(path,["Left","Right"],[a,b with {Name="a"}]));
    }

    [Fact]
    public void RejectStaleMissingAndUnchangedMoves()
    {
        var a=Look("Left");
        var move=new LibraryMove(a.Folder,a);
        Assert.NotNull(move.Refusal("",["Left"],[a with {Revision=Guid.NewGuid()}]));
        Assert.NotNull(move.Refusal("Missing",["Left"],[a]));
        Assert.NotNull(move.Refusal("left",["Left"],[a]));
        Assert.Null(move.Refusal("",["Left"],[a]));
    }

    [Fact]
    public void FolderMovesCannotMergeOrRecurse()
    {
        var move=new LibraryMove("Town",null);
        string[] paths=["Town","Town/Inn","Towns","Towns/Town","Towns2"];
        foreach (var target in new[]{"Town","town/Inn","Towns","","Lost"})
            Assert.NotNull(move.Refusal(target,paths,[]));
        Assert.Null(move.Refusal("Towns2",paths,[]));
        Assert.Equal("Towns2/Town",move.Destination("Towns2"));
        Assert.NotNull(new LibraryMove("",null).Refusal("Town",paths,[]));
    }

    [Fact]
    public void MoveRetainsEmptyNestedBookmarksAndAcceptsTopLevel()
    {
        var move=new LibraryMove("Town/Inn",null);
        string[] paths=["Town","Town/Inn","Town/Inn/Empty","Town/Inn2"];
        Assert.Null(move.Refusal("",paths,[]));
        Assert.Equal(new[]{"Inn","Inn/Empty","Town","Town/Inn2"},
            AppearanceTools.Rewrite(paths,move.Source,move.Destination("")));
    }

    [Fact]
    public void RefuseOverdeepDescendantEvenWhenParentFits()
    {
        var move=new LibraryMove("A",null);
        Assert.NotNull(move.Refusal("X",AppearanceTools.Tree(["A/B/C/D/E/F/G/H","X"]),[]));
        Assert.Null(move.Refusal("X",AppearanceTools.Tree(["A/B/C/D/E/F/G","X"]),[]));
    }

    [Fact]
    public void DestinationValidationAtCapacity()
    {
        var rows=Enumerable.Range(0,4096).Select(i=>Look("Group/"+i)).ToArray();
        var folders=AppearanceTools.Tree(rows.Select(x=>x.Folder).Append("Empty"));
        var tree=new LibraryTree(folders,rows,"",false,[],true,false);
        var original=tree.Rows.ToArray();
        tree.ShowDropTarget(true);
        tree.ShowDropTarget(true);
        Assert.Equal(original.Length+1,tree.Rows.Count);
        Assert.Equal("",tree.Rows[^1].Path);
        tree.ShowDropTarget(false);
        tree.ShowDropTarget(false);
        Assert.Equal(original,tree.Rows);
        var root=new LibraryTree([], [Look("")],"",false,[],true,false);
        root.ShowDropTarget(true);
        root.ShowDropTarget(false);
        Assert.Equal(2,root.Rows.Count);
        var move=new LibraryMove(rows[^1].Folder,rows[^1]);
        var branch=new LibraryMove("Group",null);
        var timer=Stopwatch.StartNew();
        for (int i=0;i<64;i++) Assert.Null(move.Refusal("Empty",folders,rows));
        var lookMs=timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        for (int i=0;i<16;i++) Assert.Null(branch.Refusal("Empty",folders,rows));
        output.WriteLine($"4096 entries, mean look {lookMs/64:F3} ms, subtree {timer.Elapsed.TotalMilliseconds/16:F3} ms");
    }
}
