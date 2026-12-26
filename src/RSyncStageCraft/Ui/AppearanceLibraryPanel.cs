using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RSyncStageCraft.Core.Actors.Humans;
using ActionKind = RSyncStageCraft.HumanCatalogueRun.LibraryAction;

namespace RSyncStageCraft.Ui;

internal sealed class AppearanceLibraryPanel
{
    private Guid? selection;
    private bool favoritesOnly;
    private readonly HashSet<string> collapsed=new(StringComparer.OrdinalIgnoreCase);
    private string search="",name="",folder="",notes="";
    private string? feedback;
    private LibraryLook? confirmed;
    private ActionKind? action;
    private object? source;
    private HumanCatalogueRun.LibraryView? seen;

    public void Disarm() { confirmed=null; action=null; }
    public void Enter(HumanCatalogueRun? run)
    {
        Disarm();
        if (run != null && !run.LibraryStatus.Working) feedback=run.StartLibrary(ActionKind.Read);
    }

    public void Draw(HumanCatalogueRun? run)
    {
        if (run == null) { ImGui.TextDisabled("Appearance services unavailable."); return; }
        var state = run.LibraryStatus;
        if (source != state.Source)
        {
            source=state.Source;
            selection=null;
            name=folder=notes=search="";
            collapsed.Clear(); favoritesOnly=false;
            Disarm();
        }
        if (!ReferenceEquals(seen,state))
        {
            seen=state;
            if(state.Focus is { } id && state.Looks.FirstOrDefault(x=>x.Id==id) is { } saved)
            {
                selection=id; name=saved.Name; folder=saved.Folder; notes=saved.Notes;
                search=""; feedback=null; collapsed.Remove(folder); if(!saved.Favorite) favoritesOnly=false; Disarm();
            }
        }
        var selected=state.Looks.FirstOrDefault(x=>x.Id==selection);
        void Start(ActionKind kind)
        {
            feedback=run.StartLibrary(kind,selected,name,folder,notes);
            Disarm();
        }
        ImGui.TextUnformatted("Appearance Library");
        ImGui.SameLine();
        if (ImGui.SmallButton("Refresh") && !state.Working) Start(ActionKind.Read);
        ImGui.SameLine();
        ImGui.Checkbox("Favorites only",ref favoritesOnly);
        if (state.Working) ImGui.TextDisabled("Preparing local files...");
        else if ((feedback ?? state.Message) is { } message) ImGui.TextWrapped(message);
        using var disabled=ImRaii.Disabled(state.Working);
        ImGui.InputTextWithHint("##filter","Search looks, folders and notes",ref search,128);
        if (state.Looks.Length == 0)
            ImGui.TextWrapped("Save your current appearance to use it later. Earlier versions’ looks remain on disk.");
        else
        {
            using var list=ImRaii.Child("##library",new System.Numerics.Vector2(0,UiText.Scaled(136)));
            if (list)
            {
                foreach(var group in state.Looks.Where(x=>(!favoritesOnly || x.Favorite) &&
                    (x.Name.Contains(search,StringComparison.OrdinalIgnoreCase) ||
                     x.Folder.Contains(search,StringComparison.OrdinalIgnoreCase) || x.Notes.Contains(search,StringComparison.OrdinalIgnoreCase)))
                    .GroupBy(x=>x.Folder,StringComparer.OrdinalIgnoreCase).OrderBy(g=>g.Key))
                {
                    var key=group.Key;
                    var closed=collapsed.Contains(key) && search.Length==0;
                    var title=key.Length==0 ? "Uncategorized" : key;
                    using var groupId=ImRaii.PushId("folder/"+key);
                    if(ImGui.Selectable((closed ? "+ " : "− ")+title+" ("+group.Count()+")") && search.Length==0)
                    {
                        if(closed) collapsed.Remove(key); else collapsed.Add(key);
                    }
                    if(closed) continue;
                    foreach(var row in group.OrderByDescending(x=>x.Favorite).ThenBy(x=>x.Name))
                    {
                    using var id=ImRaii.PushId(row.Id.ToString("N"));
                    var label=(row.Favorite?"    * ":"    ")+row.Name;
                    if (!ImGui.Selectable(label,selection==row.Id)) continue;
                    selection=row.Id; name=row.Name; folder=row.Folder; notes=row.Notes;
                    Disarm();
                    return;
                    }
                }
            }
        }
        if(selected!=null)
        {
            ImGui.TextUnformatted("Selected · "+(selected.Folder.Length==0 ? "Uncategorized" : selected.Folder)+" / "+selected.Name);
            var hidden=favoritesOnly && !selected.Favorite ||
                (search.Length==0 ? collapsed.Contains(selected.Folder) :
                    !selected.Name.Contains(search,StringComparison.OrdinalIgnoreCase) &&
                    !selected.Folder.Contains(search,StringComparison.OrdinalIgnoreCase) &&
                    !selected.Notes.Contains(search,StringComparison.OrdinalIgnoreCase));
            if(hidden)
            {
                Disarm();
                if(ImGui.SmallButton("Reveal selection")) { search=""; favoritesOnly=false; collapsed.Remove(selected.Folder); }
                ImGui.SameLine();
                if(ImGui.SmallButton("Deselect")) { selection=null; name=folder=notes=""; }
                return;
            }
        }
        if (action is { } kind && confirmed != null && confirmed==selected)
        {
            ImGui.TextWrapped(kind==ActionKind.RemoveFolder ?
                $"Remove {confirmed.Folder} and its subfolders? Move {state.Looks.Count(x=>AppearanceLibrary.WithinFolder(x,confirmed.Folder))} looks to Uncategorized. Matching names will be numbered." :
                kind==ActionKind.Delete ? "Remove this saved appearance from the library?" :
                "Replace this saved appearance with your current look? Placed actors will keep their appearance.");
            ImGui.TextUnformatted(confirmed.Name);
            if (ImGui.Button("Confirm"))
            {
                if(kind==ActionKind.Update) { name=confirmed.Name; folder=confirmed.Folder; notes=confirmed.Notes; }
                Start(kind);
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) Disarm();
            return;
        }
        ImGui.InputText("Name",ref name,256);
        ImGui.InputTextWithHint("Folder","Uncategorized",ref folder,512);
        if (ImGui.CollapsingHeader("Description")) ImGui.InputText("Notes",ref notes,1024);
        if (selected == null)
        {
            if (AppearanceLibrary.NameTaken(state.Looks,name,folder))
            {
                ImGui.TextWrapped("That name is already used in this folder.");
                if (ImGui.Button("Use available name")) name=AppearanceLibrary.CopyName(state.Looks,name,folder);
                else if(ImGui.Button("Update existing..."))
                {
                    var original=state.Looks.Single(x=>x.Name.Equals(name.Trim(),StringComparison.OrdinalIgnoreCase) &&
                        x.Folder.Equals(folder,StringComparison.OrdinalIgnoreCase));
                    selection=original.Id; confirmed=original; action=ActionKind.Update;
                }
                return;
            }
            if (ImGui.Button("Save My Appearance")) Start(ActionKind.Save);
            ImGui.TextDisabled("Stored only on this PC.");
            return;
        }
        ImGui.TextDisabled($"{selected.Files} files · {selected.Bytes/1048576d:F1} MiB");
        if (ImGui.Button("Update Appearance")) { confirmed=selected; action=ActionKind.Update; }
        ImGui.SameLine();
        if (ImGui.Button("Edit details")) Start(ActionKind.Rename);
        ImGui.SameLine();
        if (ImGui.Button(selected.Favorite?"Unfavorite":"Favorite")) Start(ActionKind.Favorite);
        if (ImGui.Button("Save as copy"))
        {
            if (AppearanceLibrary.NameTaken(state.Looks,name,folder))
                name=AppearanceLibrary.CopyName(state.Looks,name,folder);
            Start(ActionKind.Duplicate);
        }
        ImGui.SameLine();
        if (ImGui.Button("Delete")) { confirmed=selected; action=ActionKind.Delete; }
        ImGui.SameLine();
        if(selected.Folder.Length>0)
        {
            if(ImGui.Button("Remove folder...")) { confirmed=selected; action=ActionKind.RemoveFolder; }
            ImGui.SameLine();
        }
        if (ImGui.Button("New look")) { selection=null; name=notes=""; Disarm(); }
    }
}
