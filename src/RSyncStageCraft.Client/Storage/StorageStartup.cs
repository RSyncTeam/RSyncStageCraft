using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Core.Storage;

public enum StorageStartupKind
{
    /// <summary>Use <see cref="StorageStartup.CatalogueRoot"/> and <see cref="StorageStartup.CacheRoot"/>.</summary>
    Ready,

    /// <summary>A pending move passed its checks: start the worker. Appearances stay unavailable for this load.</summary>
    MoveStarting,

    /// <summary>Saved looks and downloads are unavailable for this load; nothing was opened, renamed or deleted.</summary>
    Unavailable,

    /// <summary>A compression pass was admitted (its lease taken, its attempt recorded): start its worker. Appearances stay unavailable for this load.</summary>
    CompressionStarting,
}

/// <summary>A move that passed every check, for <see cref="StorageMoveWorker.Begin"/>.</summary>
public sealed record StorageMovePlan(
    string MoveId,
    string Source,
    string? SourceRoot,
    string Destination,
    string? DestinationRoot,
    bool Park,
    long BaseGeneration,
    string CatalogueId,
    long LogicalBytes,
    int Files);

/// <summary>
/// The load's storage decision. <see cref="Notes"/> are for the log and
/// the UI and name no path; <see cref="Folders"/> are the folders involved,
/// for Settings, Storage only.
/// </summary>
public sealed record StorageStartup(
    StorageStartupKind Kind,
    string? ActiveRoot,
    string? CatalogueRoot,
    string? CacheRoot,
    StorageMovePlan? Plan,
    string? PendingRoot,
    bool HasPending,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> Folders)
{
    /// <summary>
    /// The in-use lock this load holds: shared for a Ready load (kept for
    /// the whole load), exclusive for a starting move or pass (handed to its
    /// worker). Null when the load is Unavailable (it holds nothing).
    /// </summary>
    public StorageLockHold? Hold { get; init; }

    /// <summary>The storage record lock, held only by a starting pass (handed to its worker with <see cref="Hold"/>).</summary>
    public StorageLockHold? RecordHold { get; init; }

    /// <summary>The admitted pass, for a <see cref="StorageStartupKind.CompressionStarting"/> load.</summary>
    public StorageCompressionPlan? Pass { get; init; }

    /// <summary>
    /// The shared <c>rsc-root.lock</c> hold of a
    /// Ready load that uses an explicit data root, kept for the whole load
    /// beside <see cref="Hold"/>. Null for the settings folder's older default
    /// and for every other kind of load.
    /// </summary>
    public StorageLockHold? RootHold { get; init; }

    /// <summary>
    /// True while this installation owns the active data root
    /// (<c>rsc-owner</c> names it), or the root is the settings folder's older
    /// default. Background storage work runs only then.
    /// </summary>
    public bool RootOwned { get; init; }

    /// <summary>This installation's id; null without root coordination or when it could not be read.</summary>
    public string? InstallId { get; init; }

    /// <summary>
    /// The location record a
    /// Ready load resolved, as its session's identity (root, catalogue id and
    /// generation). A starting load compares it with the record on disk after
    /// it took its slot.
    /// </summary>
    public StorageCommitRecord? Commit { get; init; }

    /// <summary>The data root this load could not use, with what Settings, Storage offers.</summary>
    public StorageRootIssue? RootIssue { get; init; }
}

/// <summary>The checks the load needs from outside the storage records.</summary>
public sealed record StorageStartupContext(
    StorageLayout Layout,
    HumanCatalogueProcess Process,
    IStorageMoveLease Lease,
    IReadOnlyList<string> Forbidden,
    Func<string?> ModFolder,
    string SharedHoldFolder,
    Func<bool> RetentionMarkerSet,
    Func<string, bool> IsLocalFixed,
    Func<string, long?> FreeBytes)
{
    /// <summary>
    /// How a retention journal of another game process may be cleared
    /// (only for a positively absent process id). The default never clears.
    /// </summary>
    public HumanCatalogueJournalCleanup JournalCleanup { get; init; } = HumanCatalogueJournalCleanup.Never;

    /// <summary>This installation's id, set by the resolver once it is in place (for the move's checks and its worker's claims).</summary>
    internal string? InstallId { get; init; }

    /// <summary>The storage locks (the plugin passes the lock files; the default grants every lock).</summary>
    public IStorageLocks Locks { get; init; } = UnlockedStorage.Instance;

    /// <summary>NTFS compression (the plugin passes the native class; null: no pass can be admitted).</summary>
    public IFileCompression? Compression { get; init; }

    /// <summary>
    /// Coordinates access to the root and sets the default for new installations.
    /// The plugin always supplies this value. A null value selects the legacy
    /// behavior used by tests without root coordination.
    /// </summary>
    public StorageRootContext? Roots { get; init; }

    /// <summary>The per-load slots, for "Clear old downloads" at a load (null: it is refused).</summary>
    public IStorageSlots? Slots { get; init; }

    /// <summary>Compression test seam: the pass record's writer (it reads back).</summary>
    internal Func<StorageLayout, StorageCompressionRecord, bool> PassWriter { get; init; } = StorageCompressionPass.TryWrite;
}

/// <summary>What <see cref="StorageStartupResolver.Inspect"/> found, read only.</summary>
/// <param name="FirstRecordPending">
/// The location record is absent, so this load would write the
/// catalogue id and the first record. That bootstrap runs only under the
/// exclusive lock, and is never postponed to a shared load.
/// </param>
/// <param name="IdentityPending">
/// The settings folder was copied or moved (or its inherited-roots list
/// must be rebuilt): a fresh install id is issued only under the exclusive
/// lock, or the load is unavailable.
/// </param>
/// <param name="RedirectPending">
/// <c>storage-history.json</c>
/// describes a catalogue other than the committed one (a crash between a
/// switch's writes 5.2 and 5.3); it is rewritten only under the exclusive lock.
/// A <c>storage-redirect.json</c> is never applied any more.
/// </param>
/// <param name="ClearPending">A "Clear old downloads" request is present; it runs only under the exclusive lock and the record lock.</param>
public sealed record StorageInspection(bool JournalPresent, bool MovePending, bool PassPending, bool FirstRecordPending = false,
    bool IdentityPending = false, bool RedirectPending = false, bool ClearPending = false)
{
    /// <summary>Exclusive is chosen from what is present, never from what would start.</summary>
    public bool NeedsExclusive => JournalPresent || MovePending || PassPending || FirstRecordPending || IdentityPending || RedirectPending || ClearPending;

    /// <summary>What present needs the exclusive lock or nothing (a move journal, a first record; a fresh install id).</summary>
    public bool ExclusiveOrNothing => JournalPresent || FirstRecordPending || IdentityPending;
}

/// <summary>
/// Decides, at each load and before the download cache, the store or the
/// human runner is built, where the appearance data is, recovering an
/// interrupted move first.
/// <list type="number">
/// <item>The worker lease of this game process is honoured before anything
/// else, even with no journal: while it is held, nothing is created,
/// recovered, renamed, deleted or opened.</item>
/// <item>A move journal is recovered by inspecting the folders the move owns
/// (<see cref="Recover"/>); a committed move is finished idempotently,
/// whether or not its marker is still there.</item>
/// <item>The commit record is read, or created for an existing or first
/// install (the catalogue id first, the record second).</item>
/// <item>The active catalogue must exist, be a plain folder, and carry the
/// record's catalogue id, with no tombstone and no move marker.</item>
/// <item>A pending choice that differs from the active location is checked;
/// if every check passes, the move starts.</item>
/// </list>
/// Anything ambiguous is unavailable, with nothing changed.
/// </summary>
public static class StorageStartupResolver
{
    /// <summary>A move must leave at least this much free space beyond the copy.</summary>
    public const long MinimumMarginBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Why a journal of another game process is kept. It names the
    /// disclosed limitation: a reused process id keeps refusing until no process has that id.
    /// </summary>
    public const string ForeignJournalNote =
        "its record is kept until no process has its process id; if Windows has given that id to another program, " +
        "this lasts until that program exits, and restarting the computer usually ends it";

    internal const string LeaseBlocked =
        "a storage move from an earlier load is still finishing; reload later or restart the game";

    /// <summary>The lease names a compression pass of this game process.</summary>
    internal const string CompressionLeaseBlocked =
        "a storage compression pass from an earlier load is still finishing; reload later or restart the game";

    /// <summary>The storage record lock is held elsewhere; a pending move or pass waits.</summary>
    public const string RecordLockBlocked =
        "storage compression is in use by another load or game process; the pending storage work waits (nothing was changed)";

    /// <summary>The in-use lock is held elsewhere; nothing was changed.</summary>
    public const string InUseBlocked =
        "saved looks or downloads are in use by another load or game process; nothing was changed (try again in a moment)";

    /// <summary>
    /// The location record is absent and another load or game process holds
    /// the in-use lock, so no catalogue id or first record was written.
    /// </summary>
    public const string FirstRecordBlocked =
        "the storage location record is being set up by another load or game process; nothing was changed (reload the plugin)";

    /// <summary>The records changed between the read-only inspection and the locked re-read.</summary>
    public const string ChangedWhileStarting = "storage changed while starting; nothing was changed (reload the plugin)";

    /// <summary>
    /// The load's storage decision, lock first.
    /// <list type="number">
    /// <item>The lease, read only.</item>
    /// <item><see cref="Inspect"/>, read only: nothing is created, renamed, recovered or deleted.</item>
    /// <item>The in-use lock in the mode what is present needs (exclusive for a
    /// move journal, a pending move or a pending pass), tried, never waited for.
    /// A move journal with the exclusive lock unavailable leaves the load
    /// Unavailable with nothing changed; a pending move or pass is postponed
    /// and the load tries the lock shared. An absent location record
    /// (a first install, or an existing one before the first location record) is the same as
    /// a move journal: exclusive or Unavailable, so two first loads never each
    /// write an identity.</item>
    /// <item>The records are read again under the lock; a shared load that now
    /// finds a move journal is Unavailable with nothing changed.</item>
    /// <item>Call <see cref="Apply"/> only after completing these checks.</item>
    /// </list>
    /// A Ready load holds the lock shared (an exclusive hold is downgraded when
    /// no move starts); a starting move keeps it exclusive for its worker; an
    /// Unavailable load holds nothing.
    /// </summary>
    public static StorageStartup Resolve(StorageStartupContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var notes = new List<string>();
        var folders = new List<string>();

        // 0. The lease first: a worker of this game process may still be reading or renaming.
        if (StorageMoveLease.HeldByThisProcess(context.Lease, context.Process, out _, out var leaseKind))
            return Unavailable(leaseKind == StorageLeaseKind.Compression ? CompressionLeaseBlocked : LeaseBlocked, notes, folders);

        // 1. Read only.
        var first = Inspect(context);

        // 2 and 3. For a pending move or pass, the storage record lock first (a move never starts while it is held elsewhere);
        // then the in-use lock in the mode what is present needs.
        var postponed = false;
        StorageLockHold? recordLock = null;
        StorageLockHold? hold = null;
        try
        {
            if (first.MovePending || first.PassPending || first.ClearPending)
            {
                recordLock = context.Locks.TryRecord();
                if (recordLock is null)
                {
                    // A move journal is never recovered under a shared lock.
                    if (first.JournalPresent)
                        return Unavailable(RecordLockBlocked, notes, folders);
                    // A first record does not need the record lock; it still needs the exclusive in-use lock below.
                    notes.Add("The pending storage work was postponed: " + RecordLockBlocked + ".");
                    postponed = true;
                }
            }
            var exclusive = first.ExclusiveOrNothing || !postponed && first.NeedsExclusive;
            hold = context.Locks.TryInUse(exclusive);
            if (hold is null && first.FirstRecordPending)
            {
                recordLock?.Dispose();
                return Unavailable(FirstRecordBlocked, notes, folders);
            }
            if (hold is null && first.IdentityPending)
            {
                recordLock?.Dispose();
                return Unavailable(StorageIdentity.Busy, notes, folders);
            }
            if (hold is null && exclusive && !first.ExclusiveOrNothing)
            {
                postponed = true;
                hold = context.Locks.TryInUse(exclusive: false);
            }
            if (hold is null)
            {
                recordLock?.Dispose();
                return Unavailable(InUseBlocked, notes, folders);
            }
            if (!hold.Exclusive)
            {
                // A shared load starts nothing: the record lock is not needed.
                recordLock?.Dispose();
                recordLock = null;
            }

            // 4. Read again under the lock.
            var again = Inspect(context);
            // A first record absent at the re-read of a shared load (deleted in between) is also never written shared.
            if (!hold.Exclusive && again.ExclusiveOrNothing)
            {
                hold.Dispose();
                return Unavailable(ChangedWhileStarting, notes, folders);
            }
            if (!hold.Exclusive && again.NeedsExclusive)
                postponed = true;
            // A move or pass may start only under both locks.
            var allowStart = hold.Exclusive && recordLock is not null && !postponed;

            // An older build's pending pass is withdrawn once, after the lease check, under the record lock.
            if (context.Roots is not null)
                WithdrawLegacyPass(context, recordLock, notes);

            // 5. Apply storage changes and decide whether a compression pass may start.
            StorageStartup result;
            try
            {
                result = Apply(context, hold.Exclusive, allowStart, postponed, notes, folders);
            }
            catch
            {
                hold.Dispose();
                recordLock?.Dispose();
                throw;
            }
            switch (result.Kind)
            {
                case StorageStartupKind.MoveStarting:
                    // The move's worker owns the in-use lock; the storage record lock was needed only to start it.
                    recordLock?.Dispose();
                    return result with { Hold = hold };
                case StorageStartupKind.CompressionStarting:
                    return result with { Hold = hold, RecordHold = recordLock };
                case StorageStartupKind.Ready when !hold.Exclusive:
                    return result with { Hold = hold };
                case StorageStartupKind.Ready:
                    // Downgrade: nothing starts. Another load may take the exclusive lock in between; then this load is Unavailable.
                    recordLock?.Dispose();
                    hold.Dispose();
                    var shared = context.Locks.TryInUse(exclusive: false);
                    if (shared is null)
                    {
                        result.RootHold?.Dispose();
                        return Unavailable(InUseBlocked, notes, folders);
                    }
                    return result with { Hold = shared };
                default:
                    recordLock?.Dispose();
                    hold.Dispose();
                    return result;
            }
        }
        catch
        {
            // Any unexpected exception (a lock open or a re-read that throws) releases what this load took; a hold is released once.
            recordLock?.Dispose();
            hold?.Dispose();
            throw;
        }
    }

    /// <summary>What is present, read only (the move journal, a pending move that differs from the active location, a pending pass).</summary>
    public static StorageInspection Inspect(StorageStartupContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var layout = context.Layout;
        var journal = StorageFiles.Read(layout.JournalPath, out StorageMoveJournal? _) != StorageReadStatus.Absent;
        var move = false;
        if (StoragePending.Read(layout, out var pending) == StorageReadStatus.Read)
        {
            var commitStatus = StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit);
            // Unreadable or absent commit record: treated as differing (exclusive), the safe direction.
            move = commitStatus != StorageReadStatus.Read || !StorageLayout.SameRoot(pending!.Root, commit!.Root);
        }
        // A pass record that cannot be read starts nothing, so it needs no exclusive lock.
        // With root coordination no pass is ever admitted; a pending one is only withdrawn, under the record lock.
        var pass = context.Roots is null && StorageCompressionPass.IsActive(layout);
        // An absent location record means this load would write the first one (an unreadable one is Unavailable, written by nobody).
        var firstRecord = StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? _) == StorageReadStatus.Absent;
        // A copied or moved settings folder, and a pending redirect.
        var identity = context.Roots is { } roots && StorageIdentity.NeedsExclusive(layout, roots);
        var redirect = context.Roots is not null && HistoryDiffers(layout);
        // Any request file, readable or not (an unreadable one is removed under the lock).
        var clear = context.Roots is not null && (File.Exists(layout.ClearDownloadsPath) || Directory.Exists(layout.ClearDownloadsPath));
        return new StorageInspection(journal, move, pass, firstRecord, identity, redirect, clear);
    }

    /// <summary>Live data root: read only, true when the active history describes another catalogue than the committed one.</summary>
    private static bool HistoryDiffers(StorageLayout layout) =>
        StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit) == StorageReadStatus.Read &&
        StorageFiles.Read(layout.HistoryPath, out StorageHistory? history) == StorageReadStatus.Read &&
        history!.Format == StorageHistory.CurrentFormat && history.CatalogueId != commit!.CatalogueId;

    /// <summary>
    /// Apply storage changes in order and only while the in-use
    /// lock is held: recovery, the first record, the pending choice and a
    /// move's start. When <paramref name="allowStart"/> is false (the lock
    /// is shared), a pending move is postponed, with its choice kept.
    /// Write the first record only when <paramref name="exclusive"/> (the
    /// in-use lock is held exclusive); it reads every record again itself.
    /// </summary>
    internal static StorageStartup Apply(StorageStartupContext context, bool exclusive, bool allowStart, bool postponed, List<string> notes,
        List<string> folders)
    {
        var layout = context.Layout;

        // 1. An interrupted move.
        var journalStatus = StorageFiles.Read(layout.JournalPath, out StorageMoveJournal? journal);
        if (journalStatus == StorageReadStatus.Unreadable || journalStatus == StorageReadStatus.Read && !Valid(layout, journal!))
            return Unavailable("the storage move journal could not be read; nothing was changed", notes, folders);
        if (journalStatus == StorageReadStatus.Read)
        {
            var recovered = Recover(layout, journal!, notes, folders, checkpoint: null);
            if (recovered is not null)
                return Unavailable(recovered, notes, folders);
        }

        // This installation's id. A new installation waits for Penumbra before anything is written.
        var commitStatus = StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit);
        var roots = context.Roots;
        string? installId = null;
        var isNew = roots is not null && commitStatus == StorageReadStatus.Absent && StorageFirstLoad.IsNew(layout, context.SharedHoldFolder);
        if (roots is not null)
        {
            if (isNew && ModFolderUnreadable(context))
                return Unavailable(StorageFirstLoad.WaitingForPenumbra, notes, folders);
            var identity = StorageIdentity.Ensure(layout, roots, exclusive, notes, out installId);
            if (identity is not null)
                return Unavailable(identity, notes, folders);
        }

        // 2. The commit record, created once for an existing or first install.
        StorageRootUse? rootUse = null;
        if (commitStatus == StorageReadStatus.Absent)
        {
            // Never shared (Resolve already refuses this; the check stays here too).
            if (!exclusive)
                return Unavailable(ChangedWhileStarting, notes, folders);
            if (isNew)
            {
                // A new installation's data is kept in the default data root.
                var refused = StorageFirstLoad.Run(context, roots!, installId!, notes, out commit, out rootUse, out var issue);
                if (refused is not null)
                {
                    if (issue is not null)
                        folders.Add(issue.Root);
                    return Unavailable(refused, notes, folders) with { RootIssue = issue, InstallId = installId };
                }
            }
            else
            {
                var created = CreateFirstRecord(layout, notes, out commit);
                if (created is not null)
                    return Unavailable(created, notes, folders);
            }
        }
        else if (commitStatus == StorageReadStatus.Unreadable || !Valid(commit!))
        {
            return Unavailable("the storage location record could not be read; no location was opened", notes, folders);
        }

        // A storage-redirect.json left by a test or development build is never applied;
        // Settings shows it with "Use this data root" and "Dismiss". The load-time history rule runs instead, under the
        // exclusive lock: a history describing another catalogue than the committed one is rewritten.
        if (roots is not null && exclusive && commit is not null)
        {
            try
            {
                if (StorageLiveSwitch.HistoryAtLoad(layout, commit))
                    notes.Add("The storage history was brought in line with the data root in use (an earlier data root change was interrupted).");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                notes.Add($"The storage history could not be brought in line with the data root in use ({exception.GetType().Name}); it is tried again at the next load.");
            }
        }

        // An explicit data root is used only as the table allows; the older default is private and owned.
        if (roots is not null && rootUse is null && commit!.Root is { } explicitRoot)
        {
            rootUse = StorageRootAccess.UseAtLoad(layout, roots, installId!, explicitRoot, notes);
            if (rootUse.Refusal is not null)
            {
                folders.Add(explicitRoot);
                return Unavailable(rootUse.Refusal, notes, folders) with
                {
                    RootIssue = new StorageRootIssue(explicitRoot, rootUse.Offer, rootUse.Refusal),
                    InstallId = installId,
                };
            }
        }
        StorageStartup result;
        try
        {
            result = AfterRecord(context with { InstallId = installId }, commit!, allowStart, postponed, notes, folders);
        }
        catch
        {
            rootUse?.Hold?.Dispose();
            throw;
        }
        if (result.Kind == StorageStartupKind.MoveStarting)
        {
            // A migration keeps the source root's hold; the move worker owns it until it has wholly exited.
            return result with { RootHold = rootUse?.Hold, InstallId = installId };
        }
        if (result.Kind != StorageStartupKind.Ready)
        {
            rootUse?.Hold?.Dispose();
            return result with { InstallId = installId };
        }
        if (roots is not null && !StorageKnownLocations.Touch(layout, commit!.CatalogueId, commit.Root, roots.UtcNow()))
            notes.Add("The storage location list could not be updated; this location is still used.");
        return result with
        {
            RootHold = rootUse?.Hold,
            RootOwned = roots is null || commit!.Root is null || rootUse?.Owned == true,
            InstallId = installId,
            Commit = commit,
        };
    }

    /// <summary>True when Penumbra's mod folder cannot be read now (a new installation's first load then waits).</summary>
    private static bool ModFolderUnreadable(StorageStartupContext context) =>
        StorageDestination.WithModFolder(context.Forbidden, context.ModFolder, out _) is null;

    /// <summary>Process pending moves and compression requests once the location record is in place.</summary>
    private static StorageStartup AfterRecord(StorageStartupContext context, StorageCommitRecord commit, bool allowStart, bool postponed, List<string> notes,
        List<string> folders)
    {
        var layout = context.Layout;

        // 3. The active location.
        var record = commit;
        var active = record.Root;
        var catalogue = layout.Catalogue(active);
        var activeProblem = ActiveProblem(layout, record, catalogue);
        if (activeProblem is not null)
        {
            folders.Add(catalogue);
            return Unavailable(activeProblem, notes, folders);
        }

        // 4. A pending choice.
        var pendingStatus = StoragePending.Read(layout, out var pending);
        if (pendingStatus == StorageReadStatus.Unreadable)
        {
            notes.Add("The pending storage choice could not be read; it was ignored. Choose again in Settings, Storage.");
            return Pass(context, record, allowStart, postponed, notes, folders);
        }
        if (pendingStatus == StorageReadStatus.Absent)
            return Pass(context, record, allowStart, postponed, notes, folders);
        if (StorageLayout.SameRoot(pending!.Root, active))
        {
            StorageFiles.TryDeleteFile(layout.PendingPath);
            return Pass(context, record, allowStart, postponed, notes, folders);
        }
        // A move and a pass pending together (a rolled-back build can record a move beside a pass): neither starts.
        if (StorageCompressionPass.IsActive(layout))
        {
            notes.Add("A storage move and a compression pass are both pending; neither was started. Withdraw one in Settings, Storage.");
            return Ready(active, layout, notes, folders, pending.Root, hasPending: true);
        }
        if (!allowStart)
        {
            notes.Add(postponed
                ? "The storage move was postponed: saved looks or downloads are in use by another load or game process. The choice stays pending."
                : "The storage move was postponed. The choice stays pending.");
            return Ready(active, layout, notes, folders, pending.Root, hasPending: true);
        }
        var refusal = MoveRefusal(context, record, pending.Root, out var plan);
        if (refusal is not null)
        {
            notes.Add($"The storage move was not started: {refusal}. The choice stays pending; cancel it in Settings, Storage.");
            return Ready(active, layout, notes, folders, pending.Root, hasPending: true);
        }
        notes.Add($"Moving saved looks: {plan!.Files} file(s), {plan.LogicalBytes} byte(s). Appearances are unavailable until the move ends and the plugin is reloaded.");
        return new StorageStartup(StorageStartupKind.MoveStarting, active, null, null, plan, pending.Root, true, notes, folders);
    }

    /// <summary>
    /// Read the legacy pass record for display
    /// only. Withdraw a Pending or Running request once in the original
    /// format, under the record lock (the resolver owns the lock or acquires it for
    /// this write). A rollback cannot resume a stale pass. If the older build
    /// starts a new request, withdraw it the same way at
    /// the next load of this build, with a note.
    /// </summary>
    private static void WithdrawLegacyPass(StorageStartupContext context, StorageLockHold? recordLock, List<string> notes)
    {
        var layout = context.Layout;
        if (!StorageCompressionPass.IsActive(layout))
            return;
        var own = recordLock is null ? context.Locks.TryRecord() : null;
        if (recordLock is null && own is null)
        {
            notes.Add("An older build's compression choice is pending; it does not run in this build, and is withdrawn at a later load (its record is in use now).");
            return;
        }
        try
        {
            if (StorageCompressionPass.Read(layout, out var pass) != StorageReadStatus.Read || !pass!.Active)
                return;
            notes.Add(context.PassWriter(layout, pass with { State = StorageCompressionState.Withdrawn })
                ? "An older build's compression choice was withdrawn: this build compresses in the background, with no reload."
                : "An older build's compression choice could not be withdrawn; it does not run in this build.");
        }
        finally
        {
            own?.Dispose();
        }
    }

    /// <summary>
    /// A Pending or Running pass record with no
    /// pending move, under both locks (<paramref name="allowStart"/>):
    /// binding, the attempt cap, admission, the lease, then the attempt
    /// increment, read back. Anything short of a start leaves the load Ready.
    /// </summary>
    private static StorageStartup Pass(StorageStartupContext context, StorageCommitRecord commit, bool allowStart, bool postponed, List<string> notes,
        List<string> folders)
    {
        var layout = context.Layout;
        var active = commit.Root;
        // The load-time pass and its load kind are replaced by the background worker (4.5); "Clear old downloads" runs here instead.
        if (context.Roots is not null)
        {
            StorageClearDownloads.AtLoad(context, commit, allowStart, postponed, notes);
            return Ready(active, layout, notes, folders, null, hasPending: false);
        }
        var status = StorageCompressionPass.Read(layout, out var pass);
        if (status == StorageReadStatus.Unreadable)
        {
            notes.Add("The compression choice could not be read; no pass runs. Choose again in Settings, Storage.");
            return Ready(active, layout, notes, folders, null, hasPending: false);
        }
        if (status == StorageReadStatus.Absent || pass is not { Active: true })
            return Ready(active, layout, notes, folders, null, hasPending: false);
        if (!allowStart)
        {
            notes.Add(postponed
                ? "The compression pass was postponed: saved looks or downloads are in use by another load or game process. The choice stays pending."
                : "The compression pass was postponed. The choice stays pending.");
            return Ready(active, layout, notes, folders, null, hasPending: false);
        }
        if (!pass.BoundTo(commit))
        {
            notes.Add(context.PassWriter(layout, pass with { State = StorageCompressionState.Superseded })
                ? "The compression choice was made for an earlier storage location; it was set aside. Choose again in Settings, Storage."
                : "The compression choice was made for an earlier storage location and could not be set aside; no pass runs.");
            return Ready(active, layout, notes, folders, null, hasPending: false);
        }
        if (pass.State == StorageCompressionState.Running && pass.Attempts >= StorageCompressionRecord.MaximumAttempts)
        {
            var text = "The compression pass did not finish in two attempts: the game or plugin stopped without a clean stop. It was abandoned.";
            var abandoned = pass with
            {
                State = StorageCompressionState.Abandoned,
                Result = new StorageCompressionResult(0, 0, 0, 0, 0, 0, 0, null, text),
            };
            notes.Add(context.PassWriter(layout, abandoned) ? text : text + " (The record could not be written; no pass runs.)");
            return Ready(active, layout, notes, folders, null, hasPending: false);
        }
        var refusal = PassRefusal(context, commit, pass.Action);
        if (refusal is not null)
        {
            notes.Add($"The compression pass was not started: {refusal}. The choice stays pending; withdraw it in Settings, Storage.");
            return Ready(active, layout, notes, folders, null, hasPending: false);
        }
        var leaseValue = StorageMoveLease.CompressionValue(pass.PassId, context.Process);
        if (!StorageMoveLease.TryTake(context.Lease, leaseValue))
        {
            notes.Add("The compression pass was not started: its lease could not be set. The choice stays pending.");
            return Ready(active, layout, notes, folders, null, hasPending: false);
        }
        var running = pass with
        {
            State = StorageCompressionState.Running,
            Attempts = pass.Attempts + 1,
            ProcessId = context.Process.Id,
            ProcessStartTicksUtc = context.Process.StartTicksUtc,
        };
        if (!context.PassWriter(layout, running))
        {
            // No native call has been made and no attempt is used.
            StorageMoveLease.Release(context.Lease, leaseValue);
            notes.Add("The compression pass was not started: its record could not be written. No attempt was used; the choice stays pending.");
            return Ready(active, layout, notes, folders, null, hasPending: false);
        }
        notes.Add(pass.Action switch
        {
            StorageCompressionAction.Compress => "Compressing saved looks and downloads.",
            StorageCompressionAction.Decompress => "Decompressing saved looks and downloads.",
            _ => "Verifying saved looks and downloads.",
        } + $" Attempt {running.Attempts} of {StorageCompressionRecord.MaximumAttempts}. Appearances are unavailable until it ends and the plugin is reloaded.");
        return new StorageStartup(StorageStartupKind.CompressionStarting, active, null, null, null, null, false, notes, folders)
        {
            Pass = new StorageCompressionPlan(running, leaseValue),
        };
    }

    /// <summary>
    /// Admission, under both locks. The
    /// retention rule for both journals (a journal still present after it
    /// refuses, and is kept), the marker, the volume, and for a decompression
    /// a fresh space measurement. Null when admitted.
    /// </summary>
    private static string? PassRefusal(StorageStartupContext context, StorageCommitRecord commit, StorageCompressionAction action)
    {
        var layout = context.Layout;
        if (context.Compression is not { } compression)
            return "NTFS compression is not available in this build";
        var catalogue = layout.Catalogue(commit.Root);
        var cache = layout.Cache(commit.Root);
        // A hands-off root's journal is only probed, never cleared.
        var mayClear = StorageRootModes.ModeOf(layout, commit.Root) == StorageRootMode.Managed;
        foreach (var (root, what, clears) in new[] { (catalogue, "saved-look", mayClear), (layout.SharedRoot(context.SharedHoldFolder), "shared-look", true) })
        {
            var state = HumanCatalogueJournal.AtLoad(root, context.Process, context.JournalCleanup, clears, out _);
            // A cleared journal is probed again: none may remain.
            if (state == HumanCatalogueJournalState.Cleared && HumanCatalogueJournal.Probe(root, context.Process, out _, out _, out _) != HumanCatalogueJournalState.None)
                return what + " files' retention record was cleared but one is still present; it was kept";
            switch (state)
            {
                case HumanCatalogueJournalState.None or HumanCatalogueJournalState.Cleared:
                    break;
                case HumanCatalogueJournalState.Foreign:
                    return what + " files may still be held by another game process (" + ForeignJournalNote + ")";
                case HumanCatalogueJournalState.Unreadable:
                    return what + " files' retention record could not be read; it was kept (restart the game; if it stays, see Settings, Storage)";
                default:
                    return what + " files are still held from an earlier load of this game process (restart the game first)";
            }
        }
        if (context.RetentionMarkerSet())
            return "saved-look files are still held in this game process (restart the game first)";
        if (action == StorageCompressionAction.Verify)
            return null;
        foreach (var folder in Directory.Exists(cache) ? new[] { catalogue, cache } : new[] { catalogue })
        {
            if (!context.IsLocalFixed(folder))
                return "the storage location is not on a local fixed drive";
            if (compression.VolumeRefusal(folder) is { } volume)
                return volume.TrimEnd('.');
        }
        if (action != StorageCompressionAction.Decompress)
            return null;
        // Fresh measurements only, with the worker's own scope rules; the last result is never used.
        IReadOnlyList<StorageCompressionFile> files;
        try
        {
            files = StorageCompressionScope.List(layout, commit.Root).Files;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"the files to decompress could not be listed ({exception.GetType().Name})";
        }
        long logical = 0, growth = 0;
        foreach (var file in files)
        {
            if (compression.OnDiskBytes(file.Path) is not { } onDisk)
                return "a stored file's size on disk could not be read";
            logical += file.Length;
            growth += Math.Max(0, file.Length - onDisk);
        }
        var free = context.FreeBytes(catalogue);
        if (free is null)
            return "the free space could not be read";
        if (free.Value < growth + Math.Max(MinimumMarginBytes, logical / 20))
            return "there is not enough free space to decompress the files and keep a margin";
        return null;
    }

    /// <summary>
    /// Recovers a journal by inspecting the folders the move owns. Returns
    /// null when the journal is closed (finished or abandoned) and the commit
    /// record can be used; otherwise why saved looks are unavailable, with
    /// nothing changed.
    /// </summary>
    internal static string? Recover(StorageLayout layout, StorageMoveJournal journal, List<string> notes, List<string> folders,
        Action<string>? checkpoint)
    {
        var destination = journal.Destination;
        var staging = StorageLayout.Staging(destination, journal.MoveId);
        folders.Add(journal.Source);
        folders.Add(destination);
        var commitStatus = StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit);
        if (commitStatus != StorageReadStatus.Read || !Valid(commit!))
            return "a storage move was interrupted and the location record could not be read; nothing was changed";

        // Committed: the record names this move's destination at the next generation. The marker may already be gone.
        if (commit!.Generation == journal.BaseGeneration + 1 && StorageLayout.SameRoot(commit.Root, journal.DestinationRoot) &&
            commit.CatalogueId == journal.CatalogueId)
        {
            if (!StorageFiles.IsConfirmedCatalogue(layout, destination, journal.CatalogueId) || File.Exists(Path.Combine(destination, StorageLayout.TombstoneFile)))
                return "a committed storage move's destination is missing, reached through a link, or does not match; nothing was changed";
            if (CarriesMarker(layout, staging, journal.MoveId))
                return "a committed storage move's copy is at both its staging folder and its destination; nothing was changed";
            bool marked;
            try
            {
                marked = StorageMoveWorker.Finish(layout, journal, commit.Generation, checkpoint);
            }
            catch (StorageMoveException exception)
            {
                return $"a committed storage move could not be finished ({exception.Message}); nothing else was changed, and it is tried again at the next load";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return $"a committed storage move could not be finished ({exception.GetType().Name}); it is tried again at the next load";
            }
            notes.Add("An interrupted storage move had committed; it was finished." +
                (marked ? string.Empty : " The old folder could not be reached, so it was not marked as moved; it is never used."));
            return null;
        }
        if (commit.Generation != journal.BaseGeneration || commit.CatalogueId != journal.CatalogueId ||
            !string.Equals(StorageLayout.Normalize(layout.Catalogue(commit.Root)), StorageLayout.Normalize(journal.Source), StringComparison.OrdinalIgnoreCase))
            return "a storage move was interrupted and the location record does not match its journal; nothing was changed";

        var atStaging = CarriesMarker(layout, staging, journal.MoveId);
        var atDestination = CarriesMarker(layout, destination, journal.MoveId);
        switch (journal.State)
        {
            case StorageMoveState.Parking:
            case StorageMoveState.Parked:
            {
                var parked = layout.Parked(journal.MoveId);
                var defaultThere = Directory.Exists(layout.DefaultCatalogue);
                var parkedThere = Directory.Exists(parked);
                folders.Add(parked);
                if (atStaging || atDestination)
                    return "an interrupted return to the default has a copy it should not have yet; nothing was changed";
                if (journal.State == StorageMoveState.Parking && defaultThere && !parkedThere)
                {
                    if (File.Exists(StorageLayout.ParkMarker(layout.DefaultCatalogue, journal.MoveId)))
                        notes.Add("A park marker was left in the old default copy; it is harmless, and that copy stays marked as moved.");
                    return Abandon(layout, journal, notes, "the old default copy was not parked");
                }
                if (!defaultThere && parkedThere && File.Exists(StorageLayout.ParkMarker(parked, journal.MoveId)))
                    return Abandon(layout, journal, notes, "the old default copy was parked and is kept, still marked as moved");
                return "an interrupted return to the default left the old default copy in an unclear place; nothing was changed";
            }
            case StorageMoveState.Copying:
                if (atDestination)
                    return "an interrupted storage move has a copy at its destination before it was verified; nothing was changed";
                if (Directory.Exists(StorageLayout.StagingParent(destination, journal.MoveId)))
                    folders.Add(StorageLayout.StagingParent(destination, journal.MoveId));
                return Abandon(layout, journal, notes,
                    atStaging ? "a partial copy was left at its staging folder and is never used" : "no copy was made");
            case StorageMoveState.Verified:
            case StorageMoveState.Renamed:
            {
                // A copy already set aside by an earlier, interrupted recovery is recognised by its marker and id.
                var aside = StorageLayout.Abandoned(destination, journal.MoveId);
                var asideThere = Directory.Exists(aside) || File.Exists(aside);
                var setAside = CarriesMarker(layout, aside, journal.MoveId) && StorageFiles.IsConfirmedCatalogue(layout, aside, journal.CatalogueId);
                if (asideThere)
                    folders.Add(aside);
                if (journal.State == StorageMoveState.Verified && atStaging && !atDestination && !asideThere)
                {
                    folders.Add(StorageLayout.StagingParent(destination, journal.MoveId));
                    return Abandon(layout, journal, notes, "a verified copy was not used and is left at its staging folder");
                }
                var renamed = journal.State == StorageMoveState.Renamed || journal.Intent is not null;
                if (renamed && atDestination && !atStaging && !asideThere)
                    return SetAside(layout, journal, notes, folders);
                if (renamed && setAside && !atDestination && !atStaging)
                    return Abandon(layout, journal, notes, "the uncommitted copy was set aside earlier and is never used");
                return "an interrupted storage move's copy could not be located unambiguously; nothing was changed";
            }
            default:
                // Committed with the record still at its base generation cannot happen in order.
                return "an interrupted storage move's journal and location record disagree; nothing was changed";
        }
    }

    /// <summary>The renamed but uncommitted copy is moved aside, after checking its marker and id, so the destination is free again.</summary>
    private static string? SetAside(StorageLayout layout, StorageMoveJournal journal, List<string> notes, List<string> folders)
    {
        var aside = StorageLayout.Abandoned(journal.Destination, journal.MoveId);
        folders.Add(aside);
        // The destination is rechecked just before the rename: reached without a link, with this move's marker and this catalogue's id.
        if (Directory.Exists(aside) || File.Exists(aside) || !StorageFiles.IsConfirmedCatalogue(layout, journal.Destination, journal.CatalogueId) ||
            !CarriesMarker(layout, journal.Destination, journal.MoveId) || layout.LinkInPath(aside))
            return "an uncommitted copy at the destination could not be set aside; nothing was changed";
        try
        {
            Directory.Move(journal.Destination, aside);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"an uncommitted copy at the destination could not be set aside ({exception.GetType().Name}); nothing else was changed";
        }
        return Abandon(layout, journal, notes, "the uncommitted copy at the destination was set aside and is never used");
    }

    /// <summary>
    /// Abandonment is durable before the journal closes. The pending
    /// choice is withdrawn first and must be gone; only then is the journal
    /// deleted. If either step fails or is interrupted, the journal is still
    /// there, so the next load recovers again (every case is recognised again,
    /// a copy already set aside included) and never reaches the pending
    /// choice; the move is never retried without the owner choosing it again.
    /// </summary>
    private static string? Abandon(StorageLayout layout, StorageMoveJournal journal, List<string> notes, string what)
    {
        StorageFiles.TryDeleteFile(layout.PendingPath);
        if (File.Exists(layout.PendingPath) || Directory.Exists(layout.PendingPath))
            return "an interrupted storage move's pending choice could not be withdrawn; the move is not retried, and recovery runs again at the next load";
        try
        {
            File.Delete(layout.JournalPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"an interrupted storage move could not be closed ({exception.GetType().Name}); its choice is already withdrawn, and recovery runs again at the next load";
        }
        notes.Add($"An interrupted storage move was abandoned: {what}. Saved looks stay at their previous location; choose the move again to retry it.");
        return null;
    }

    private static string? CreateFirstRecord(StorageLayout layout, List<string> notes, out StorageCommitRecord? commit)
    {
        commit = null;
        var catalogue = layout.DefaultCatalogue;
        try
        {
            // The settings-folder boundary first, before anything is created or changed.
            if (layout.LinkInPath(layout.ConfigDirectory))
                return "the plugin's settings folder is a link; no location record was written";
            if (layout.LinkInPath(catalogue))
                return "the default saved looks folder is a link or a file; no location record was written";
            // A committed move left durable evidence, so the default may be stale: never adopt it.
            if (File.Exists(layout.HistoryPath) || Directory.Exists(layout.HistoryPath))
                return "the storage location record is missing, but an earlier storage move committed; the default saved looks folder may be stale, so no location was opened";
            // A move happened (its tombstone is here) but the record is gone: the default may be stale.
            if (File.Exists(Path.Combine(catalogue, StorageLayout.TombstoneFile)))
                return "the storage location record is missing, but the default saved looks folder is marked as moved; no location was opened";
            if (File.Exists(catalogue))
                return "the default saved looks location is a file; no location was opened";
            string id;
            if (Directory.Exists(catalogue))
            {
                if (!StorageFiles.IsPlainFolder(catalogue))
                    return "the default saved looks folder is a link; no location was opened";
                switch (StorageFiles.ReadCatalogueId(catalogue, out var found))
                {
                    case StorageReadStatus.Read:
                        id = found!;
                        notes.Add("The storage location record was written for the existing saved looks (catalogue id adopted).");
                        break;
                    case StorageReadStatus.Absent:
                        id = StorageFiles.NewId();
                        StorageFiles.WriteText(Path.Combine(catalogue, StorageLayout.CatalogueIdFile), id);
                        notes.Add("The storage location record was written for the existing saved looks.");
                        break;
                    default:
                        return "the saved looks' catalogue id could not be read; no location was opened";
                }
            }
            else
            {
                Directory.CreateDirectory(catalogue);
                id = StorageFiles.NewId();
                StorageFiles.WriteText(Path.Combine(catalogue, StorageLayout.CatalogueIdFile), id);
                notes.Add("The storage location record was written for a new saved looks folder.");
            }
            // The id first, then the record: a crash between them is adopted at the next load.
            commit = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, 1, null, id);
            StorageFiles.Write(layout.CommitPath, commit);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            commit = null;
            return $"the storage location record could not be written ({exception.GetType().Name})";
        }
    }

    private static string? ActiveProblem(StorageLayout layout, StorageCommitRecord commit, string catalogue)
    {
        try
        {
            if (layout.LinkInPath(catalogue))
                return "the saved looks location is reached through a link; it was not opened";
            if (!Directory.Exists(catalogue))
                return "the saved looks folder is missing (is its drive connected?); it was not opened or recreated";
            if (!StorageFiles.IsPlainFolder(catalogue))
                return "the saved looks folder is a link; it was not opened";
            if (StorageFiles.ReadCatalogueId(catalogue, out var id) != StorageReadStatus.Read || id != commit.CatalogueId)
                return "the saved looks folder's catalogue id does not match the location record; it was not opened";
            if (File.Exists(Path.Combine(catalogue, StorageLayout.TombstoneFile)))
                return "the saved looks folder is marked as moved away; it was not opened";
            if (Directory.EnumerateFiles(catalogue, StorageLayout.MoveMarkerPrefix + "*").Any())
                return "the saved looks folder still carries a storage move's marker without its journal; it was not opened";
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return $"the saved looks folder could not be checked ({exception.GetType().Name})";
        }
    }

    private static string? MoveRefusal(StorageStartupContext context, StorageCommitRecord commit, string? target, out StorageMovePlan? plan)
    {
        plan = null;
        var layout = context.Layout;
        var source = layout.Catalogue(commit.Root);
        // Never from a location with a STOP or an unfinished file entry.
        if (context.Roots is not null && StorageWork.Refusal(layout, commit.CatalogueId, commit.Root, entriesToo: true) is { } work)
            return work;
        // Nothing may hold or have kept a stored file: both retention journals, and this process's marker.
        // A journal of another game process is cleared only when its process id is positively absent; otherwise it is kept and refuses.
        // A hands-off root's journal is only probed, never cleared.
        switch (HumanCatalogueJournal.AtLoad(source, context.Process, context.JournalCleanup,
            StorageRootModes.ModeOf(layout, commit.Root) == StorageRootMode.Managed, out _))
        {
            case HumanCatalogueJournalState.None or HumanCatalogueJournalState.Cleared:
                break;
            case HumanCatalogueJournalState.Foreign:
                return "saved-look files may still be held by another game process (" + ForeignJournalNote + ")";
            default:
                return "saved-look files are still held from an earlier load of this game process (restart the game first)";
        }
        switch (HumanCatalogueJournal.AtLoad(layout.SharedRoot(context.SharedHoldFolder), context.Process, context.JournalCleanup, out _))
        {
            case HumanCatalogueJournalState.None or HumanCatalogueJournalState.Cleared:
                break;
            case HumanCatalogueJournalState.Foreign:
                return "shared-look files may still be held by another game process (" + ForeignJournalNote + ")";
            default:
                return "shared-look files are still held from an earlier load of this game process (restart the game first)";
        }
        if (context.RetentionMarkerSet())
            return "saved-look files are still held in this game process (restart the game first)";
        // Only a wholly readable, complete catalogue is moved (the worker verifies every stored file's hash again).
        try
        {
            var listed = HumanCatalogueStore.ListReadOnly(source);
            if (listed.UnreadableEntries != 0 || listed.Entries.Any(entry => !entry.Complete))
                return $"the saved looks have {listed.UnreadableEntries} unreadable entr(ies) and {listed.Entries.Count(entry => !entry.Complete)} " +
                    "incomplete look(s); a move needs every entry readable and complete";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"the saved looks could not be listed ({exception.GetType().Name})";
        }
        var destination = layout.Catalogue(target);
        var park = false;
        if (target is not null)
        {
            // Penumbra's mod folder is excluded too; a root is never accepted without that check.
            if (StorageDestination.WithModFolder(context.Forbidden, context.ModFolder, out var modRefusal) is not { } guarded)
                return modRefusal!.TrimEnd('.');
            var refusal = StorageDestination.Refusal(target, layout, commit.Root, guarded, context.IsLocalFixed);
            if (refusal is not null)
                return refusal.TrimEnd('.');
            // A copy goes only into an empty (2.1) or absent data root, claimed before the copy starts.
            if (context.Roots is not null && context.InstallId is { } installId)
            {
                if (!StorageRootAccess.IsEmpty(target, installId))
                    return "that data root is not empty; a copy of saved looks goes only into an empty or new data root (use Use this data root to point at one that holds saved looks)";
                switch (StorageRootAccess.ReadOwner(target, out var owner))
                {
                    case StorageReadStatus.Read when owner != installId:
                        return StorageRootAccess.OwnedByAnother;
                    case StorageReadStatus.Unreadable:
                        return "that data root's owner file could not be read";
                }
            }
        }
        else
        {
            var refusal = DefaultRefusal(layout, commit, out park);
            if (refusal is not null)
                return refusal;
        }
        long bytes;
        int files;
        try
        {
            (bytes, files) = StorageMoveWorker.Measure(layout, source);
        }
        catch (StorageMoveException exception)
        {
            return exception.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"the saved looks could not be measured ({exception.GetType().Name})";
        }
        var margin = Math.Max(MinimumMarginBytes, bytes / 20);
        var free = context.FreeBytes(target ?? layout.ConfigDirectory);
        if (free is null || free.Value < bytes + margin)
            return "there is not enough free space at the destination for the copy and a margin";
        plan = new StorageMovePlan(StorageFiles.NewId(), source, commit.Root, destination, target, park, commit.Generation, commit.CatalogueId, bytes, files);
        return null;
    }

    /// <summary>Returning to the default: the default folder is absent or empty, or a tombstoned earlier copy of this catalogue (parked first).</summary>
    private static string? DefaultRefusal(StorageLayout layout, StorageCommitRecord commit, out bool park)
    {
        park = false;
        var catalogue = layout.DefaultCatalogue;
        try
        {
            if (layout.LinkInPath(layout.ConfigDirectory))
                return "the plugin's settings folder is a link";
            // The default download cache is reused as it is, but only as a plain folder (or absent).
            if (File.Exists(layout.DefaultCache) || Directory.Exists(layout.DefaultCache) && !StorageFiles.IsPlainFolder(layout.DefaultCache))
                return "the default download cache location is a file or a link";
            if (File.Exists(catalogue))
                return "the default saved looks location is a file";
            if (!Directory.Exists(catalogue) || !Directory.EnumerateFileSystemEntries(catalogue).Any())
                return null;
            if (!StorageFiles.IsPlainFolder(catalogue))
                return "the default saved looks folder is a link";
            if (StorageFiles.Read(Path.Combine(catalogue, StorageLayout.TombstoneFile), out StorageTombstone? tombstone) != StorageReadStatus.Read ||
                tombstone!.Format != StorageTombstone.CurrentFormat || tombstone.Generation > commit.Generation ||
                StorageFiles.ReadCatalogueId(catalogue, out var id) != StorageReadStatus.Read || id != commit.CatalogueId)
                return "the default saved looks folder holds something that is not an earlier, moved-away copy of these saved looks";
            park = true;
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"the default saved looks folder could not be checked ({exception.GetType().Name})";
        }
    }

    /// <summary>The folder exists, is plain, is reached without a link, and carries this move's marker.</summary>
    internal static bool CarriesMarker(StorageLayout layout, string folder, string moveId) =>
        StorageFiles.IsPlainFolder(folder) && !layout.LinkInPath(folder) && File.Exists(StorageLayout.MoveMarker(folder, moveId));

    private static bool Valid(StorageCommitRecord commit) =>
        commit.Format == StorageCommitRecord.CurrentFormat && commit.Generation >= 1 && StorageFiles.IsId(commit.CatalogueId) &&
        (commit.Root is null || StorageDestination.Normalize(commit.Root, out _) is not null);

    private static bool Valid(StorageLayout layout, StorageMoveJournal journal)
    {
        if (journal.Format != StorageMoveJournal.CurrentFormat || journal.Source is null || journal.Destination is null || journal.LoadId is null ||
            !StorageFiles.IsId(journal.MoveId) || !StorageFiles.IsId(journal.CatalogueId) ||
            journal.BaseGeneration < 1 || !Enum.IsDefined(journal.State) ||
            !Path.IsPathFullyQualified(journal.Source) || !Path.IsPathFullyQualified(journal.Destination))
            return false;
        if (journal.DestinationRoot is not null && StorageDestination.Normalize(journal.DestinationRoot, out _) is null)
            return false;
        return string.Equals(StorageLayout.Normalize(layout.Catalogue(journal.DestinationRoot)), StorageLayout.Normalize(journal.Destination),
            StringComparison.OrdinalIgnoreCase) && (!journal.Park || journal.DestinationRoot is null);
    }

    private static StorageStartup Ready(string? active, StorageLayout layout, List<string> notes, List<string> folders, string? pendingRoot, bool hasPending) =>
        new(StorageStartupKind.Ready, active, layout.Catalogue(active), layout.Cache(active), null, pendingRoot, hasPending, notes, folders);

    private static StorageStartup Unavailable(string why, List<string> notes, List<string> folders)
    {
        notes.Add($"Saved looks and downloads are unavailable for this load: {why}.");
        return new StorageStartup(StorageStartupKind.Unavailable, null, null, null, null, null, false, notes, folders);
    }
}
