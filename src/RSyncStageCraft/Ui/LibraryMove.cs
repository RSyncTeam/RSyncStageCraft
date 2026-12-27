using RSyncStageCraft.Core.Actors.Humans;
using static RSyncStageCraft.Ui.AppearanceTools;

namespace RSyncStageCraft.Ui;

// Dropping on a look always targets its containing folder. Never replace the row under the cursor.
internal readonly record struct LibraryMove(string Source, LibraryLook? Look)
{
    internal string Label => Look?.Name ?? Leaf(Source);
    internal string Destination(string parent) => Look==null ? Join(parent,Leaf(Source)) : parent;

    internal string? Refusal(string parent,string[] folders,LibraryLook[] looks)
    {
        if (parent.Length!=0 && !folders.Contains(parent,Names)) return "Destination unavailable.";
        if (Look is { } item)
        {
            if (item.Folder!=Source || !looks.Contains(item)) return "Refresh and choose the look again.";
            if (Names.Equals(Source,parent)) return "Already in this folder.";
            if (AppearanceForm.Check(item.Name,parent,item.Notes)!=null) return "Invalid destination.";
            return AppearanceLibrary.NameTaken(looks,item.Name,parent,item.Id)
                ? "That folder already has a look with this name." : null;
        }
        if (Source.Length==0 || !folders.Contains(Source,Names)) return "Choose a saved folder.";
        if (Names.Equals(Parent(Source),parent)) return "Already in this folder.";
        if (Inside(parent,Source)) return "Cannot move a folder into itself.";
        return CheckMove(Source,Destination(parent),folders);
    }
}
