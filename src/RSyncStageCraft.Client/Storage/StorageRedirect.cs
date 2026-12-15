namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// <c>storage-redirect.json</c>, the owner's
/// "Use this data root" for the next load. <see cref="Root"/> null is the
/// settings folder's older default. Older builds do not read this file, so a
/// rollback never turns a redirect into a move.
/// </summary>
public sealed record StorageRedirectChoice(string Format, string? Root)
{
    public const string CurrentFormat = "rsc-storage-redirect-1";
}

/// <summary>
/// <c>storage-history-catalogues.json</c>, the storage history kept per
/// catalogue id, so a migration after a redirect finds its own entry.
/// <c>storage-history.json</c> keeps its format and always describes the
/// active catalogue.
/// </summary>
public sealed record StorageHistoryCatalogues(string Format, IReadOnlyList<StorageHistory> Histories)
{
    public const string CurrentFormat = "rsc-storage-history-catalogues-1";
}

/// <summary>
/// "Use this data
/// root" points saved looks and downloads at another root and copies
/// nothing. The choice is recorded at once; it commits at the next load,
/// only under the exclusive in-use lock, after the same checks run again and
/// the root is claimed (design section 2.3). The commit increases the
/// generation. Nothing is copied, marked or deleted at either root.
/// </summary>
public static class StorageRedirect
{
    /// <summary>A redirect and a migration are never pending together.</summary>
    public const string BothPending =
        "A data root change and a copy of saved looks are both pending; neither was started. Withdraw one in Settings, Storage.";

    /// <summary>The pending redirect, if it can be read and is valid.</summary>
    public static StorageReadStatus Read(StorageLayout layout, out StorageRedirectChoice? choice)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var status = StorageFiles.Read(layout.RedirectPath, out choice);
        if (status == StorageReadStatus.Read && (choice!.Format != StorageRedirectChoice.CurrentFormat ||
            choice.Root is not null && StorageDestination.Normalize(choice.Root, out _) is null))
        {
            choice = null;
            return StorageReadStatus.Unreadable;
        }
        return status;
    }

    /// <summary>Read only: a readable pending redirect that differs from the active location (an unreadable location record counts as differing).</summary>
    public static bool Differs(StorageLayout layout)
    {
        if (Read(layout, out var choice) != StorageReadStatus.Read)
            return false;
        return StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit) != StorageReadStatus.Read ||
            !StorageLayout.SameRoot(choice!.Root, commit!.Root);
    }

    /// <summary>
    /// "Use this data root": records a redirect to <paramref name="root"/>
    /// (null: the settings folder's older default) for the next load. Null
    /// when recorded, otherwise why not. The checks run again when it takes effect.
    /// </summary>
    public static string? Choose(StorageLayout layout, string? installId, string? root, string? activeRoot, IReadOnlyList<string> forbidden,
        Func<string?> modFolder, Func<string, bool> isLocalFixed)
    {
        ArgumentNullException.ThrowIfNull(layout);
        string? full = null;
        if (root is not null)
        {
            full = StorageDestination.Normalize(root, out var refusal);
            if (full is null)
                return refusal;
        }
        if (StorageLayout.SameRoot(full, activeRoot))
            return "Saved looks and downloads already use that data root.";
        if (StoragePending.Read(layout, out _) != StorageReadStatus.Absent)
            return "A copy of saved looks is pending; cancel it first.";
        if (File.Exists(layout.JournalPath) || Directory.Exists(layout.JournalPath))
            return "A copy of saved looks is still finishing; reload the plugin first.";
        if (StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit) != StorageReadStatus.Read)
            return "The storage location record could not be read.";
        var reason = Refusal(layout, installId, full, commit!, forbidden, modFolder, isLocalFixed, atCommit: false, out _);
        if (reason is not null)
            return char.ToUpperInvariant(reason[0]) + reason[1..] + ".";
        try
        {
            StorageFiles.Write(layout.RedirectPath, new StorageRedirectChoice(StorageRedirectChoice.CurrentFormat, full));
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"The choice could not be saved ({exception.GetType().Name}).";
        }
    }

    /// <summary>Withdraws a pending redirect; true when none remains.</summary>
    public static bool Withdraw(StorageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        StorageFiles.TryDeleteFile(layout.RedirectPath);
        return !File.Exists(layout.RedirectPath) && !Directory.Exists(layout.RedirectPath);
    }

    /// <summary>
    /// At a load, before the active location is opened: a pending redirect
    /// that differs from the active location commits when
    /// <paramref name="canCommit"/> (the exclusive in-use lock is held and
    /// nothing was postponed). Every check runs again here, then the root is
    /// claimed, then its <c>saved-looks</c> is created if absent, then the
    /// location record moves to it at the next generation. A refusal keeps the
    /// active location and the choice. Returns null; a non-null value would
    /// make the load unavailable, and is reserved for a record that changed
    /// while the redirect was committing.
    /// </summary>
    public static string? Commit(StorageStartupContext context, StorageRootContext roots, string installId, bool canCommit, List<string> notes,
        List<string> folders, ref StorageCommitRecord? commit)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(notes);
        var layout = context.Layout;
        switch (Read(layout, out var choice))
        {
            case StorageReadStatus.Absent:
                return null;
            case StorageReadStatus.Unreadable:
                notes.Add("The pending data root change could not be read; it was ignored. Choose again in Settings, Storage.");
                return null;
        }
        var active = commit!;
        if (StorageLayout.SameRoot(choice!.Root, active.Root))
        {
            StorageFiles.TryDeleteFile(layout.RedirectPath);
            return null;
        }
        if (StoragePending.Read(layout, out _) != StorageReadStatus.Absent || File.Exists(layout.JournalPath) || Directory.Exists(layout.JournalPath))
        {
            notes.Add(BothPending);
            return null;
        }
        if (!canCommit)
        {
            notes.Add("The data root change was postponed: saved looks or downloads are in use by another load or game process. The choice stays pending.");
            return null;
        }
        var reason = Refusal(layout, installId, choice.Root, active, context.Forbidden, context.ModFolder, context.IsLocalFixed, atCommit: true, out var existingId);
        if (reason is null && choice.Root is { } claimRoot)
            reason = StorageRootAccess.Claim(layout, roots, installId, claimRoot, takeOver: false, "claimed by a data root change", notes);
        if (reason is not null)
        {
            if (choice.Root is not null)
                folders.Add(choice.Root);
            notes.Add($"The data root change was not made: {reason}. The choice stays pending; withdraw it in Settings, Storage.");
            return null;
        }
        try
        {
            var catalogue = layout.Catalogue(choice.Root);
            var id = existingId;
            if (id is null)
            {
                // Nothing there yet: an empty saved-looks folder with a new catalogue id (the download cache is made by the cache itself).
                Directory.CreateDirectory(catalogue);
                if (!StorageFiles.IsPlainFolder(catalogue) || layout.LinkInPath(catalogue))
                {
                    notes.Add("The data root change was not made: its saved-looks folder is a link. The choice stays pending.");
                    return null;
                }
                id = StorageFiles.NewId();
                StorageFiles.WriteText(Path.Combine(catalogue, StorageLayout.CatalogueIdFile), id);
            }
            var next = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, active.Generation + 1, choice.Root, id);
            // The history of the catalogue being left is kept by catalogue; the active history then describes the new catalogue.
            CarryHistory(layout, active, next);
            StorageFiles.Write(layout.CommitPath, next);
            StorageFiles.TryDeleteFile(layout.RedirectPath);
            StorageKnownLocations.Touch(layout, active.CatalogueId, active.Root, roots.UtcNow());
            commit = next;
            notes.Add(existingId is null
                ? "Saved looks and downloads now use the chosen data root (it started empty). Nothing was copied; the previous data root keeps its contents."
                : "Saved looks and downloads now use the chosen data root and the saved looks already there. Nothing was copied; the previous data root keeps its contents.");
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            notes.Add($"The data root change was not made ({exception.GetType().Name}). The choice stays pending.");
            return null;
        }
    }

    /// <summary>
    /// The refusals of design section 5.1, for a choice and again at the
    /// commit. <paramref name="existingId"/> is the catalogue id of a
    /// <c>saved-looks</c> folder already at the target, if it is used as it is.
    /// </summary>
    internal static string? Refusal(StorageLayout layout, string? installId, string? root, StorageCommitRecord active, IReadOnlyList<string> forbidden,
        Func<string?> modFolder, Func<string, bool> isLocalFixed, bool atCommit, out string? existingId)
    {
        existingId = null;
        try
        {
            if (root is not null)
            {
                if (!isLocalFixed(root))
                    return "that folder is not on a local fixed drive";
                if (StorageFiles.LinkInPath(root))
                    return "part of that path is a link, a junction or a file";
                if (StorageDestination.WithModFolder(forbidden, modFolder, out var modRefusal) is not { } guarded)
                    return modRefusal!.TrimEnd('.');
                foreach (var other in guarded.Append(layout.ConfigDirectory))
                {
                    string otherFull;
                    try
                    {
                        otherFull = StorageLayout.Normalize(other);
                    }
                    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        continue;
                    }
                    if (StorageDestination.Overlaps(root, otherFull))
                        return "that folder overlaps the plugin's settings, the game, Dalamud or Penumbra's mod folder";
                }
                if (active.Root is not null && !StorageLayout.SameRoot(root, active.Root) && StorageDestination.Overlaps(root, StorageLayout.Normalize(active.Root)))
                    return "that folder lies inside the current data root, or holds it";
                if (installId is not null && Directory.Exists(root))
                {
                    // Design section 2.1: another installation's root, or a non-empty unknown root without an owner, needs the take-over instead.
                    switch (StorageRootAccess.ReadOwner(root, out var owner))
                    {
                        case StorageReadStatus.Read when owner != installId:
                            return StorageRootAccess.OwnedByAnother + "; use Take over this data root instead";
                        case StorageReadStatus.Absent when !StorageKnownLocations.Known(layout, root) && !StorageRootAccess.IsEmpty(root, installId):
                            return StorageRootAccess.NotKnown + "; use Take over this data root instead";
                        case StorageReadStatus.Unreadable:
                            return "that data root's owner file could not be read";
                    }
                }
                // Staging, parking and abandoned folders of a storage move at that root.
                if (Directory.Exists(root) && new DirectoryInfo(root).EnumerateFileSystemInfos().Any(entry =>
                        entry.Name.StartsWith(".rsc-move-", StringComparison.Ordinal) || entry.Name.StartsWith(".rsc-abandoned-", StringComparison.Ordinal) ||
                        entry.Name.Contains(".previous-", StringComparison.Ordinal)))
                    return "that data root holds an unfinished or set-aside copy from a storage move";
                if (File.Exists(layout.Cache(root)) || Directory.Exists(layout.Cache(root)) && !StorageFiles.IsPlainFolder(layout.Cache(root)))
                    return "that data root's download-cache is a file or a link";
            }
            else if (layout.LinkInPath(layout.ConfigDirectory))
            {
                return "the plugin's settings folder is a link";
            }
            var catalogue = layout.Catalogue(root);
            if (File.Exists(catalogue))
                return "that data root's saved-looks is a file";
            if (Directory.Exists(catalogue))
            {
                if (!StorageFiles.IsPlainFolder(catalogue) || layout.LinkInPath(catalogue))
                    return "that data root's saved-looks folder is a link";
                if (File.Exists(Path.Combine(catalogue, StorageLayout.TombstoneFile)))
                    return "those saved looks are marked as moved away";
                if (Directory.EnumerateFiles(catalogue, StorageLayout.MoveMarkerPrefix + "*").Any() ||
                    Directory.EnumerateFiles(catalogue, StorageLayout.ParkMarkerPrefix + "*").Any())
                    return "those saved looks carry a storage move's or a parking marker";
                switch (StorageFiles.ReadCatalogueId(catalogue, out var id))
                {
                    case StorageReadStatus.Read:
                        if (id == active.CatalogueId)
                            return "those saved looks are a copy of the ones in use (the same catalogue id); using both would give one catalogue two places";
                        if (StorageKnownLocations.Read(layout).Any(entry => entry.CatalogueId == id && !StorageLayout.SameRoot(entry.Root, root)))
                            return "those saved looks are a copy of another known location's (the same catalogue id)";
                        if (Unmarked(layout, catalogue))
                            return "the storage history lists those saved looks as an old copy that could not be marked";
                        existingId = id;
                        break;
                    case StorageReadStatus.Absent:
                        if (Directory.EnumerateFileSystemEntries(catalogue).Any())
                            return "that data root's saved-looks folder holds files but no catalogue id";
                        break;
                    default:
                        return "those saved looks' catalogue id could not be read";
                }
            }
            else if (root is null && File.Exists(Path.Combine(layout.ConfigDirectory, StorageLayout.DefaultCatalogueFolder)))
            {
                return "the older default saved looks location is a file";
            }
            if (atCommit && (File.Exists(layout.JournalPath) || Directory.Exists(layout.JournalPath)))
                return "a storage move journal exists";
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return $"that folder could not be checked ({exception.GetType().Name})";
        }
    }

    /// <summary>True when either history names this folder as an old copy the original move could not mark.</summary>
    private static bool Unmarked(StorageLayout layout, string catalogue)
    {
        var histories = new List<StorageHistory>();
        if (StorageFiles.Read(layout.HistoryPath, out StorageHistory? active) == StorageReadStatus.Read && active!.Unmarked is not null)
            histories.Add(active);
        histories.AddRange(Histories(layout));
        return histories.Any(history => history.Unmarked.Any(unmarked => string.Equals(StorageLayout.Normalize(unmarked), StorageLayout.Normalize(catalogue),
            StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The per-catalogue histories; empty when absent or unreadable.</summary>
    internal static IReadOnlyList<StorageHistory> Histories(StorageLayout layout)
    {
        if (StorageFiles.Read(layout.HistoryCataloguesPath, out StorageHistoryCatalogues? all) != StorageReadStatus.Read ||
            all!.Format != StorageHistoryCatalogues.CurrentFormat || all.Histories is null ||
            all.Histories.Any(history => history is null || history.Format != StorageHistory.CurrentFormat || !StorageFiles.IsId(history.CatalogueId) ||
                history.Unmarked is null))
            return [];
        return all.Histories;
    }

    /// <summary>Records <paramref name="history"/> as its catalogue's entry in the per-catalogue file.</summary>
    internal static void Keep(StorageLayout layout, StorageHistory history)
    {
        var all = Histories(layout).Where(listed => listed.CatalogueId != history.CatalogueId).Append(history).ToList();
        StorageFiles.Write(layout.HistoryCataloguesPath, new StorageHistoryCatalogues(StorageHistoryCatalogues.CurrentFormat, all));
    }

    /// <summary>
    /// Before a redirect commits: the history of the catalogue being left is
    /// kept by catalogue, and <c>storage-history.json</c> (when present) is
    /// rewritten for the new catalogue, from its kept entry or as an empty
    /// history. It is never deleted: its presence stops a load from adopting
    /// the default when the location record is missing.
    /// </summary>
    private static void CarryHistory(StorageLayout layout, StorageCommitRecord leaving, StorageCommitRecord next)
    {
        switch (StorageFiles.Read(layout.HistoryPath, out StorageHistory? current))
        {
            case StorageReadStatus.Absent:
                return;
            case StorageReadStatus.Read when current!.Format == StorageHistory.CurrentFormat && current.Unmarked is not null:
                if (current.CatalogueId == leaving.CatalogueId)
                    Keep(layout, current);
                break;
            default:
                throw new IOException("The storage history could not be read.");
        }
        var kept = Histories(layout).FirstOrDefault(history => history.CatalogueId == next.CatalogueId);
        StorageFiles.Write(layout.HistoryPath, kept ?? new StorageHistory(StorageHistory.CurrentFormat, next.CatalogueId, next.Generation, []));
    }
}
