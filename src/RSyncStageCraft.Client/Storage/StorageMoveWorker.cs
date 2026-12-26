using System.Buffers;
using System.Security.Cryptography;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Core.Storage;

public enum StorageMoveOutcome
{
    /// <summary>Committed and finished: the next load uses the new location.</summary>
    Finished,

    /// <summary>Cancelled (unload) before the rename or the commit; the next load recovers.</summary>
    Cancelled,

    /// <summary>A step failed; the journal stays at its last state and the next load recovers.</summary>
    Failed,
}

/// <summary>
/// The copy worker. It runs off the framework thread at the load that
/// started it; appearances are composed only at a later load.
/// <list type="number">
/// <item><see cref="Begin"/> takes the lease synchronously, before any
/// parking or copying; <see cref="RunAsync"/> releases it in its
/// <c>finally</c>, only when the whole worker has exited.</item>
/// <item>Returning to a tombstoned default parks that copy first.</item>
/// <item>Copying: the transaction marker first, then the catalogue id, the
/// retention journal if any, every stored file and every entry file, each
/// hashed while it is copied and flushed.</item>
/// <item>Verified: every copied file's size and SHA-256 again, then the copy
/// and the source listed read-only by the store, which must be identical.</item>
/// <item>The rename's intent, the rename, then Renamed.</item>
/// <item>The commit record (generation + 1); then Committed and the
/// idempotent <see cref="Finish"/>.</item>
/// </list>
/// Cancellation is checked between files and before the rename, the commit
/// and the finish. The source is only read.
/// </summary>
public sealed class StorageMoveWorker
{
    private const int BufferBytes = 81920;

    private readonly StorageLayout layout;
    private readonly IStorageMoveLease lease;
    private readonly string leaseValue;
    private readonly HumanCatalogueProcess process;
    private readonly string loadId;
    private int started;
    private volatile string progress = "Waiting to start.";

    private StorageMoveWorker(StorageLayout layout, StorageMovePlan plan, IStorageMoveLease lease, string leaseValue,
        HumanCatalogueProcess process, string loadId)
    {
        this.layout = layout;
        Plan = plan;
        this.lease = lease;
        this.leaseValue = leaseValue;
        this.process = process;
        this.loadId = loadId;
    }

    public StorageMovePlan Plan { get; }

    /// <summary>The worker's current step, for Settings, Storage. No path.</summary>
    public string Progress => progress;

    /// <summary>Test seam: called at each named interruption point; a throw stops the worker there, as a crash would.</summary>
    internal Action<string>? Checkpoint { get; set; }

    /// <summary>
    /// Root coordination and this installation's id.
    /// When set, an explicit destination root is claimed before the copy
    /// starts and checked again (claimed again) just before the commit.
    /// </summary>
    public (StorageRootContext Roots, string InstallId)? Claims { get; set; }

    private StorageLockHold? hold;
    private StorageLockHold? sourceRoot;

    /// <summary>
    /// The worker also owns the source data root's
    /// shared hold, so no other installation can take that root over while
    /// its saved looks are copied and marked. Released with the in-use lock.
    /// </summary>
    public void OwnSourceRoot(StorageLockHold rootHold)
    {
        ArgumentNullException.ThrowIfNull(rootHold);
        if (Interlocked.CompareExchange(ref sourceRoot, rootHold, null) is not null)
            throw new InvalidOperationException("The move worker already owns a source root hold.");
    }

    /// <summary>
    /// The worker owns the load's exclusive in-use lock from here. It is
    /// released only after the lease, when the whole worker has exited
    /// (after an unload timeout too).
    /// </summary>
    public void Own(StorageLockHold exclusive)
    {
        ArgumentNullException.ThrowIfNull(exclusive);
        if (Interlocked.CompareExchange(ref hold, exclusive, null) is not null)
            throw new InvalidOperationException("The move worker already owns a lock.");
    }

    /// <summary>Takes the lease for <paramref name="plan"/>; null with a refusal when it is held or cannot be set.</summary>
    public static StorageMoveWorker? Begin(StorageLayout layout, StorageMovePlan plan, IStorageMoveLease lease, HumanCatalogueProcess process,
        string loadId, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(lease);
        refusal = null;
        if (StorageMoveLease.HeldByThisProcess(lease, process, out _))
        {
            refusal = StorageStartupResolver.LeaseBlocked;
            return null;
        }
        var value = StorageMoveLease.Value(plan.MoveId, process);
        if (!StorageMoveLease.TryTake(lease, value))
        {
            refusal = "the storage move's lease could not be set; the move was not started";
            return null;
        }
        return new StorageMoveWorker(layout, plan, lease, value, process, loadId);
    }

    /// <summary>The whole move. Never throws for a failed step; the lease is released when it returns.</summary>
    public async Task<(StorageMoveOutcome Outcome, string Text)> RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            return (StorageMoveOutcome.Failed, "This move worker has already run.");
        try
        {
            var result = await RunStepsAsync(cancellationToken).ConfigureAwait(false);
            progress = result.Text;
            return result;
        }
        catch (OperationCanceledException)
        {
            progress = "The move was cancelled before it committed; the next load keeps the saved looks where they were.";
            return (StorageMoveOutcome.Cancelled, progress);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or StorageMoveException)
        {
            // The type and the step only: an exception message may name a path.
            progress = $"The move stopped ({(exception as StorageMoveException)?.Message ?? exception.GetType().Name}); " +
                "the next load recovers it and keeps the saved looks where they were unless it had committed.";
            return (StorageMoveOutcome.Failed, progress);
        }
        finally
        {
            StorageMoveLease.Release(lease, leaseValue);
            // The source root's hold, then the in-use lock last.
            Interlocked.Exchange(ref sourceRoot, null)?.Dispose();
            Interlocked.Exchange(ref hold, null)?.Dispose();
        }
    }

    private async Task<(StorageMoveOutcome Outcome, string Text)> RunStepsAsync(CancellationToken cancellationToken)
    {
        var plan = Plan;
        var destination = plan.Destination;
        var staging = StorageLayout.Staging(destination, plan.MoveId);
        var journal = new StorageMoveJournal(StorageMoveJournal.CurrentFormat, plan.MoveId, plan.Source, destination, plan.DestinationRoot,
            plan.Park, plan.BaseGeneration, plan.CatalogueId, process.Id, process.StartTicksUtc, loadId, StorageMoveState.Copying, null);
        // The source is confirmed before anything is written.
        ConfirmSource();

        if (plan.Park)
        {
            // The old, tombstoned default copy is parked; the active catalogue (a custom root) is not touched.
            var parked = layout.Parked(plan.MoveId);
            progress = "Parking the old default copy.";
            ConfirmOldDefault(parked);
            journal = journal with { State = StorageMoveState.Parking, Intent = new StorageMoveIntent(layout.DefaultCatalogue, parked) };
            StorageFiles.Write(layout.JournalPath, journal);
            Reach("park-journal");
            StorageFiles.WriteText(StorageLayout.ParkMarker(layout.DefaultCatalogue, plan.MoveId), plan.MoveId);
            Reach("park-marker");
            ConfirmOldDefault(parked);
            Directory.Move(layout.DefaultCatalogue, parked);
            Reach("park-renamed");
            journal = journal with { State = StorageMoveState.Parked, Intent = null };
            StorageFiles.Write(layout.JournalPath, journal);
            Reach("parked");
            if (Directory.Exists(layout.DefaultCatalogue) || File.Exists(layout.DefaultCatalogue))
                throw new StorageMoveException("the default folder is not free after parking");
        }
        cancellationToken.ThrowIfCancellationRequested();

        // 1. Copying.
        journal = journal with { State = StorageMoveState.Copying, Intent = null };
        StorageFiles.Write(layout.JournalPath, journal);
        Reach("copying");

        // The destination root is claimed before anything is copied into it.
        ClaimDestination("before the copy");

        // 2. The copy, its transaction marker first. The targets and every ancestor are checked again first.
        var inventory = Inventory(layout, plan.Source);
        ConfirmTargets(staging);
        if (Directory.Exists(StorageLayout.StagingParent(destination, plan.MoveId)))
            throw new StorageMoveException("the staging folder already exists");
        Directory.CreateDirectory(staging);
        if (!StorageFiles.IsPlainFolder(staging) || layout.LinkInPath(staging))
            throw new StorageMoveException("the staging folder is a link");
        StorageFiles.WriteText(StorageLayout.MoveMarker(staging, plan.MoveId), plan.MoveId);
        Reach("marker");
        Directory.CreateDirectory(Path.Combine(staging, "blobs"));
        Directory.CreateDirectory(Path.Combine(staging, "entries"));
        if (Directory.Exists(Path.Combine(plan.Source,"library-v2")))
        {
            foreach (var sub in new[]{"blobs","entries"})
            {
                var target = Path.Combine(staging,"library-v2",sub);
                Directory.CreateDirectory(target);
                if (!StorageFiles.IsPlainFolder(target) || layout.LinkInPath(target))
                    throw new StorageMoveException("a library staging folder is linked");
            }
        }
        var copied = new List<(string Relative, long Size, string Hash)>(inventory.Count);
        foreach (var relative in inventory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (size, hash) = await CopyAsync(Path.Combine(plan.Source, relative), Path.Combine(staging, relative), cancellationToken).ConfigureAwait(false);
            copied.Add((relative, size, hash));
            progress = $"Copying: {copied.Count} of {inventory.Count} file(s).";
            Reach("file");
        }

        // 3. Verified: every file again, every stored file against its own hash name, then the store's read-only listing of both.
        progress = "Verifying the copy.";
        foreach (var (relative, size, hash) in copied)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (copySize, copyHash) = await HashAsync(Path.Combine(staging, relative), cancellationToken).ConfigureAwait(false);
            if (copySize != size || copyHash != hash)
                throw new StorageMoveException("a copied file does not verify");
            // A stored file's name is its SHA-256; the copy must hash to exactly that name.
            if (BlobName(relative) is { } named && !string.Equals(named, copyHash, StringComparison.OrdinalIgnoreCase))
                throw new StorageMoveException("a stored file does not match its hash name");
        }
        var sourceList = HumanCatalogueStore.ListReadOnly(plan.Source);
        var copyList = HumanCatalogueStore.ListReadOnly(staging);
        // No unreadable entry, and every look's referenced files present with their sizes (their hashes were checked above).
        if (!Complete(copyList) || !Complete(sourceList))
            throw new StorageMoveException("the copy has an unreadable entry or an incomplete look");
        if (!SameListing(sourceList, copyList))
            throw new StorageMoveException("the copy does not list as the source does");
        if (Directory.Exists(Path.Combine(staging,"library-v2")))
        {
            var original = HumanCatalogueStore.ListReadOnly(Path.Combine(plan.Source,"library-v2"));
            var moved = HumanCatalogueStore.ListReadOnly(Path.Combine(staging,"library-v2"));
            if (!Complete(original) || !Complete(moved) || !SameListing(original,moved))
                throw new StorageMoveException("the library copy could not be verified");
        }
        journal = journal with { State = StorageMoveState.Verified };
        StorageFiles.Write(layout.JournalPath, journal);
        Reach("verified");
        cancellationToken.ThrowIfCancellationRequested();

        // 4. The rename: the intent first. An empty destination folder (allowed by the checks) is removed so the rename can take its place.
        ConfirmSource();
        ConfirmTargets(staging);
        if (!StorageStartupResolver.CarriesMarker(layout, staging, plan.MoveId) || !StorageFiles.IsConfirmedCatalogue(layout, staging, plan.CatalogueId))
            throw new StorageMoveException("the staging copy could not be confirmed");
        StorageFiles.TryRemoveEmptyFolder(destination);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new StorageMoveException("the destination is no longer free");
        journal = journal with { Intent = new StorageMoveIntent(staging, destination) };
        StorageFiles.Write(layout.JournalPath, journal);
        Reach("rename-intent");
        Directory.Move(staging, destination);
        Reach("renamed-unrecorded");
        journal = journal with { State = StorageMoveState.Renamed, Intent = null };
        StorageFiles.Write(layout.JournalPath, journal);
        Reach("renamed");
        cancellationToken.ThrowIfCancellationRequested();

        // 5. The commit: the record's rename is the only commit. The copy is confirmed where it now is, first.
        if (!StorageStartupResolver.CarriesMarker(layout, destination, plan.MoveId) || !StorageFiles.IsConfirmedCatalogue(layout, destination, plan.CatalogueId))
            throw new StorageMoveException("the copy could not be confirmed at its destination");
        if (plan.DestinationRoot is not null && StorageDestination.EmptyTarget(layout.Cache(plan.DestinationRoot), StorageLayout.CacheFolder) is not null)
            throw new StorageMoveException("the new download cache folder is no longer empty");
        // Checked again at the commit: the root must still be this installation's.
        ClaimDestination("at the commit");
        var generation = plan.BaseGeneration + 1;
        StorageFiles.Write(layout.CommitPath, new StorageCommitRecord(StorageCommitRecord.CurrentFormat, generation, plan.DestinationRoot, plan.CatalogueId));
        Reach("committed-unrecorded");

        // 6. Committed, then the finish (also what recovery runs). Not cancelled any more: it is idempotent and short.
        journal = journal with { State = StorageMoveState.Committed };
        StorageFiles.Write(layout.JournalPath, journal);
        Reach("committed");
        var marked = Finish(layout, journal, generation, Checkpoint);
        return (StorageMoveOutcome.Finished,
            "The move finished. Reload the plugin to use saved looks at the new location; the old folder is kept, " +
            (marked ? "marked as moved, and never used again." : "but could not be reached to be marked as moved; it is never used again."));
    }

    /// <summary>Claims an explicit destination root for this installation (design section 2.3); a refusal stops the move.</summary>
    private void ClaimDestination(string when)
    {
        if (Claims is not { } claims || Plan.DestinationRoot is not { } root)
            return;
        var notes = new List<string>();
        var refusal = StorageRootAccess.Claim(layout, claims.Roots, claims.InstallId, root, takeOver: false, "claimed by a copy of saved looks", notes);
        if (refusal is not null)
            throw new StorageMoveException($"the destination data root could not be claimed {when} ({refusal})");
    }

    /// <summary>The source is still this catalogue, reached without a link, and not tombstoned.</summary>
    private void ConfirmSource()
    {
        if (!StorageFiles.IsConfirmedCatalogue(layout, Plan.Source, Plan.CatalogueId) || File.Exists(Path.Combine(Plan.Source, StorageLayout.TombstoneFile)))
            throw new StorageMoveException("the saved looks folder could not be confirmed");
    }

    /// <summary>The old default is still the tombstoned copy of this catalogue, and the parking place is free.</summary>
    private void ConfirmOldDefault(string parked)
    {
        if (!StorageFiles.IsConfirmedCatalogue(layout, layout.DefaultCatalogue, Plan.CatalogueId) ||
            !File.Exists(Path.Combine(layout.DefaultCatalogue, StorageLayout.TombstoneFile)) ||
            Directory.Exists(parked) || File.Exists(parked) || layout.LinkInPath(parked))
            throw new StorageMoveException("the old default copy could not be confirmed for parking");
    }

    /// <summary>The destination's parent and the staging copy are reached without a link, and a new root's targets are still free.</summary>
    private void ConfirmTargets(string staging)
    {
        if (layout.LinkInPath(staging) || layout.LinkInPath(Plan.Destination))
            throw new StorageMoveException("the destination is reached through a link");
        if (Plan.DestinationRoot is not null &&
            StorageDestination.EmptyTarget(layout.Cache(Plan.DestinationRoot), StorageLayout.CacheFolder) is not null)
            throw new StorageMoveException("the new download cache folder is no longer empty");
        if (StorageDestination.EmptyTarget(Plan.Destination, StorageLayout.CatalogueFolder) is not null)
            throw new StorageMoveException("the destination is no longer free");
    }

    /// <summary>The hash a stored file's name states, or null for a file that is not a stored file.</summary>
    private static string? BlobName(string relative)
    {
        if (Path.GetDirectoryName(relative) != "blobs" && Path.GetDirectoryName(relative) != Path.Combine("library-v2","blobs"))
            return null;
        var name = Path.GetFileNameWithoutExtension(relative);
        return IsHashName(name) ? name : throw new StorageMoveException("a stored file's name is not a hash");
    }

    private static bool IsHashName(string name) =>
        name.Length == 64 && name.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool Complete(HumanCatalogueList list) => list.UnreadableEntries == 0 && list.Entries.All(entry => entry.Complete);

    /// <summary>
    /// Finishing a committed move, idempotently: each step checks first, so a
    /// crash at any point (after the marker was removed but before the journal
    /// was deleted included) is finished again at the next load.
    /// <list type="number">
    /// <item>The destination must be confirmed (plain, reached without a
    /// link, with this catalogue's id), or nothing is changed.</item>
    /// <item>The tombstone is written only into a confirmed source (this
    /// catalogue's id, reached without a link). One already there is accepted
    /// only if it is this move's own; any other tombstone, or a source that
    /// exists but cannot be confirmed, stops the finish with nothing changed.
    /// A source that cannot be reached at all is not marked, and that is
    /// reported (false).</item>
    /// <item><see cref="StorageHistory"/> is written (idempotently)
    /// after those checks and before the tombstone, naming the old folder when
    /// it could not be reached, so the evidence of the move outlives the
    /// journal.</item>
    /// <item>The marker is removed from the live catalogue if still there; the
    /// empty staging folder is removed; the journal is deleted; then a pending
    /// choice of this destination.</item>
    /// </list>
    /// </summary>
    internal static bool Finish(StorageLayout layout, StorageMoveJournal journal, long generation, Action<string>? checkpoint)
    {
        if (!StorageFiles.IsConfirmedCatalogue(layout, journal.Destination, journal.CatalogueId))
            throw new StorageMoveException("the committed destination could not be confirmed");
        var reachable = Directory.Exists(journal.Source) || File.Exists(journal.Source);
        var tombstone = Path.Combine(journal.Source, StorageLayout.TombstoneFile);
        var mine = new StorageTombstone(StorageTombstone.CurrentFormat, journal.MoveId, generation, journal.DestinationRoot);
        var tombstoned = false;
        if (reachable)
        {
            // Checked before anything is written: an unconfirmed source or an unrelated tombstone changes nothing.
            if (!StorageFiles.IsConfirmedCatalogue(layout, journal.Source, journal.CatalogueId))
                throw new StorageMoveException("the old folder could not be confirmed as these saved looks, so it was not marked");
            switch (StorageFiles.Read(tombstone, out StorageTombstone? found))
            {
                case StorageReadStatus.Absent:
                    break;
                case StorageReadStatus.Read when found!.Format == mine.Format && found.MoveId == mine.MoveId && found.Generation == mine.Generation &&
                    StorageLayout.SameRoot(found.Root, mine.Root):
                    tombstoned = true;
                    break;
                default:
                    throw new StorageMoveException("the old folder already carries an unrelated tombstone");
            }
        }
        // The relocation evidence is made durable before any tombstone and before the journal is deleted; an
        // old folder that cannot be reached is recorded in it, so it can never be adopted later.
        RecordHistory(layout, journal, generation, unmarked: reachable ? null : journal.Source);
        checkpoint?.Invoke("history");
        if (reachable && !tombstoned)
            StorageFiles.Write(tombstone, mine);
        var marked = reachable;
        checkpoint?.Invoke("tombstone");
        StorageFiles.TryDeleteFile(StorageLayout.MoveMarker(journal.Destination, journal.MoveId));
        if (File.Exists(StorageLayout.MoveMarker(journal.Destination, journal.MoveId)))
            throw new StorageMoveException("the move marker could not be removed");
        checkpoint?.Invoke("marker-removed");
        StorageFiles.TryRemoveEmptyFolder(StorageLayout.StagingParent(journal.Destination, journal.MoveId));
        File.Delete(layout.JournalPath);
        checkpoint?.Invoke("journal-removed");
        if (StoragePending.Read(layout, out var pending) == StorageReadStatus.Read && StorageLayout.SameRoot(pending!.Root, journal.DestinationRoot))
            StorageFiles.TryDeleteFile(layout.PendingPath);
        return marked;
    }

    /// <summary>
    /// Records (idempotently) that this move committed, with the old
    /// folder when it could not be marked. An unreadable history is never
    /// overwritten: the finish stops and the journal stays.
    /// </summary>
    private static void RecordHistory(StorageLayout layout, StorageMoveJournal journal, long generation, string? unmarked)
    {
        var unmarkedList = new List<string>();
        switch (StorageFiles.Read(layout.HistoryPath, out StorageHistory? found))
        {
            case StorageReadStatus.Absent:
                break;
            case StorageReadStatus.Read when found!.Format == StorageHistory.CurrentFormat && found.CatalogueId == journal.CatalogueId &&
                found.Unmarked is not null && found.Generation <= generation:
                unmarkedList.AddRange(found.Unmarked);
                if (found.Generation == generation && (unmarked is null || found.Unmarked.Contains(unmarked, StringComparer.OrdinalIgnoreCase)))
                {
                    // Idempotent: the per-catalogue entry is (re)written too, in case a crash came between the two writes.
                    StorageRedirect.Keep(layout, found);
                    return;
                }
                break;
            default:
                throw new StorageMoveException("the storage history could not be read");
        }
        if (unmarked is not null && !unmarkedList.Contains(unmarked, StringComparer.OrdinalIgnoreCase))
            unmarkedList.Add(unmarked);
        var history = new StorageHistory(StorageHistory.CurrentFormat, journal.CatalogueId, generation, unmarkedList);
        StorageFiles.Write(layout.HistoryPath, history);
        // Also kept by catalogue, so a later redirect and migration find this catalogue's own entry.
        StorageRedirect.Keep(layout, history);
    }

    internal static (long Bytes, int Files) Measure(StorageLayout layout, string source)
    {
        var inventory = Inventory(layout, source);
        return (inventory.Sum(relative => new FileInfo(Path.Combine(source, relative)).Length), inventory.Count);
    }

    /// <summary>
    /// What is copied, as paths relative to the catalogue: its id, the
    /// retention journal if present, every stored file and every entry file.
    /// Temporary files and anything else are not copied. A link anywhere refuses the move.
    /// </summary>
    internal static IReadOnlyList<string> Inventory(StorageLayout layout, string source)
    {
        if (!StorageFiles.IsPlainFolder(source) || layout.LinkInPath(source))
            throw new StorageMoveException("the saved looks folder is missing or reached through a link");
        var found = new List<string>();
        if (StorageFiles.ReadCatalogueId(source, out _) != StorageReadStatus.Read)
            throw new StorageMoveException("the catalogue id cannot be read");
        found.Add(StorageLayout.CatalogueIdFile);
        var journal = new FileInfo(Path.Combine(source, HumanCatalogueJournal.FileName));
        if (journal.Exists)
        {
            if (StorageFiles.IsLink(journal))
                throw new StorageMoveException("a catalogue file is a link");
            found.Add(HumanCatalogueJournal.FileName);
        }
        var library = Path.Combine(source,"library-v2");
        if (Directory.Exists(library))
        {
            if (!StorageFiles.IsPlainFolder(library) || layout.LinkInPath(library))
                throw new StorageMoveException("the library is linked");
            foreach(var child in new DirectoryInfo(library).EnumerateFileSystemInfos())
            {
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new StorageMoveException("a library item is linked");
                if (child is FileInfo && child.Name == "library.json") found.Add(Path.Combine("library-v2",child.Name));
                else if (child is not DirectoryInfo || child.Name is not ("blobs" or "entries"))
                    throw new StorageMoveException("unresolved library files require review before moving");
            }
        }
        foreach (var (folder, pattern) in new[] { ("blobs", "*.blob"), ("entries", "*.json"),
            (Path.Combine("library-v2","blobs"),"*.blob"), (Path.Combine("library-v2","entries"),"*.json") })
        {
            var path = Path.Combine(source, folder);
            if (!Directory.Exists(path))
                continue;
            if (!StorageFiles.IsPlainFolder(path))
                throw new StorageMoveException("a catalogue folder is a link");
            foreach (var file in Directory.EnumerateFiles(path, pattern).Order(StringComparer.Ordinal))
            {
                if (StorageFiles.IsLink(new FileInfo(file)))
                    throw new StorageMoveException("a catalogue file is a link");
                // Every stored file is named by its SHA-256 (checked against its content after the copy).
                if (Path.GetFileName(folder) == "blobs" && !IsHashName(Path.GetFileNameWithoutExtension(file)))
                    throw new StorageMoveException("a stored file's name is not a hash");
                found.Add(Path.Combine(folder, Path.GetFileName(file)));
            }
        }
        return found;
    }

    private static bool SameListing(HumanCatalogueList source, HumanCatalogueList copy)
    {
        static string Line(HumanCatalogueListing entry) =>
            string.Join('\u001f', entry.Label, entry.ShortId, entry.CapturedUtc.UtcTicks, entry.GamePaths, entry.Files, entry.Bytes, entry.Outside,
                entry.Complete, entry.ProfileBones);
        return source.UnreadableEntries == copy.UnreadableEntries && source.OrphanFiles == copy.OrphanFiles && source.UsedBytes == copy.UsedBytes &&
            source.Entries.Select(Line).SequenceEqual(copy.Entries.Select(Line), StringComparer.Ordinal);
    }

    private static async Task<(long Size, string Hash)> CopyAsync(string from, string to, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, FileOptions.Asynchronous);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                sha.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                total += read;
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
            return (total, Convert.ToHexString(sha.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<(long Size, string Hash)> HashAsync(string file, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                sha.AppendData(buffer, 0, read);
                total += read;
            }
            return (total, Convert.ToHexString(sha.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Reach(string point) => Checkpoint?.Invoke(point);
}

/// <summary>A storage move step that cannot continue. The message names the step, never a path.</summary>
public sealed class StorageMoveException(string message) : Exception(message);
