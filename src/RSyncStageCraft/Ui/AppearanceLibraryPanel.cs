using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;
using static RSyncStageCraft.Ui.AppearanceTools;
using ActionKind = RSyncStageCraft.HumanCatalogueRun.LibraryAction;

namespace RSyncStageCraft.Ui;

internal sealed class AppearanceLibraryPanel
{
    private enum Edit { Details, NewFolder, RenameFolder, MoveFolder, RemoveFolder, Delete, Replace }
    private Edit mode;
    private LibraryLook? selected;
    private LibraryMove? drag;
    private int dragFrame;
    private bool cancelDrag;
    private string? hoverPath,hoverRefusal;
    private string folder="", name="", notes="", search="", branch="", leaf="", parent="";
    private string? feedback, scope;
    private bool favorites, focusName, saveFailed;
    private readonly HashSet<string> collapsed=new(Names);
    private HumanCatalogueRun.LibraryView? seen;
    private string[] folders=[];
    private LibraryTree? tree;
    private LibraryLook? armed;
    private string? filter;
    private bool filteredFavorites,first;
    private bool creating;
    private bool Draft => selected==null && creating && (name.Length>0 || notes.Length>0);

    public void Disarm() { mode=Edit.Details; cancelDrag|=drag!=null; drag=null; armed=null; focusName=false; }
    public void Enter(HumanCatalogueRun? run)
    {
        Disarm();
        if (run!=null && !run.LibraryStatus.Working) feedback=run.StartLibrary(ActionKind.Read);
    }

    private static string Key(string root) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));

    private static string[] Virtual(PluginConnection connection,string key) =>
        connection.Configuration.AppearanceFolders?.GetValueOrDefault(key) ?? [];

    // Folder bookmarks are UI preferences only. Occupied paths always come from the committed index.
    private void Remember(PluginConnection connection,string key,string from,string? to)
    {
        var paths=Rewrite(Virtual(connection,key),from,to);
        var config=connection.Configuration.AppearanceFolders ??= new();
        if (paths.Length==0) config.Remove(key);
        else config[key]=paths;
        saveFailed=!connection.SaveBuildingPreferences();
        if (key==scope) filter=null;
    }

    internal void ObserveFolders(PluginConnection connection)
    {
        if (connection.HumanAppearanceDebug is not { } run) return;
        while (run.FolderChanges.TryDequeue(out var change))
            Remember(connection,Key(change.Root),change.From,change.To);
    }

    private void Reveal(string path)
    {
        search="";
        favorites=false; tree=null; collapsed.Remove(path);
        foreach (var item in Ancestors(path)) collapsed.Remove(item);
    }

    private void Select(LibraryLook? look,string path)
    {
        Disarm();
        selected=look; creating=false;
        folder=look?.Folder ?? path;
        name=look?.Name ?? "";
        notes=look?.Notes ?? "";
        feedback=null;
    }

    private void BeginFolder(Edit edit,string path)
    {
        Disarm();
        branch=path;
        parent=edit==Edit.NewFolder ? path : Parent(path);
        leaf=edit==Edit.NewFolder ? "" : Leaf(path);
        mode=edit;
        focusName=true;
        feedback=null;
    }

    private void RefreshTree(PluginConnection connection,LibraryLook[] looks)
    {
        var order=connection.Configuration.LibraryFoldersFirst;
        if (filter==null)
            folders=Tree(looks.Select(x=>x.Folder).Concat(Virtual(connection,scope!)
                .Where(x=>!string.IsNullOrEmpty(x) && AppearanceForm.Check("",x,"")==null)));
        if (tree!=null && search==filter && filteredFavorites==favorites && first==order)
        {
            tree.ShowDropTarget(drag!=null);
            return;
        }
        armed=null;
        tree=new LibraryTree(folders,looks,filter=search,filteredFavorites=favorites,collapsed,first=order,drag!=null);
    }

    public void Draw(PluginConnection connection,HumanCatalogueRun? run)
    {
        if (run==null) { ImGui.TextDisabled("Appearance services unavailable."); return; }
        var state=run.LibraryStatus;
        if (!ReferenceEquals(seen,state))
        {
            if (seen?.Source!=state.Source)
            {
                scope=state.Source==null ? null : Key(state.Source.CatalogueRoot);
                Select(null,""); collapsed.Clear(); Reveal("");
            }
            seen=state;
            filter=null;
            Disarm();
            if (!state.Working)
            {
                if (state.Focus is { } id && state.Looks.FirstOrDefault(x=>x.Id==id) is { } saved)
                {
                    Select(saved,"");
                    Reveal(saved.Folder);
                }
                else if (selected!=null && !state.Looks.Contains(selected))
                    Select(state.Looks.FirstOrDefault(x=>x.Id==selected.Id),"");
            }
        }
        var rows=state.Looks;
        var frame=ImGui.GetFrameCount();
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left)) cancelDrag=false;
        if (drag!=null && (frame!=dragFrame+1 || ImGui.IsKeyPressed(ImGuiKey.Escape) ||
            !ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseReleased(ImGuiMouseButton.Left)))
            Disarm();
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseReleased(ImGuiMouseButton.Left)) cancelDrag=false;
        dragFrame=frame;
        var moving=drag!=null || cancelDrag;
        string? hoverMessage=null;
        var dispatched=false;
        void Start(ActionKind kind)
        {
            feedback=run.StartLibrary(kind,selected,name,folder,notes);
            Disarm();
        }

        if (scope==null)
        {
            ImGui.TextWrapped(feedback ?? state.Message ?? "Open Storage to check the local appearance folder.");
            if (ImGui.Button("Refresh")) Start(ActionKind.Read);
            return;
        }

        using var disabled=ImRaii.Disabled(state.Working);
        var editing=selected!=null && (selected.Name!=name || selected.Folder!=folder || selected.Notes!=notes);
        var config=connection.Configuration;
        var h=ImGui.GetFrameHeight();
        var gap=ImGui.GetStyle().ItemSpacing.X;
        var split=UiText.Scaled(9);
        var avail=ImGui.GetContentRegionAvail();
        var width=avail.X-split;
        var left=LibraryTree.Width(width,config.LibrarySplitRatio,Math.Max(UiText.Scaled(175),6*h+5*gap+2),UiText.Scaled(224));
        var stacked=left==0;
        using (var pane=ImRaii.Child("##browser",stacked ? new Vector2(0,Math.Max(4*h,avail.Y*.42f)) : new Vector2(left,0)))
            if (pane) Browser();
        if (!stacked)
        {
            ImGui.SameLine(0,0);
            var at=ImGui.GetCursorScreenPos();
            ImGui.InvisibleButton("##library-width",new Vector2(split,Math.Max(1,avail.Y)));
            var active=ImGui.IsItemActive();
            if (active || ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
            var mid=at+new Vector2(split/2,0);
            ImGui.GetWindowDrawList().AddLine(mid,mid+new Vector2(0,avail.Y),
                ImGui.GetColorU32(active || ImGui.IsItemHovered() ? ImGuiCol.SeparatorActive : ImGuiCol.Separator));
            if (active) config.LibrarySplitRatio=Math.Clamp((left+ImGui.GetMousePos().X-mid.X)/width,.1f,.9f);
            if (ImGui.IsItemDeactivated()) saveFailed=!connection.SaveBuildingPreferences();
            ImGui.SameLine(0,0);
        }
        using var right=ImRaii.Child("##look-details",Vector2.Zero);
        if (!right || dispatched) return;
        if (state.Working) ImGui.TextDisabled("Updating local appearances...");
        else if ((feedback ?? state.Message) is { } message) Wrapped(message);
        if (saveFailed) Wrapped("Library preferences could not be saved. Check settings before reloading.");
        if (selected==null && !creating && mode==Edit.Details)
        {
            Wrapped("Choose a saved appearance or use + to save your current look.");
            Wrapped("Right-click for actions. Drop a look or folder onto a folder or one of its looks to move it immediately.");
            return;
        }
        if (mode is Edit.NewFolder or Edit.MoveFolder or Edit.RenameFolder or Edit.RemoveFolder)
        {
            DrawFolderEditor(connection,run,rows);
            return;
        }
        if (selected!=null)
        {
            Wrapped(Join(selected.Folder,selected.Name));
            if (!editing && tree?.Has(selected)!=true)
            {
                Disarm();
                if (ImGui.SmallButton("Reveal selection")) { Reveal(selected.Folder); collapsed.Remove(selected.Folder); }
                ImGui.SameLine();
                if (ImGui.SmallButton("Deselect")) Select(null,"");
                return;
            }
            if (editing)
            {
                mode=Edit.Details; armed=null;
                ImGui.TextDisabled("Finish editing to switch looks.");
            }
            if (mode is Edit.Replace or Edit.Delete)
            {
                Wrapped(mode==Edit.Delete ? "Delete this saved look from this PC? Placed actors and other copies keep their appearance."
                    : "Replace this saved look with your current appearance? Placed actors will keep their appearance.");
                if (ImGui.Button(mode==Edit.Delete ? "Delete saved look" : "Update saved look"))
                    Start(mode==Edit.Delete ? ActionKind.Delete : ActionKind.Update);
                ImGui.SameLine();
                if (ImGui.Button("Cancel")) Disarm();
                return;
            }
            using (ImRaii.Disabled(editing))
            {
                using (ImRaii.PushColor(ImGuiCol.Text,selected.Favorite ? Gold : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]))
                    if (Icon(FontAwesomeIcon.Star,"favorite",selected.Favorite ? "Unfavorite" : "Favorite")) Start(ActionKind.Favorite);
                PanelWidgets.NextButton("Replace with my look...");
                if (ImGui.Button("Replace with my look...")) mode=Edit.Replace;
            }
            ImGui.TextDisabled($"{selected.Files} files \u00B7 {selected.Bytes/1_000_000d:F1} MB saved locally");
        }
        else Wrapped("Save a new appearance");
        var submit=false;
        ImGui.Separator();
        ImGui.TextUnformatted("Appearance details");
        ImGui.SetNextItemWidth(-h-gap);
        if (focusName) { ImGui.SetKeyboardFocusHere(); focusName=false; }
        submit=ImGui.InputTextWithHint("##name","Appearance name",ref name,256,ImGuiInputTextFlags.EnterReturnsTrue);
        var finishName=ImGui.IsItemDeactivatedAfterEdit();
        var activeName=ImGui.IsItemActive();
        HumanLookControls.ItemTooltip("Up to 64 characters. Names must be unique within a folder.");
        if ((ImGui.IsItemFocused() || ImGui.IsItemDeactivated()) && ImGui.IsKeyPressed(ImGuiKey.Escape))
        { Select(selected,""); return; }
        ImGui.SameLine();
        submit|=Icon(FontAwesomeIcon.Check,"apply-name",selected==null ? "Save my appearance" : "Confirm name");
        var target=folder;
        using (ImRaii.Disabled(editing))
            Destination("Folder",ref target);
        if (target!=folder)
        {
            if (selected==null) folder=target;
            else { Move(new(selected.Folder,selected),target); return; }
        }
        ImGui.Separator();
        ImGui.TextUnformatted("Description");
        var box=Math.Clamp(ImGui.GetContentRegionAvail().Y-h*4,h*2,h*6);
        if (ImGui.InputTextMultiline("##notes",ref notes,1537,new Vector2(-1,box),
                ImGuiInputTextFlags.CtrlEnterForNewLine))
            feedback=null;
        var finishNotes=ImGui.IsItemDeactivatedAfterEdit();
        var activeNotes=ImGui.IsItemActive();
        if ((ImGui.IsItemFocused() || ImGui.IsItemDeactivated()) && ImGui.IsKeyPressed(ImGuiKey.Escape))
        { notes=selected?.Notes ?? ""; return; }
        HumanLookControls.ItemTooltip("Up to 512 characters. Use one paragraph. Existing looks save on Enter or when you leave the field.");
        if (selected==null && ImGui.SmallButton("Cancel")) { Select(null,""); return; }
        var error=AppearanceForm.Check(name,folder,notes);
        var taken=(selected==null || name!=selected.Name || folder!=selected.Folder) && AppearanceLibrary.NameTaken(rows,name,folder,selected?.Id);
        var dirty=selected!=null && (selected.Name!=name || selected.Folder!=folder || selected.Notes!=notes);
        if (error!=null) ImGui.TextWrapped(error);
        else if (taken)
        {
            ImGui.TextWrapped("That name is already used here.");
            if (selected!=null && ImGui.SmallButton("Revert details")) { Select(selected,""); return; }
            if (ImGui.SmallButton("Use available name")) { name=AppearanceLibrary.CopyName(rows,name,folder); return; }
            if (selected==null && ImGui.SmallButton("Update existing..."))
            {
                Select(rows.Single(x=>Names.Equals(x.Folder,folder) && Names.Equals(x.Name,name.Trim())),"");
                Reveal(folder); mode=Edit.Replace;
            }
            return;
        }
        var valid=error==null && !string.IsNullOrWhiteSpace(name) && !state.Working;
        using (ImRaii.Disabled(!valid))
        {
            if (selected==null)
            {
                if (ImGui.Button("Save My Appearance") || submit && valid) Start(ActionKind.Save);
                HumanLookControls.ItemTooltip("Save a snapshot on this PC. This does not change placed actors.");
            }
        }
        if (selected!=null && dirty && !state.Working)
        {
            bool confirm,confirmHeld;
            using (ImRaii.Disabled(!valid))
            {
                confirm=ImGui.SmallButton("Confirm");
                confirmHeld=ImGui.IsItemActive();
            }
            PanelWidgets.NextButton("Discard edits");
            var discard=ImGui.SmallButton("Discard edits");
            if (discard) { Select(selected,""); return; }
            // Both buttons activate on release. Suppress focus-loss saving while either is held.
            if (SaveEdit(valid,submit || confirm,confirmHeld || ImGui.IsItemActive(),
                finishName || finishNotes,activeName || activeNotes))
                Start(ActionKind.Rename);
        }

        void Move(LibraryMove source,string path)
        {
            Disarm();
            if (editing || Draft || state.Working || dispatched || !ReferenceEquals(state,run.LibraryStatus))
            { feedback="The library changed. Check your selection."; return; }
            if (source.Refusal(path,folders,rows) is { } why) { feedback=why; return; }
            var destination=source.Destination(path);
            dispatched=true;
            if (source.Look is { } look)
            {
                feedback=run.StartLibrary(ActionKind.Rename,look,look.Name,destination,look.Notes);
                return;
            }
            var anchor=rows.FirstOrDefault(x=>x==selected && AppearanceLibrary.WithinFolder(x,source.Source))
                ?? rows.FirstOrDefault(x=>AppearanceLibrary.WithinFolder(x,source.Source));
            if (anchor!=null)
            {
                feedback=run.StartLibrary(ActionKind.MoveFolder,anchor,destination,source.Source);
                return;
            }
            // A completely empty subtree exists only in the current storage root's preferences.
            var before=Virtual(connection,scope!);
            Remember(connection,scope!,source.Source,destination);
            if (saveFailed)
            {
                connection.Configuration.AppearanceFolders[scope!]=before;
                feedback="Could not save this move. The folder is unchanged.";
                return;
            }
            feedback="Folder moved.";
            Reveal(destination);
        }

        void Copy()
        {
            if (selected==null) return;
            if (AppearanceForm.Check(name,folder,notes)!=null || string.IsNullOrWhiteSpace(name))
            { feedback="Check the details before making a copy."; return; }
            if (AppearanceLibrary.NameTaken(rows,name,folder)) name=AppearanceLibrary.CopyName(rows,name,folder);
            Start(ActionKind.Duplicate);
        }

        void Browser()
        {
            ImGui.SetNextItemWidth(-2*(h+gap));
            ImGui.InputTextWithHint("##filter","Filter...",ref search,128);
            HumanLookControls.ItemTooltip("Search names, folders and descriptions. Combine words with spaces.\nn:hat   f:casual   d:evening   \u2605 favorites\nRight-click for sorting and folder actions.");
            Menu();
            ImGui.SameLine();
            if (Icon(FontAwesomeIcon.Times,"clear","Clear search and favorites filter")) Reveal(folder);
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Text,favorites ? Gold : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]))
                if (Icon(FontAwesomeIcon.Star,"favorites","Favorites only")) favorites=!favorites;
            var resetScroll=search!=filter || filteredFavorites!=favorites;
            RefreshTree(connection,rows);
            var model=tree!;
            using var locked=ImRaii.Disabled(editing || Draft);
            using (var list=ImRaii.Child("##library",new Vector2(0,-h-ImGui.GetStyle().ItemSpacing.Y)))
            {
                if (list)
                {
                    if (resetScroll) ImGui.SetScrollY(0);
                    if (model.Rows.Count==0) Wrapped(search.Length>0 || favorites ? "No matches." : "No saved looks yet.");
                    var height=ImGui.GetTextLineHeight()+UiText.Scaled(3);
                    var step=Math.Min(height*.85f,Math.Max(height*.54f,ImGui.GetContentRegionAvail().X/(model.MaxDepth+4)));
                    VirtualList.Draw(model.Rows.Count,height,i=>DrawRow(model.Rows[i],height,step));
                    Menu(true);
                }
            }
            if (drag is { } held && ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted(held.Label);
                if (hoverMessage!=null) ImGui.TextUnformatted(hoverMessage);
                ImGui.EndTooltip();
            }
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) drag=null;
            var ready=!moving && !dispatched && drag==null && mode==Edit.Details && ReferenceEquals(state,run.LibraryStatus) && model.Has(selected) && !editing && !state.Working && tree==model;
            if (Icon(FontAwesomeIcon.Plus,"new","Save a new appearance in the selected folder"))
            { Select(null,folder); creating=true; Reveal(folder); focusName=true; }
            ImGui.SameLine();
            if (Icon(FontAwesomeIcon.FolderPlus,"create","Create a folder")) BeginFolder(Edit.NewFolder,"");
            ImGui.SameLine();
            using (ImRaii.Disabled(!ready))
            {
                if (Icon(FontAwesomeIcon.Copy,"copy","Save as copy")) Copy();
                ImGui.SameLine();
                if (Icon(FontAwesomeIcon.Pen,"rename","Rename the selected appearance"))
                { Disarm(); focusName=true; }
            }
            ImGui.SameLine();
            if (Icon(FontAwesomeIcon.Sync,"reload","Refresh saved appearances")) Start(ActionKind.Read);
            ImGui.SameLine();
            using (ImRaii.Disabled(!ready))
            {
                var io=ImGui.GetIO();
                var click=Icon(FontAwesomeIcon.Trash,"delete","Delete this saved appearance...\nCtrl + Shift + click deletes immediately from this PC. This cannot be undone.");
                if (!ready || !io.KeyCtrl || !io.KeyShift) armed=null;
                else if (ImGui.IsItemActivated() && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) armed=selected;
                if (click && ready)
                {
                    if (LibraryTree.DirectDelete(armed,selected,ready,io.KeyCtrl,io.KeyShift,ImGui.IsMouseReleased(ImGuiMouseButton.Left)))
                        Start(ActionKind.Delete);
                    else mode=Edit.Delete;
                }
                if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) armed=null;
            }
        }

        void Menu(bool empty=false)
        {
            if (!moving && ImGui.IsMouseReleased(ImGuiMouseButton.Right) &&
                (empty ? ImGui.IsWindowHovered() && !ImGui.IsAnyItemHovered() : ImGui.IsItemHovered()))
                ImGui.OpenPopup("tree-options");
            using var popup=ImRaii.Popup("tree-options");
            if (!popup.Success) return;
            if (ImGui.Selectable("Expand all folders")) { collapsed.Clear(); Reveal(folder); }
            if (ImGui.Selectable("Collapse all folders")) { Reveal(""); collapsed.UnionWith(folders); collapsed.Add(""); }
            ImGui.Separator();
            var before=config.LibraryFoldersFirst;
            if (ImGui.Selectable("Folders first",before)) config.LibraryFoldersFirst=true;
            if (ImGui.Selectable("Looks first",!before)) config.LibraryFoldersFirst=false;
            if (before!=config.LibraryFoldersFirst)
            {
                saveFailed=!connection.SaveBuildingPreferences();
            }
        }

        void DrawRow(LibraryTree.Row node,float height,float step)
        {
            var (path,row,depth,closed)=node;
            using var id=ImRaii.PushId(row?.Id.ToString("N") ?? "folder/"+path);
            var at=ImGui.GetCursorScreenPos();
            var click=ImGui.Selectable("##row",row!=null && row==selected,ImGuiSelectableFlags.None,new Vector2(0,height));
            var draw=ImGui.GetWindowDrawList();
            var canMove=!editing && !Draft && !state.Working && !dispatched && mode==Edit.Details;
            var folderDrag=path.Length>0 && !favorites && string.IsNullOrWhiteSpace(search);
            if (canMove && (row!=null || folderDrag) && drag==null && !moving &&
                ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                hoverPath=null;
                drag=new(path,row);
                moving=true;
                armed=null;
            }
            if (canMove && drag is { } source && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
            {
                // The view is immutable throughout a drag. Always check again in Move on release.
                if (hoverPath!=path)
                {
                    hoverPath=path;
                    hoverRefusal=source.Refusal(path,folders,rows);
                }
                var refusal=hoverRefusal;
                var destination=path.Length>0 ? path : source.Look==null ? "Top level" : "Uncategorized";
                hoverMessage=refusal ?? "Move to "+destination;
                if (refusal==null)
                    draw.AddRect(at,new Vector2(at.X+ImGui.GetContentRegionAvail().X-1,at.Y+height),
                        ImGui.GetColorU32(new Vector4(1,.88f,.15f,1)));
                if (ImGui.IsMouseReleased(ImGuiMouseButton.Left))
                {
                    if (refusal==null) Move(source,path);
                    else feedback=refusal;
                }
            }
            var point=at+new Vector2(step*(depth+.5f),height/2);
            var color=ImGui.GetColorU32(Sky);
            var white=ImGui.GetColorU32(new Vector4(.95f,.95f,.95f,1));
            var r=height*.22f;
            var dy=new Vector2(0,(height+ImGui.GetStyle().ItemSpacing.Y)/2);
            for (var level=1;level<=depth;level++)
            {
                var stem=at+new Vector2(step*(level-.5f),height/2);
                var ink=level%2==1 ? color : white;
                if (level==depth)
                {
                    draw.AddLine(stem-dy,node.Continues(level) ? stem+dy : stem,ink);
                    draw.AddLine(stem,point-new Vector2(height*.5f,0),ink);
                }
                else if (node.Continues(level)) draw.AddLine(stem-dy,stem+dy,ink);
            }
            if (node.Children)
                draw.AddLine(point+new Vector2(0,r*1.2f),point+dy,depth%2==0 ? color : white);
            if (row==null)
            {
                if (closed) draw.AddTriangleFilled(point+new Vector2(-r,-r),point+new Vector2(r,0),point+new Vector2(-r,r),color);
                else draw.AddTriangleFilled(point-new Vector2(r,r),point+new Vector2(r,-r),point+new Vector2(0,r),color);
            }
            else if (row.Favorite)
            {
                using var tint=ImRaii.PushColor(ImGuiCol.Text,Gold);
                FavoriteMarker(point);
            }
            else draw.AddCircleFilled(point,r*.68f,ImGui.GetColorU32(ImGuiCol.Text));
            var title=path.Length==0 ? drag is { Look:null } ? "Top level" : "Uncategorized" : Leaf(path);
            draw.AddText(point+new Vector2(step*.7f,-ImGui.GetTextLineHeight()/2),
                row==null ? color : ImGui.GetColorU32(ImGuiCol.Text),row?.Name ?? title);
            if (row!=null)
            {
                if (click && !moving && !Draft && !editing && !state.Working) Select(row,"");
                if (!moving) HumanLookControls.ItemTooltip(Join(path,row.Name));
                if (!moving && !editing && !Draft && !state.Working && ImGui.IsItemHovered() && ImGui.IsMouseReleased(ImGuiMouseButton.Right)) ImGui.OpenPopup("look-menu");
                using var menu=ImRaii.Popup("look-menu");
                if (!menu.Success) return;
                if (ImGui.Selectable(row.Favorite ? "Unfavorite" : "Favorite")) { Select(row,""); Start(ActionKind.Favorite); }
                if (ImGui.Selectable("Rename...")) { Select(row,""); focusName=true; }
                if (ImGui.Selectable("Save as copy")) { Select(row,""); Copy(); }
                if (ImGui.Selectable("Move to folder...")) { Select(row,""); feedback="Choose a folder to move immediately."; }
                if (ImGui.Selectable("Replace with my look...")) { Select(row,""); mode=Edit.Replace; }
                if (ImGui.Selectable("Delete...")) { Select(row,""); mode=Edit.Delete; }
                return;
            }
            if (click && !moving && !editing && !Draft && !state.Working)
            {
                Reveal(path);
                if (!closed) collapsed.Add(path);
            }
            if (!moving) HumanLookControls.ItemTooltip(path.Length==0 ? title : folderDrag ? path : path+" (clear filters to drag folders)");
            if (!moving && !editing && !Draft && !state.Working && ImGui.IsItemHovered() && ImGui.IsMouseReleased(ImGuiMouseButton.Right)) ImGui.OpenPopup("folder-menu");
            using (var popup=ImRaii.Popup("folder-menu"))
            {
                if (popup.Success)
                {
                    if (path.Length>0 && folders.Any(p=>Names.Equals(Parent(p),path)))
                    {
                        if (ImGui.Selectable("Expand all descendants"))
                        { Reveal(path); collapsed.RemoveWhere(x=>Inside(x,path)); }
                        if (ImGui.Selectable("Collapse all descendants"))
                        { Reveal(path); collapsed.UnionWith(folders.Where(x=>!Names.Equals(x,path) && Inside(x,path))); }
                        ImGui.Separator();
                    }
                    if (selected!=null && !Names.Equals(selected.Folder,path) && tree?.Has(selected)==true &&
                        ImGui.Selectable("Move selected look here"))
                        Move(new(selected.Folder,selected),path);
                    if (ImGui.Selectable("New look here")) { Select(null,path); creating=true; Reveal(path); focusName=true; }
                    if (path.Length>0)
                    {
                        if (ImGui.Selectable("New subfolder...")) BeginFolder(Edit.NewFolder,path);
                        ImGui.Separator();
                        if (ImGui.BeginMenu("Manage folder"))
                        {
                            if (ImGui.MenuItem("Rename...")) BeginFolder(Edit.RenameFolder,path);
                            if (ImGui.MenuItem("Move...")) BeginFolder(Edit.MoveFolder,path);
                            ImGui.Separator();
                            if (ImGui.MenuItem("Remove...")) BeginFolder(Edit.RemoveFolder,path);
                            ImGui.EndMenu();
                        }
                    }
                }
            }
        }
    }

    internal static bool SaveEdit(bool valid,bool confirm,bool buttonHeld,bool finished,bool activeField) =>
        valid && !buttonHeld && (confirm || (finished && !activeField));

    private static void Wrapped(string text)
    {
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    private void Destination(string label,ref string value,string? exclude=null)
    {
        var top=label=="Parent" ? "Top level" : "Uncategorized";
        if (!ImGui.BeginCombo(label,value.Length==0 ? top : value)) return;
        if (ImGui.Selectable(top+"##root",value.Length==0)) value="";
        foreach (var path in folders)
        {
            if (exclude!=null && Inside(path,exclude)) continue;
            if (ImGui.Selectable(path,Names.Equals(value,path))) value=path;
        }
        ImGui.EndCombo();
    }

    private void DrawFolderEditor(PluginConnection connection,HumanCatalogueRun run,LibraryLook[] rows)
    {
        var submit=false;
        var create=mode==Edit.NewFolder;
        var remove=mode==Edit.RemoveFolder;
        var from=create ? "" : branch;
        var affected=rows.Where(x=>AppearanceLibrary.WithinFolder(x,from)).ToArray();
        if (!create) Wrapped(branch);
        if (remove)
            Wrapped($"Remove this folder and all subfolders? {affected.Length} looks move to Uncategorized. Matching names will be numbered.");
        else
        {
            if (mode!=Edit.MoveFolder)
            {
                ImGui.TextUnformatted("Folder name");
                ImGui.SetNextItemWidth(-ImGui.GetFrameHeight()-ImGui.GetStyle().ItemSpacing.X);
                if (focusName) { ImGui.SetKeyboardFocusHere(); focusName=false; }
                submit=ImGui.InputText("##folder-name",ref leaf,256,ImGuiInputTextFlags.EnterReturnsTrue);
                if ((ImGui.IsItemFocused() || ImGui.IsItemDeactivated()) && ImGui.IsKeyPressed(ImGuiKey.Escape)) { Disarm(); return; }
                ImGui.SameLine();
                submit|=Icon(FontAwesomeIcon.Check,"apply-folder","Confirm folder name");
            }
            if (mode!=Edit.RenameFolder) Destination("Parent",ref parent,create ? null : branch);
        }
        var to=remove ? null : Join(parent,leaf.Trim());
        var error=remove ? null : leaf.Trim().Length==0 || leaf.Contains('/') ? "Enter a single folder name." :
            CheckMove(from,to!,folders);
        if (create && Virtual(connection,scope!).Length>=4096) error="The folder list is full.";
        if (error!=null) ImGui.TextWrapped(error);
        using (ImRaii.Disabled(error!=null || !remove && to==from))
        {
            if (ImGui.Button(remove ? "Remove folder" : create ? "Create folder" : "Apply folder change") || submit && error==null && to!=from && !run.LibraryStatus.Working)
            {
                if (affected.Length==0)
                {
                    Remember(connection,scope!,from,to);
                    Select(null,to ?? ""); Reveal(folder);
                }
                else
                {
                    feedback=run.StartLibrary(remove ? ActionKind.RemoveFolder : ActionKind.MoveFolder,
                        affected.FirstOrDefault(x=>x.Id==selected?.Id) ?? affected[0],to ?? "",from);
                    Disarm();
                }
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) Disarm();
    }
}
