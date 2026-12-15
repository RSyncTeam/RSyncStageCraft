namespace RSyncStageCraft.Core.Storage;

/// <summary>What a switch's preparation (steps 1 and 2 at the target) produced.</summary>
/// <param name="Root">The target root, normalized.</param>
/// <param name="CatalogueId">The catalogue id at the target (found, written new, or written fresh for a separate copy).</param>
/// <param name="Mode">The root's mode in force (recorded before anything was created there).</param>
/// <param name="Hold">The target's shared root hold; the caller owns it.</param>
/// <param name="Owned">This installation owns the target.</param>
/// <param name="FreshId">
/// A separate copy: <paramref name="CatalogueId"/> is new and not
/// written yet. <see cref="StorageLiveSwitch.Commit"/> writes it under the
/// record lock, just before the records, so a switch refused before its commit
/// leaves the copy's files as they were.
/// </param>
public sealed record StorageSwitchTarget(string Root, string CatalogueId, StorageRootMode Mode, StorageLockHold Hold, bool Owned, bool FreshId = false);

/// <summary>
/// The record steps of
/// choosing a data root in the running load. They replace the next-reload
/// redirect (<see cref="StorageRedirect.Commit"/> is no longer applied). The
/// plugin's switch runs these off the framework thread, around its own
/// latch, drain and session steps.
/// <list type="number">
/// <item><see cref="Validate"/>: the redirect's checks, read-only.</item>
/// <item><see cref="Prepare"/>: the claim (skipped for a root this
/// installation already owns, whose shared hold alone is opened), the root's
/// mode recorded before anything is created there, then RSC's empty layout and
/// a catalogue id where absent. Nothing that exists is changed, except a
/// separate copy's catalogue id.</item>
/// <item><see cref="Commit"/>: under the record lock, the commit is read
/// again and must still be the old session's; then <c>storage-locations.json</c>,
/// the histories, and last the location record, which decides.</item>
/// </list>
/// </summary>
public static class StorageLiveSwitch
{
    /// <summary>The refusal text for a hand copy of a known catalogue, which "Use as a separate copy" overrides.</summary>
    public const string HandCopy = "those saved looks are a copy of";

    /// <summary>
    /// Step 1's checks, read-only. With
    /// <paramref name="separateCopy"/>, a hand copy of a known catalogue (the
    /// same catalogue id) is accepted; it then gets a fresh catalogue id at
    /// <see cref="Prepare"/>. Null when the root may be used.
    /// </summary>
    public static string? Validate(StorageLayout layout, string installId, string root, StorageCommitRecord active, IReadOnlyList<string> forbidden,
        string? modFolder, Func<string, bool> isLocalFixed, bool separateCopy, out bool isHandCopy)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(active);
        isHandCopy = false;
        if (StorageDestination.Normalize(root, out var refusal) is not { } full)
            return refusal;
        if (StorageLayout.SameRoot(full, active.Root))
            return "Saved looks and downloads already use that data root.";
        if (StoragePending.Read(layout, out _) != StorageReadStatus.Absent)
            return "A copy of saved looks is pending; cancel it first.";
        if (File.Exists(layout.JournalPath) || Directory.Exists(layout.JournalPath))
            return "A copy of saved looks is still finishing; reload the plugin first.";
        // Penumbra's mod folder was read once, on the framework thread, by the caller: every check reuses that value.
        var reason = StorageRedirect.Refusal(layout, installId, full, active, forbidden, () => modFolder, isLocalFixed, atCommit: true, out _);
        if (reason is not null && reason.StartsWith(HandCopy, StringComparison.Ordinal))
        {
            isHandCopy = true;
            if (separateCopy)
                reason = null;
        }
        return reason is null ? null : char.ToUpperInvariant(reason[0]) + reason[1..] + ".";
    }

    /// <summary>
    /// Steps 1 and 2 at the target. The caller holds no
    /// lock on the target. <paramref name="mode"/> is the mode the scan found
    /// (hands-off when the root held owner content); a mode already recorded is
    /// kept. On a refusal everything taken is released and null is returned
    /// with the reason; the target's existing files are unchanged.
    /// </summary>
    public static StorageSwitchTarget? Prepare(StorageLayout layout, StorageRootContext roots, string installId, string root, StorageRootMode mode,
        bool separateCopy, List<string> notes, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(notes);
        refusal = null;
        string full;
        try
        {
            full = StorageLayout.Normalize(root);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            refusal = "that folder path is not valid";
            return null;
        }
        // The mode first, before anything is created there (a refused switch leaves only this record, which is harmless).
        var inForce = StorageRootModes.RecordIfAbsent(layout, full, mode, roots.UtcNow());
        if (inForce is not { } recorded)
        {
            refusal = "the data root's mode could not be recorded in the settings folder";
            return null;
        }
        // Step 1: a root this installation already owns is not claimed again (its exclusive lock would refuse a root this
        // process still holds, as in A to B to A while A drains); only its shared hold is opened.
        var owned = Directory.Exists(full) && StorageRootAccess.ReadOwner(full, out var owner) == StorageReadStatus.Read && owner == installId;
        if (!owned && (refusal = StorageRootAccess.Claim(layout, roots, installId, full, takeOver: false, "claimed by a live data root change", notes)) is not null)
            return null;
        var hold = StorageRootAccess.OpenOwnedShared(roots, full, installId);
        if (hold is null)
        {
            refusal = StorageRootAccess.StorageBusy;
            return null;
        }
        try
        {
            var catalogue = layout.Catalogue(full);
            Directory.CreateDirectory(catalogue);
            if (!StorageFiles.IsPlainFolder(catalogue) || layout.LinkInPath(catalogue))
            {
                hold.Dispose();
                refusal = "its saved-looks folder is a link";
                return null;
            }
            string id;
            switch (StorageFiles.ReadCatalogueId(catalogue, out var found))
            {
                case StorageReadStatus.Read when !separateCopy:
                    id = found!;
                    break;
                case StorageReadStatus.Read:
                    // D-J, confirmed: the one file RSC writes in a hand copy, written only at the commit (FreshId).
                    return new StorageSwitchTarget(full, StorageFiles.NewId(), recorded, hold, Owned: true, FreshId: true);
                case StorageReadStatus.Absent:
                    id = StorageFiles.NewId();
                    StorageFiles.WriteText(Path.Combine(catalogue, StorageLayout.CatalogueIdFile), id);
                    break;
                default:
                    hold.Dispose();
                    refusal = "those saved looks' catalogue id could not be read";
                    return null;
            }
            return new StorageSwitchTarget(full, id, recorded, hold, Owned: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            hold.Dispose();
            refusal = $"the data root could not be prepared ({exception.GetType().Name})";
            return null;
        }
    }

    /// <summary>True when two commits name the same location: catalogue id, generation, and the root compared as a path.</summary>
    public static bool SameCommit(StorageCommitRecord? left, StorageCommitRecord? right) =>
        left is not null && right is not null && left.CatalogueId == right.CatalogueId && left.Generation == right.Generation &&
        StorageLayout.SameRoot(left.Root, right.Root);

    /// <summary>
    /// Step 5's writes, under the record lock the caller
    /// holds. The commit is read again and must still be <paramref name="active"/>
    /// (root, catalogue id and generation). Then, each in one step:
    /// <c>storage-locations.json</c> with both roots touched; the histories
    /// (the leaving catalogue's kept by catalogue, then <c>storage-history.json</c>
    /// describing the new one); and last the location record at the next
    /// generation, which decides. A pending "Clear old downloads" for the new
    /// root is withdrawn. With <paramref name="writeFreshId"/> (a separate copy)
    /// the copy's fresh catalogue id is written first, after the re-read.
    /// Returns the new commit, or null with the reason (no write was made when
    /// the re-read differed).
    /// </summary>
    public static StorageCommitRecord? Commit(StorageLayout layout, StorageCommitRecord active, string root, string catalogueId, DateTime utcNow,
        List<string> notes, out string? refusal, bool writeFreshId = false)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(active);
        ArgumentNullException.ThrowIfNull(notes);
        refusal = null;
        if (StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? now) != StorageReadStatus.Read || !SameCommit(now, active))
        {
            refusal = "the storage location changed meanwhile";
            return null;
        }
        var next = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, active.Generation + 1, root, catalogueId);
        if (writeFreshId)
        {
            // D-J, a separate copy: its fresh catalogue id, the one file RSC writes in a hand copy, written first; if it cannot be
            // written, no record is.
            try
            {
                StorageFiles.WriteText(Path.Combine(layout.Catalogue(root), StorageLayout.CatalogueIdFile), catalogueId);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                refusal = $"the separate copy's catalogue id could not be written ({exception.GetType().Name})";
                return null;
            }
            notes.Add("The saved looks there were given a new catalogue id, as a separate copy.");
        }
        try
        {
            // 5.1: the locations list, both roots touched.
            StorageKnownLocations.Touch(layout, active.CatalogueId, active.Root, utcNow);
            StorageKnownLocations.Touch(layout, catalogueId, root, utcNow);
            // 5.2: the histories.
            CarryHistory(layout, active, next);
            // 5.3: the location record. This write decides which root is in force.
            StorageFiles.Write(layout.CommitPath, next);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            refusal = $"the storage records could not be written ({exception.GetType().Name})";
            // Whichever record is on disk decides; the caller re-reads it.
            return StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? after) == StorageReadStatus.Read && SameCommit(after, next) ? next : null;
        }
        // A pending "Clear old downloads" for the new root would fire after a later switch away: withdrawn, with a note.
        try
        {
            if (StorageClearDownloads.Read(layout, out var clear) == StorageReadStatus.Read && StorageLayout.SameRoot(clear!.Root, root) &&
                StorageClearDownloads.Withdraw(layout))
                notes.Add("A pending \"Clear old downloads\" for the new data root was withdrawn.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        return next;
    }

    /// <summary>
    /// The load-time history rule: when
    /// <c>storage-history.json</c> describes a catalogue other than the
    /// committed one (a crash between writes 5.2 and 5.3), it is rewritten
    /// from <c>storage-history-catalogues.json</c>, or as an empty history.
    /// True when it was rewritten.
    /// </summary>
    public static bool HistoryAtLoad(StorageLayout layout, StorageCommitRecord committed)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(committed);
        if (StorageFiles.Read(layout.HistoryPath, out StorageHistory? current) != StorageReadStatus.Read ||
            current!.Format != StorageHistory.CurrentFormat || current.CatalogueId == committed.CatalogueId)
            return false;
        // The described catalogue's own history is kept by catalogue first.
        if (current.Unmarked is not null && !StorageRedirect.Histories(layout).Any(history => history.CatalogueId == current.CatalogueId))
            StorageRedirect.Keep(layout, current);
        var kept = StorageRedirect.Histories(layout).FirstOrDefault(history => history.CatalogueId == committed.CatalogueId);
        StorageFiles.Write(layout.HistoryPath, kept ?? new StorageHistory(StorageHistory.CurrentFormat, committed.CatalogueId, committed.Generation, []));
        return true;
    }

    /// <summary>
    /// A <c>storage-redirect.json</c> left by a test or development build: it
    /// is never applied. Its root, for Settings to show
    /// with "Use this data root" and "Dismiss"; null when none or unreadable.
    /// </summary>
    public static bool LeftoverRedirect(StorageLayout layout, out string? root)
    {
        root = null;
        var status = StorageRedirect.Read(layout, out var choice);
        if (status == StorageReadStatus.Read)
            root = choice!.Root;
        return status != StorageReadStatus.Absent;
    }

    /// <summary>"Dismiss": removes the leftover redirect record (RSC's own configuration, not content).</summary>
    public static bool DismissRedirect(StorageLayout layout) => StorageRedirect.Withdraw(layout);

    private static void CarryHistory(StorageLayout layout, StorageCommitRecord leaving, StorageCommitRecord next)
    {
        switch (StorageFiles.Read(layout.HistoryPath, out StorageHistory? current))
        {
            case StorageReadStatus.Absent:
                return;
            case StorageReadStatus.Read when current!.Format == StorageHistory.CurrentFormat && current.Unmarked is not null:
                if (current.CatalogueId == leaving.CatalogueId)
                    StorageRedirect.Keep(layout, current);
                break;
            default:
                throw new IOException("The storage history could not be read.");
        }
        var kept = StorageRedirect.Histories(layout).FirstOrDefault(history => history.CatalogueId == next.CatalogueId);
        StorageFiles.Write(layout.HistoryPath, kept ?? new StorageHistory(StorageHistory.CurrentFormat, next.CatalogueId, next.Generation, []));
    }
}
