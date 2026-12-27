using System.Diagnostics;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Ui;
using Xunit.Abstractions;

namespace RSyncStageCraft.Tests;

public sealed class LibraryTreeTests(ITestOutputHelper output)
{
    private static LibraryLook Look(string path,bool favorite=false) =>
        new(Guid.NewGuid(),Guid.NewGuid(),"digest","Hat",path,"Evening wear",favorite,null,123,1);

    private static LibraryTree Tree(LibraryLook[] looks,string query="",bool stars=false,
        string[]? closed=null,bool first=true,bool drop=false) =>
        new(AppearanceTools.Tree(looks.Select(x=>x.Folder).Append("Spare")),looks,query,stars,
            new HashSet<string>(closed ?? [],AppearanceTools.Names),first,drop);

    [Fact]
    public void CollapseAndSearchPreserveParentsAndIsolateSiblingNames()
    {
        var x=Look("Shop/Hats",true);
        var y=Look("Shop2");
        LibraryLook[] a=[x,y];
        var closed=Tree(a,closed:["shop"]);
        Assert.False(closed.Has(x));
        Assert.True(closed.Has(y));
        var matched=Tree(a,"N:hat f:HATS d:even ★",closed:["Shop"]);
        Assert.True(matched.Has(x));
        Assert.False(matched.Has(y));
        Assert.Equal(new[]{"Shop","Shop/Hats","Shop/Hats"},matched.Rows.Select(r=>r.Path));
        Assert.Equal(new[]{0,1,2},matched.Rows.Select(r=>r.Depth));
        Assert.Empty(Tree(a,"d:Hats").Rows);
        Assert.Empty(Tree(a,"n:Shop").Rows);
    }

    [Fact]
    public void EmptyFoldersDropTargetsAndFavoritesRemainDistinct()
    {
        var a=Look("A");
        var b=Look("A",true);
        Assert.Equal(b,Tree([a,b]).Rows[1].Look);
        Assert.Single(Tree([a,b],"spare").Rows);
        Assert.Equal(2,Tree([a,b],stars:true).Rows.Count);
        Assert.DoesNotContain(Tree([a]).Rows,x=>x.Path=="");
        Assert.Equal("",Tree([a],drop:true).Rows[^1].Path);
        Assert.Equal(Tree([a]).Rows,Tree([a],drop:true).Rows.SkipLast(1));
        Assert.DoesNotContain(Tree([Look("")],closed:[""]).Rows,x=>x.Look!=null);
    }

    [Fact]
    public void SortChangesOrderOnly()
    {
        var a=Look("A");
        var b=Look("A/B");
        Assert.Equal(b,Tree([a,b]).Rows[2].Look);
        Assert.Equal(a,Tree([a,b],first:false).Rows[1].Look);
        Assert.Equal(b,Tree([a,b],first:false).Rows[3].Look);
    }

    [Fact]
    public void BypassRequiresTheSameVisibleUnchangedSelectionAndBothModifiersAtRelease()
    {
        var a=Look("A");
        LibraryLook?[] targets=[null,a,a with { Revision=Guid.NewGuid() },Look("A")];
        foreach (var target in targets)
        for (var bits=0;bits<16;bits++)
            Assert.Equal(target==a && bits==15,LibraryTree.DirectDelete(a,target,
                (bits&1)!=0,(bits&2)!=0,(bits&4)!=0,(bits&8)!=0));
        Assert.False(LibraryTree.DirectDelete(null,null,true,true,true,true));
    }

    [Fact]
    public void DividerClampsOrStacksAtNarrowWidths()
    {
        Assert.Equal(0f,LibraryTree.Width(400,-1,182,224));
        Assert.Equal(182f,LibraryTree.Width(500,-1,182,224));
        Assert.Equal(276f,LibraryTree.Width(500,2,182,224));
        Assert.Equal(185f,LibraryTree.Width(500,float.NaN,182,224));
    }

    [Fact]
    public void LargeLibraryKeepsExactlyOneRowPerLook()
    {
        var looks=Enumerable.Range(0,4096).Select(i=>Look($"A/{i%128}",i%2==0)).ToArray();
        var paths=AppearanceTools.Tree(looks.Select(x=>x.Folder));
        var watch=Stopwatch.StartNew();
        var tree=new LibraryTree(paths,looks,"",false,[],true,false);
        var build=watch.Elapsed.TotalMilliseconds;
        Assert.Equal(4225,tree.Rows.Count);
        watch.Restart();
        var hits=new LibraryTree(paths,looks,"d:even n:ha",true,[],true,false);
        var filter=watch.Elapsed.TotalMilliseconds;
        Assert.Equal(2113,hits.Rows.Count);
        watch.Restart();
        var allocated=GC.GetAllocatedBytesForCurrentThread();
        var count=0;
        for (var i=0;i<100000;i++) if (hits.Has(looks[i%4096])) count++;
        var bytes=GC.GetAllocatedBytesForCurrentThread()-allocated;
        output.WriteLine($"4096 build {build:F2} ms, filter {filter:F2} ms, 100k checks {watch.Elapsed.TotalMilliseconds:F2} ms, {bytes} bytes");
        Assert.Equal(50000,count);
    }
}
