using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft;

internal sealed partial class HumanCatalogueRun
{
    internal enum LibraryAction { Read, Save, Update, Rename, Duplicate, Delete, Favorite, MoveFolder, RemoveFolder }
    internal sealed record LibraryView(StorageSession? Source, LibraryLook[] Looks, string? Message, bool Working, Guid? Focus=null);
    internal readonly System.Collections.Concurrent.ConcurrentQueue<(string Root,string From,string? To)> FolderChanges = new();
    private volatile LibraryView view = new(null,[],null,false);
    internal LibraryView LibraryStatus => view.Source == sessions.Current ? view : new(null,[],null,false);

    // Only the framework thread may capture. Pin the player inputs before
    // queuing disk work, and re-read them on the framework thread before commit.
    internal string? StartLibrary(LibraryAction action,LibraryLook? selected=null,
        string name="",string folder="",string notes="")
    {
        if (shutDown || sessions.Current is not { } session) return StorageUnavailable;
        if (CurrentRefusal() is { } refusal) return refusal;
        lock(gate)
        {
            if (waiting.Count!=0 || pending != null || running is { IsCompleted:false } || shared?.CommandRunning == true)
                return "An appearance operation is already in progress.";
            if (action != LibraryAction.Read && view.Source != session)
                return "Storage changed. Refresh the library.";
            if (action is not (LibraryAction.Read or LibraryAction.Save) &&
                (selected == null || !view.Looks.Contains(selected))) return "Select a saved look again.";
            if (action is LibraryAction.Save or LibraryAction.Update or LibraryAction.Duplicate or LibraryAction.Rename &&
                AppearanceLibrary.NameTaken(view.Looks,name,folder,action is LibraryAction.Update or LibraryAction.Rename ? selected?.Id : null))
                return "That name is already used in this folder. Choose another name or select the original to update it.";
            var operation = operations.TryEnter();
            if (operation == null) return "Wait for the storage operation to finish.";
            var use = session.TryUse();
            if (use == null) { operation.Dispose(); return StorageUnavailable; }
            bool queued = false;
            try
            {
#if RSC_DEVELOPMENT
                if (admission?.TryEnter(LocalLookWork.Catalogue) is { } denied) return denied;
#endif
                HumanCatalogueReadResult? frozen = null;
                if (action is LibraryAction.Save or LibraryAction.Update)
                {
                    frozen = ReadOnFramework(HumanCatalogueProfileMode.Current);
                    if (frozen.Read == null) return frozen.Refusal ?? "Unable to capture this look.";
                }
#if RSC_DEVELOPMENT
                if (admission!=null && !admission.IsHeldBy(LocalLookWork.Catalogue)) return "Local capture is busy.";
#endif
                var initial = LibraryStatus.Looks;
                view = new(session,initial,null,true);
                var token = stopping.Token;
                running = Task.Run(async () =>
                {
                    using (operation)
                    using (use)
                    {
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            var library = session.Library();
                            LibraryLook? changed=null;
                            if (action is LibraryAction.Save or LibraryAction.Update)
                            {
                                bool first = true;
                                changed=await library.SaveAsync(name,folder,notes,ct =>
                                {
                                    if (!first) return ReadAsync(HumanCatalogueProfileMode.Current,ct);
                                    first = false;
                                    return Task.FromResult(frozen!);
                                },token,action == LibraryAction.Update ? selected : null).ConfigureAwait(false);
                            }
                            else if (action is LibraryAction.MoveFolder or LibraryAction.RemoveFolder)
                            {
                                var destination=action==LibraryAction.RemoveFolder ? null : name;
                                changed=await library.ChangeFolderAsync(selected!,initial,folder,destination,token).ConfigureAwait(false);
                                FolderChanges.Enqueue((session.CatalogueRoot,folder,destination));
                            }
                            else if (action == LibraryAction.Delete)
                                await library.RemoveConfirmedAsync(selected!,token).ConfigureAwait(false);
                            else if (action == LibraryAction.Favorite)
                                await library.EditAsync(selected!,selected!.Name,selected.Folder,selected.Notes,!selected.Favorite,token).ConfigureAwait(false);
                            else if (action is LibraryAction.Rename or LibraryAction.Duplicate)
                                changed=await library.EditAsync(selected!,name,folder,notes,selected!.Favorite,token,action == LibraryAction.Duplicate).ConfigureAwait(false);
                            if (action != LibraryAction.Read) session.Changes.Bump();
                            view = new(session,library.Looks.ToArray(),library.RetainedFiles ? "Library updated. Some previous files were kept because storage was busy or unavailable." : action == LibraryAction.Read ? null : "Library updated on this PC.",false,changed?.Id);
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            view = new(session,initial,e switch
                            {
                                OperationCanceledException => "Cancelled.",
                                InvalidDataException => "Check the name, folder and captured assets. The look could not be verified.",
                                InvalidOperationException => "The selection or storage is unavailable or in use.",
                                _ => "Unable to verify the library. Check storage before continuing."
                            },false);
                        }
                    }
                });
                queued = true;
                return null;
            }
            finally
            {
                if (!queued) { use.Dispose(); operation.Dispose(); }
            }
        }
    }
}
