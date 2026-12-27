using RSyncStageCraft.Core.Actors.Humans;
using static RSyncStageCraft.Ui.AppearanceTools;

namespace RSyncStageCraft.Ui;

internal sealed class LibraryTree
{
    internal readonly record struct Row(string Path, LibraryLook? Look, int Depth, bool Closed)
    {
        internal int Following { get; init; }
        internal bool Children { get; init; }
        internal bool Continues(int level) => (Following & (1<<level))!=0;
    }
    internal int MaxDepth { get; private set; }
    internal readonly List<Row> Rows=new();
    private readonly HashSet<LibraryLook> shown=new();
    private readonly bool hasRoot;
    private bool temporaryRoot;

    // Keep all row identities and positions stable when dragging, even at full capacity.
    internal void ShowDropTarget(bool needed)
    {
        if (hasRoot || temporaryRoot==needed) return;
        if (needed) Rows.Add(new("",null,0,false));
        else Rows.RemoveAt(Rows.Count-1);
        temporaryRoot=needed;
    }
    internal bool Has(LibraryLook? look) => look!=null && shown.Contains(look);

    internal LibraryTree(string[] paths, LibraryLook[] looks, string search, bool favorites,
        HashSet<string> collapsed, bool foldersFirst, bool dropping)
    {
        var terms=search.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        bool Match(string path,LibraryLook? look)
        {
            foreach (var t in terms)
            {
                bool Contains(string? field,int start=0) =>
                    field!=null && field.AsSpan().Contains(t.AsSpan(start),StringComparison.OrdinalIgnoreCase);
                if (!(t switch
                {
                    "\u2605" => look?.Favorite==true,
                    _ when t.Length>2 && t[1]==':' => char.ToLowerInvariant(t[0]) switch
                    {
                        'f'=>Contains(path,2), 'n'=>Contains(look?.Name,2), 'd'=>Contains(look?.Notes,2),
                        _=>Contains(path)||Contains(look?.Name)||Contains(look?.Notes)
                    },
                    _=>Contains(path)||Contains(look?.Name)||Contains(look?.Notes)
                })) return false;
            }
            return true;
        }
        var hits=looks.Where(x=>(!favorites || x.Favorite) && Match(x.Folder,x))
            .ToLookup(x=>x.Folder,Names);
        var children=paths.ToLookup(Parent,Names);
        var filtering=terms.Length>0 || favorites;
        var visible=new HashSet<string>(Names);
        if (filtering)
        {
            foreach (var g in hits) visible.UnionWith(Ancestors(g.Key));
            if (!favorites)
                foreach (var p in paths) if (Match(p,null)) visible.UnionWith(Ancestors(p));
        }
        hasRoot=hits.Contains("");
        if (hasRoot) Visit("",0);
        foreach (var p in children[""]) Visit(p,0);
        // Encode sibling continuations once, so clipping never depends on earlier drawn rows.
        var mask=0;
        for (var i=Rows.Count-1;i>=0;i--)
        {
            var row=Rows[i];
            var level=row.Depth;
            MaxDepth=Math.Max(MaxDepth,level);
            mask &= (1<<(level+1))-1;
            Rows[i]=row with { Following=mask, Children=i+1<Rows.Count && Rows[i+1].Depth>level };
            if (level>0) mask |= 1<<level;
        }
        ShowDropTarget(dropping);
        void Visit(string path,int depth)
        {
            if (path!="" && filtering && !visible.Contains(path)) return;
            var closed=!filtering && collapsed.Contains(path);
            Rows.Add(new(path,null,depth,closed));
            if (closed) return;
            if (foldersFirst) Branches();
            foreach (var x in hits[path].OrderByDescending(x=>x.Favorite).ThenBy(x=>x.Name,Names))
            {
                Rows.Add(new(path,x,depth+1,false));
                shown.Add(x);
            }
            if (!foldersFirst) Branches();
            void Branches()
            {
                if (path!="") foreach (var p in children[path]) Visit(p,depth+1);
            }
        }
    }

    internal static bool DirectDelete(LibraryLook? armed,LibraryLook? selection,bool actionable,
        bool ctrl,bool shift,bool released) =>
        actionable && armed!=null && armed==selection && ctrl && shift && released;

    internal static float Width(float available,float ratio,float minLeft,float minRight) =>
        available<minLeft+minRight ? 0 :
        Math.Clamp(available*(float.IsFinite(ratio) ? ratio : .37f),minLeft,available-minRight);
}
