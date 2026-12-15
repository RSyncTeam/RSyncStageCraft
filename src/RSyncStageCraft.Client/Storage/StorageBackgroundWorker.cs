using System.Buffers;
using System.Security.Cryptography;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Core.Storage;

/// <summary>What one background worker needs from its load. Every member is read again before each file.</summary>
public sealed record StorageWorkerContext(
    StorageLayout Layout,
    StorageCommitRecord Commit,
    IStorageLocks Locks,
    IStorageSlots Slots,
    StorageSlotHold OwnSlot,
    IFileCompression Compression,
    IStorageMoveLease Lease,
    HumanCatalogueProcess Process,
    string SharedHoldFolder)
{
    /// <summary>The "Compress RSC files" setting as it is now (read only when <see cref="Preference"/> is not given).</summary>
    public Func<bool> SettingOn { get; init; } = () => false;

    /// <summary>
    /// The preference authority as it is
    /// now, read before each file and at each poll. While it is unavailable no
    /// new file transformation is admitted, compression or decompression; a
    /// recorded Decompress request and its entries are kept as they are. Null
    /// (tests of earlier rows): <see cref="SettingOn"/> decides, as before.
    /// </summary>
    public Func<StoragePreferenceState>? Preference { get; init; }

    /// <summary>Free bytes on the volume holding a folder; null when unknown.</summary>
    public Func<string, long?> FreeBytes { get; init; } = _ => null;

    /// <summary>True while this game process's retention marker is set (fail closed).</summary>
    public Func<bool> RetentionMarkerSet { get; init; } = () => true;

    public StorageActivityGate Gate { get; init; } = StorageActivityGate.Shared;

    /// <summary>True when this game process holds or keeps the file (its hold sets, held leases, cache leases).</summary>
    public Func<string, bool> IsHeld { get; init; } = StorageHeldFiles.Contains;

    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    /// <summary>Waits between rounds; cancelled at unload.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>
    /// The session's committed file changes
    /// (<see cref="StorageSession.Changes"/>). A worker without one never
    /// suppresses a round (as before).
    /// </summary>
    public Func<long>? Changes { get; init; }

    /// <summary>Monotonic milliseconds, for the safety round (not the wall clock, so a clock change never moves it).</summary>
    public Func<long> MonotonicMilliseconds { get; init; } = () => Environment.TickCount64;
}

/// <summary>
/// Process one file at a time for a ready load. Compress existing files only when enabled. Decompression
/// requires an explicit request. Recover interrupted file entries independently of the preference.
/// <para>Require ownership of the committed root, catalogue ID and generation. Block on moves, copies,
/// redirects, possible retention, foreground activity or another occupied slot. Hold the maintenance byte.
/// Only hash verification may proceed through a hash stop.</para>
/// <para>Never rewrite, delete or touch held files. Stop between files so a native call can finish. The
/// process lease <c>rsc-compress-1</c> carries a per-load worker ID to prevent overlap after reload.</para>
/// </summary>
public sealed class StorageBackgroundWorker
{
    /// <summary>Three interrupted attempts stop the work, at the start of what would be the fourth.</summary>
    public const int InterruptLimit = 3;

    /// <summary>A busy file is retried at most once every 10 minutes.</summary>
    public static readonly TimeSpan BusyRetry = TimeSpan.FromMinutes(10);

    private const int BufferBytes = 1024 * 1024;
    private static readonly TimeSpan PausedPoll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BlockedPoll = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IdlePoll = TimeSpan.FromSeconds(30);

    /// <summary>
    /// With nothing changed, a full round still runs once this long after the last one ended, for
    /// a change another game process made.
    /// </summary>
    public static readonly TimeSpan SafetyRound = TimeSpan.FromMinutes(30);

    /// <summary>A change seen while a round ran starts the next round after this wait, so several commits become one round.</summary>
    public static readonly TimeSpan Coalesce = TimeSpan.FromSeconds(5);

    private readonly StorageWorkerContext context;
    private readonly string workerId = StorageFiles.NewId();
    private readonly Dictionary<string, DateTime> busyUntil = new(StringComparer.Ordinal);
    private readonly List<Func<StorageLocationState, StorageLocationState?>> unwritten = [];
    private volatile string? dropped;
    private Round? round;
    // The operation and change count the last complete round covered (null: none yet, or not complete), and when it ended.
    private (StorageFileOperation Operation, long Changes)? clean;
    private long cleanEndedMs;
    private CheckRound? check;
    private int started;
    private volatile string? progress;

    public StorageBackgroundWorker(StorageWorkerContext context) => this.context = context ?? throw new ArgumentNullException(nameof(context));

    /// <summary>The status line, for Settings, Storage. Names no path.</summary>
    public string? Progress
    {
        get
        {
            var now = progress;
            var kept = dropped;
            return kept is null || now == kept ? now : now is null ? kept : now + " " + kept;
        }
    }

    /// <summary>Test seam: called with a point name and the file's hash at each step of a file; a throw stops the worker there, as a crash would.</summary>
    internal Action<string, string>? Checkpoint { get; set; }

    /// <summary>The worker's whole life. Never throws for a failed step.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            return;
        var leaseValue = StorageMoveLease.CompressionValue(workerId, context.Process);
        if (StorageMoveLease.HeldByThisProcess(context.Lease, context.Process, out _, out _) || !StorageMoveLease.TryTake(context.Lease, leaseValue))
        {
            progress = "Stored-file work did not start: a worker from an earlier load of this game process is still finishing. Restart the game if this stays.";
            return;
        }
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan wait;
                try
                {
                    wait = Step();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The type only: an exception message may name a path. Nothing was left half-recorded: every record write reads back.
                    progress = $"Stored-file work paused ({exception.GetType().Name}); it tries again shortly.";
                    wait = BlockedPoll;
                }
                if (wait > TimeSpan.Zero)
                {
                    try
                    {
                        await context.Delay(wait, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            StorageMoveLease.Release(context.Lease, leaseValue);
        }
    }

    /// <summary>One decision: at most one file, then how long to wait before the next.</summary>
    internal TimeSpan Step()
    {
        var layout = context.Layout;
        var commit = context.Commit;
        if (Blocked() is { } blocked)
        {
            progress = "Stored-file work is paused: " + blocked + ".";
            return BlockedPoll;
        }
        // An outcome that could not be recorded is written before anything else, so no finished attempt is ever counted as interrupted.
        if (Flush() is { } unrecorded)
        {
            progress = "Stored-file work is paused: " + unrecorded + ".";
            return unrecorded == StorageCompressionStates.Busy ? PausedPoll : BlockedPoll;
        }
        if (StorageCompressionStates.Current(layout) is not { } record)
        {
            progress = "Stored-file work is paused: " + StorageCompressionStates.Unreadable + ".";
            return BlockedPoll;
        }
        var location = record.LocationOrNew(commit.CatalogueId, commit.Root);
        // Admission reads the preference first, before Wanted, so a recorded Decompress does not run while it is
        // unavailable. Only read-only work goes on: an explicit check. Nothing is cancelled (row 15 does not run), no entry is
        // begun (so no interrupt count rises), and an open entry stays open until the preference is available again.
        var preference = context.Preference?.Invoke();
        if (preference is { Available: false })
        {
            if (location.CheckRequested)
                return CheckStep(location);
            if (location.Stop is not null)
                return Stopped(location);
            round = null;
            clean = null;
            progress = "Stored-file work is paused: " + preference.Reason + ".";
            return IdlePoll;
        }
        var wanted = Wanted(record, location, preference);
        // Row 15 and the start of 16a: entries whose operation is no longer requested and that need no hash are cancelled without one.
        if (location.Entries.FirstOrDefault(entry => !entry.Open && !entry.NeedsHash && entry.Operation != StorageFileOperation.None &&
                entry.Operation != wanted) is { } stale)
        {
            if (location.Stop is not null)
                return Stopped(location);
            Record(state => state.WithEntry(stale.Hash, Cancelled(stale), stale.Store));
            return TimeSpan.Zero;
        }
        // "Check stored files" runs with a STOP raised (it skips an interrupt STOP's file); nothing else does.
        if (location.CheckRequested)
            return CheckStep(location);
        if (location.Stop is not null)
            return Stopped(location);
        // Recovery first: an entry open or needing a hash, whatever the setting (4.3). A held file's entry, or one whose file
        // could not be opened a moment ago, waits its turn; the others go on.
        var open = location.Entries.Where(entry => entry.Open || entry.NeedsHash).ToList();
        var now = context.UtcNow();
        var recovering = open.FirstOrDefault(entry => !context.IsHeld(entry.Hash) &&
            !(busyUntil.TryGetValue(entry.Hash, out var until) && until > now));
        if (recovering is not null)
            return WithFile(recovering.Hash, () => Attempt(location, recovering.Hash, recovering.Store, PathOf(recovering.Hash, recovering.Store), wanted, null));
        if (open.Count != 0)
        {
            // Nothing is written while it waits, so a file that stays in use costs one read of the record per poll.
            progress = "Stored-file work is waiting: a file it must finish checking is in use by a drawn appearance or another program.";
            return BlockedPoll;
        }
        if (wanted == StorageFileOperation.None)
        {
            round = null;
            // Turning the setting on again (or a new request) starts a round: nothing is clean across an idle stretch.
            clean = null;
            progress = location.LastResult?.Text;
            return IdlePoll;
        }
        // Last of all (recovery, STOPs, a Check request and the blocked checks came first): no new round while the last
        // complete round covered this operation and every change committed since, until the safety round is due.
        if (round is null && IsClean(wanted))
        {
            progress = location.LastResult?.Text;
            return IdlePoll;
        }
        return RoundStep(location, wanted);
    }

    /// <summary>True while nothing a new round would find has changed since the last complete round of <paramref name="wanted"/>.</summary>
    private bool IsClean(StorageFileOperation wanted) =>
        context.Changes is { } changes && clean is { } covered && covered.Operation == wanted && covered.Changes == changes() &&
        context.MonotonicMilliseconds() - cleanEndedMs < (long)SafetyRound.TotalMilliseconds;

    /// <summary>
    /// The operation the location asks for now: "Decompress stored files"
    /// while it is requested (it turned the setting off first), otherwise
    /// compression while "Compress RSC files" is on and D-A's one-time
    /// confirmation stands. A recorded Decompress
    /// request admits no file while the available preference reads On (it is
    /// older than that On, whose application withdraws it); a native call
    /// already admitted finishes as before.
    /// </summary>
    private StorageFileOperation Wanted(StorageCompressionStateRecord record, StorageLocationState location, StoragePreferenceState? preference) =>
        location.Wanted == StorageWorkMode.Decompress && preference is not { On: true } ? StorageFileOperation.Decompress
        : (preference?.On ?? context.SettingOn()) && record.ExistingFilesConfirmed ? StorageFileOperation.Compress
        : StorageFileOperation.None;

    /// <summary>Why no work may run at all now; null when it may.</summary>
    private string? Blocked()
    {
        var layout = context.Layout;
        var commit = context.Commit;
        if (File.Exists(layout.PendingPath) || Directory.Exists(layout.PendingPath) || File.Exists(layout.JournalPath) || Directory.Exists(layout.JournalPath))
            return "a copy of saved looks is pending or running";
        if (File.Exists(layout.RedirectPath) || Directory.Exists(layout.RedirectPath))
            return "a data root change is pending (it takes effect at the next reload)";
        if (StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? now) != StorageReadStatus.Read || now!.CatalogueId != commit.CatalogueId ||
            now.Generation != commit.Generation || !StorageLayout.SameRoot(now.Root, commit.Root))
            return "the storage location changed since this load began (reload the plugin)";
        return StorageWork.RetentionPause(layout, commit, context.Process, context.SharedHoldFolder, context.RetentionMarkerSet);
    }

    private TimeSpan Stopped(StorageLocationState location)
    {
        progress = location.Stop!.Text;
        return IdlePoll;
    }

    /// <summary>A round over the files in RSC's folders, one file per step.</summary>
    private TimeSpan RoundStep(StorageLocationState location, StorageFileOperation wanted)
    {
        if (round is null || round.Operation != wanted)
        {
            // The change count this round covers is read before the files are listed, so a file committed during the
            // listing or the round is never counted as covered.
            clean = null;
            var coveredChanges = context.Changes?.Invoke() ?? 0;
            IReadOnlyList<StorageCompressionFile> files;
            try
            {
                files = InScope(StorageCompressionScope.List(context.Layout, context.Commit.Root).Files, wanted == StorageFileOperation.Decompress);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RaiseStop(StorageStopKind.Listing, null, false,
                    $"STOP: the stored files could not be listed ({exception.GetType().Name}). Nothing was changed. Run \"Check stored files\" once the folders are readable.");
                // Never listed again at once (also when the STOP itself could not be recorded).
                return BlockedPoll;
            }
            round = new Round(wanted, files, coveredChanges);
        }
        var now = context.UtcNow();
        while (round.Next < round.Files.Count)
        {
            var file = round.Files[round.Next];
            if (context.IsHeld(file.Hash) || busyUntil.TryGetValue(file.Hash, out var until) && until > now)
            {
                round.Busy++;
                round.Next++;
                continue;
            }
            if (!File.Exists(file.Path))
            {
                round.Next++;
                continue;
            }
            progress = Status(wanted, round, location);
            var counting = round;
            return WithFile(file.Hash, () => Attempt(location, file.Hash, IsStore(file.Path), file.Path, wanted, counting));
        }
        // A complete round with nothing in use is clean at the change count it covered, unless a change arrived while it
        // ran: then the next round starts after the short coalescing wait instead of the idle wait.
        var changedSince = context.Changes is { } changes && changes() != round.CoveredChanges;
        if (wanted == StorageFileOperation.Decompress && round.Busy == 0 && !changedSince)
        {
            // End decompression by withdrawing the request once all files are done. Withdraw it only when the round
            // covered every change recorded so far. A concurrent change keeps the request active so that the
            // next round lists the files again after the coalescing delay. The decision to withdraw is made and
            // written while this worker holds its gate turn, which is taken only when no foreground step is in or waiting:
            // every writer already admitted (a cache publish or a store import publishes and counts inside its gate entry) has
            // published and counted its file, and none can start until the turn is released. Without the turn, or when the
            // withdrawal cannot be written now, the round stays complete and its end is tried again; nothing is deferred.
            using (var turn = context.Gate.TryTakeFile())
            {
                if (turn is null)
                {
                    progress = "Stored-file work is paused while appearances are in use.";
                    return PausedPoll;
                }
                Checkpoint?.Invoke("round-end", string.Empty);
                if (context.Changes is { } counted && counted() != round.CoveredChanges)
                {
                    changedSince = true;
                }
                else if (Change(state => state.Wanted == StorageWorkMode.Decompress ? state with { Wanted = StorageWorkMode.None } : null) is { } failure)
                {
                    if (Retryable(failure))
                    {
                        progress = "Stored-file work is paused: " + failure + ".";
                        return PausedPoll;
                    }
                    Dropped(failure, "the decompression request was left as it was");
                }
            }
        }
        // Every file reached: one result write, then idle until something changes. Busy files are tried again after their wait.
        var text = round.Busy == 0
            ? $"Done: {round.Done} file(s) {(wanted == StorageFileOperation.Compress ? "compressed" : "decompressed")}, {round.Already} already so."
            : $"Done, {round.Busy} file(s) in use, retried later. {round.Done} file(s) changed, {round.Already} already so.";
        var result = new StorageWorkResult(round.Files.Count, round.Done, round.Already, round.Busy, round.Logical, round.OnDisk, now.Ticks, text);
        var finished = round;
        round = null;
        if (finished.Files.Count > 0 || location.LastResult is null)
            Record(state => state with { LastResult = result });
        progress = text;
        if (finished.Busy == 0 && !changedSince)
        {
            clean = (wanted, finished.CoveredChanges);
            cleanEndedMs = context.MonotonicMilliseconds();
        }
        return finished.Busy != 0 ? BusyRetry : changedSince ? Coalesce : IdlePoll;
    }

    /// <summary>
    /// Files in RSC's own folders only (4.1): never one in a user's, uncertain
    /// or unrecorded folder. <paramref name="decompression"/> (and recovery)
    /// also covers RSC's folders that were cleared when the setting was turned off.
    /// </summary>
    private IReadOnlyList<StorageCompressionFile> InScope(IReadOnlyList<StorageCompressionFile> files, bool decompression)
    {
        var owned = StorageCompressionLocations.RscFolders(context.Layout, context.Commit.CatalogueId, context.Commit.Root, decompression).ToHashSet(StringComparer.Ordinal);
        return files.Where(file => FolderName(file.Path) is { } name && owned.Contains(name)).ToList();
    }

    /// <summary>The folder record's name for a scope file's folder.</summary>
    private string? FolderName(string path)
    {
        var folder = Path.GetDirectoryName(path);
        if (folder is null)
            return null;
        var root = context.Commit.Root;
        if (string.Equals(folder, StorageCompressionFolders.PathOf(context.Layout, root, StorageCompressionFolders.CatalogueBlobs), StringComparison.OrdinalIgnoreCase))
            return StorageCompressionFolders.CatalogueBlobs;
        var shard = StorageCompressionFolders.ShardPrefix + Path.GetFileName(folder);
        return StorageCompressionFolders.IsName(shard) &&
            string.Equals(folder, StorageCompressionFolders.PathOf(context.Layout, root, shard), StringComparison.OrdinalIgnoreCase)
            ? shard
            : null;
    }

    /// <summary>The path of one copy of a hash at this location: the saved looks' file (<paramref name="store"/>) or the download cache's.</summary>
    private string PathOf(string hash, bool store) => store
        ? Path.Combine(context.Layout.Catalogue(context.Commit.Root), StorageCompressionScope.StoreBlobs, hash + StorageCompressionScope.StoreBlobExtension)
        : Path.Combine(context.Layout.Cache(context.Commit.Root), StorageCompressionScope.CacheFormat, StorageCompressionScope.CacheBlobs, hash[..2], hash);

    /// <summary>True when a scope file is the saved looks' copy rather than the download cache's.</summary>
    private bool IsStore(string path) =>
        string.Equals(Path.GetDirectoryName(path), StorageCompressionFolders.PathOf(context.Layout, context.Commit.Root, StorageCompressionFolders.CatalogueBlobs),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The gate, the maintenance byte and the slot check around one file
    /// (4.5, 4.6): taken in that order, released after the file is closed.
    /// A file this process holds is never touched.
    /// </summary>
    private TimeSpan WithFile(string hash, Func<TimeSpan> work)
    {
        if (context.IsHeld(hash))
        {
            busyUntil[hash] = context.UtcNow() + BusyRetry;
            progress = "Stored-file work is waiting: a file it needs is in use by a drawn appearance.";
            return PausedPoll;
        }
        if (context.Gate.ForegroundActive)
        {
            progress = "Stored-file work is paused while appearances are in use.";
            return PausedPoll;
        }
        using var maintenance = context.Slots.TryMaintenance();
        if (maintenance is null)
        {
            progress = "Stored-file work is paused: another game process is checking stored files.";
            return BlockedPoll;
        }
        if (context.Slots.OtherSlotsInUse(context.OwnSlot.Slot))
        {
            progress = "Stored-file work is paused while another game client (or a load that kept files) uses the storage; it continues when only one is left.";
            return BlockedPoll;
        }
        using var turn = context.Gate.TryTakeFile();
        if (turn is null)
        {
            progress = "Stored-file work is paused while appearances are in use.";
            return PausedPoll;
        }
        // Checked again now that no foreground step can start: a lease taken in between is respected.
        if (context.IsHeld(hash))
        {
            busyUntil[hash] = context.UtcNow() + BusyRetry;
            progress = "Stored-file work is waiting: a file it needs is in use by a drawn appearance.";
            return PausedPoll;
        }
        return work();
    }

    /// <summary>
    /// One attempt on one file (4.3), with the gate, the maintenance byte and
    /// no other slot held. <paramref name="counting"/> is the round the file
    /// belongs to (null for a recovery): there, a file with no entry is first
    /// probed read-only and skipped if already in the wanted state.
    /// </summary>
    private TimeSpan Attempt(StorageLocationState seen, string hash, bool store, string path, StorageFileOperation wanted, Round? counting)
    {
        var compression = context.Compression;
        var known = seen.Entry(hash, store);
        if (counting is not null && known is null)
        {
            // Step 1: a read-only probe; a file already in the wanted state is skipped without a write handle.
            var opened = compression.Open(path, write: false, out var reader);
            using (reader)
            {
                if (opened == CompressionOpen.Busy)
                    return Busy(hash, counting);
                if (opened != CompressionOpen.Opened || reader is null)
                {
                    counting?.Skip();
                    return TimeSpan.Zero;
                }
                if (reader.IsCompressed() == (wanted == StorageFileOperation.Compress))
                {
                    counting?.AlreadySo();
                    return TimeSpan.Zero;
                }
            }
        }

        // Step 2: begin the attempt. If the entry was left open, that attempt was interrupted: it is counted first.
        StorageFileEntry? begun = null;
        var stopped = false;
        var gone = false;
        var wasOpen = false;
        var refusal = Change(state =>
        {
            if (state.Stop is not null)
                return null;
            var entry = state.Entry(hash, store);
            wasOpen = entry is { Open: true };
            var interrupted = entry is { Open: true } ? entry.Interrupted + 1 : entry?.Interrupted ?? 0;
            var operation = wanted != StorageFileOperation.None ? wanted : entry?.Operation ?? StorageFileOperation.None;
            begun = new StorageFileEntry(hash, operation, true, entry?.NeedsHash ?? false, Math.Min(interrupted, InterruptLimit), store);
            if (!File.Exists(path))
            {
                // Rows 16 and 16a: a file that is gone is removed with its crash history; never an interrupt STOP, whatever its count.
                gone = true;
                return entry is null ? null : state.WithEntry(hash, null, store);
            }
            if (interrupted >= InterruptLimit)
            {
                // Rows 8 and 14: the interrupt STOP instead of the fourth attempt; the file is not opened or hashed.
                stopped = true;
                return state.WithEntry(hash, begun) with { Stop = Stop(StorageStopKind.Interrupt, hash,
                    $"STOP: stored file {Short(hash)} interrupts the work (three attempts ended with no known outcome). It was not opened again. " +
                    "Remove the saved looks that use it, or reset it, in Settings, Storage.") };
            }
            return state.WithEntry(hash, begun);
        });
        if (refusal is not null)
        {
            // Row 17: a start that cannot work writes nothing. A refusal that will not clear by itself is not retried on this file soon.
            if (refusal != StorageCompressionStates.Busy)
                busyUntil[hash] = context.UtcNow() + BusyRetry;
            progress = "Stored-file work is paused: " + refusal + ".";
            return refusal == StorageCompressionStates.Busy ? PausedPoll : BlockedPoll;
        }
        if (gone)
        {
            counting?.Skip();
            return TimeSpan.Zero;
        }
        if (stopped || begun is null)
            return TimeSpan.Zero;
        var recovering = known is not null && (known.Open || known.NeedsHash);
        Checkpoint?.Invoke("begun", hash);

        // A file that went between the begin and the open: removed as in row 16.
        if (!File.Exists(path))
        {
            Record(state => state.WithEntry(hash, null, store));
            counting?.Skip();
            return TimeSpan.Zero;
        }

        // Step 3: one handle with no sharing.
        var state0 = compression.Open(path, write: true, out var handle);
        if (state0 != CompressionOpen.Opened || handle is null)
        {
            handle?.Dispose();
            // An interrupted attempt's file may have changed: it still needs its hash before anything else (row 11), never "complete".
            EndOrderly(hash, store, needsHash: begun.NeedsHash || wasOpen);
            if (state0 == CompressionOpen.Busy)
                return Busy(hash, counting);
            if (counting is null)
            {
                // Row 16: a file that went just before the open is removed with its history, never stopped.
                if (!File.Exists(path))
                {
                    Record(state => state.WithEntry(hash, null, store));
                    return TimeSpan.Zero;
                }
                // A recovery whose file cannot be opened at all (replaced by a link or a folder, or unreadable) cannot be verified:
                // a hash STOP names it, kept as found, rather than a silent retry every busy wait. The busy wait is set too, so the
                // file is never tried again at once even if the STOP could not be recorded.
                busyUntil[hash] = context.UtcNow() + BusyRetry;
                RaiseStop(StorageStopKind.Hash, hash, store,
                    $"STOP: stored file {Short(hash)} could not be opened to verify it after an unfinished change ({state0}). It was kept as found; " +
                    "nothing more was changed. If it can be read again, \"Check stored files\" clears this STOP; if it was replaced by a link or a " +
                    "folder, remove the saved looks that use it.",
                    entry => entry with { Open = false, NeedsHash = true });
                return TimeSpan.Zero;
            }
            counting.Skip();
            return TimeSpan.Zero;
        }
        long? fileOnDisk;
        long length;
        bool changed;
        using (handle)
        {
            if (recovering)
            {
                // Recovery: hash first through this handle (a read only).
                var recovered = Hash(handle);
                Checkpoint?.Invoke("recovered", hash);
                if (!string.Equals(recovered, hash, StringComparison.Ordinal))
                {
                    // Rows 10 and 13.
                    RaiseStop(StorageStopKind.Hash, hash, store, recovered is null
                        ? $"STOP: stored file {Short(hash)} could not be read back on recovery. It was kept as found; nothing more was changed."
                        : $"STOP: stored file {Short(hash)} does not match its hash on recovery. It was kept as found, not deleted, rewritten or decompressed.",
                        entry => entry with { Open = false, NeedsHash = true });
                    return TimeSpan.Zero;
                }
                // 4.1: a folder that is no longer RSC's (recorded as the user's, uncertain, or not recorded) is verified only, never changed.
                var owned = InScope([new StorageCompressionFile(path, hash, 0)], decompression: true).Count == 1;
                if (begun.Operation == StorageFileOperation.None || begun.Operation != wanted || !owned)
                {
                    // Rows 12 and 15a: verified, and no longer requested: cancelled.
                    var cancelled = begun with { NeedsHash = false };
                    Record(state => state.WithEntry(hash, Cancelled(cancelled), store));
                    return TimeSpan.Zero;
                }
                // Row 11: continues at step 3 with the entry still open; the count is unchanged.
                begun = begun with { NeedsHash = false };
            }
            var target = begun.Operation == StorageFileOperation.Compress;
            if (handle.IsCompressed() == target)
            {
                // Already in the wanted state through this handle: nothing to change (verified on recovery, or untouched).
                fileOnDisk = handle.OnDiskBytes();
                length = SafeLength(path);
                changed = false;
            }
            else
            {
                if (!target)
                {
                    // 4.3: before decompressing a file, free space must cover its growth plus the margin.
                    length = SafeLength(path);
                    var growth = Math.Max(0, length - (handle.OnDiskBytes() ?? 0));
                    var margin = Math.Max(StorageStartupResolver.MinimumMarginBytes, (counting?.LogicalTotal ?? length) / 20);
                    var free = context.FreeBytes(Path.GetDirectoryName(path)!);
                    if (free is null || free.Value < growth + margin)
                    {
                        EndOrderly(hash, store, needsHash: false);
                        Busy(hash, counting);
                        progress = "Decompression is paused: not enough free space. It continues at a later idle moment.";
                        return BusyRetry;
                    }
                }
                DateTime written;
                try
                {
                    written = handle.LastWriteTimeUtc;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    EndOrderly(hash, store, needsHash: false);
                    RaiseStop(StorageStopKind.Hash, hash, store, $"STOP: stored file {Short(hash)}'s time could not be read ({exception.GetType().Name}). It was kept as found.");
                    return TimeSpan.Zero;
                }
                // Step 4.
                var call = handle.Set(target);
                Checkpoint?.Invoke("set", hash);
                if (call == CompressionCall.DiskFull)
                {
                    // Row 3a: an orderly end after the change began; the file is hashed before the next change.
                    EndOrderly(hash, store, needsHash: true);
                    Busy(hash, counting);
                    progress = "Stored-file work is paused: the disk is full. It continues at a later idle moment.";
                    return BusyRetry;
                }
                var after = Hash(handle);
                Checkpoint?.Invoke("hashed", hash);
                if (after is null || !string.Equals(after, hash, StringComparison.Ordinal))
                {
                    RaiseStop(StorageStopKind.Hash, hash, store, after is null
                        ? $"STOP: stored file {Short(hash)} could not be read back after the change. It was kept as found; nothing more was changed."
                        : $"STOP: stored file {Short(hash)} does not match its hash after the change. It was kept as found, not deleted, rewritten or decompressed.",
                        entry => entry with { Open = false, NeedsHash = true });
                    return TimeSpan.Zero;
                }
                try
                {
                    if (handle.LastWriteTimeUtc != written)
                        handle.LastWriteTimeUtc = written;
                    Checkpoint?.Invoke("restored", hash);
                    fileOnDisk = handle.OnDiskBytes();
                    length = SafeLength(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    RaiseStop(StorageStopKind.Hash, hash, store, $"STOP: stored file {Short(hash)}'s time or size could not be read ({exception.GetType().Name}). It was kept as found.",
                        entry => entry with { Open = false, NeedsHash = true });
                    return TimeSpan.Zero;
                }
                if (call == CompressionCall.Failed)
                {
                    // Its state could not be set; it verified unchanged. Retried later, like a busy file.
                    EndOrderly(hash, store, needsHash: false);
                    return Busy(hash, counting);
                }
                changed = true;
            }
        }
        Checkpoint?.Invoke("closed", hash);
        // Step 5 (row 2): complete and verified; the entry is removed.
        Record(state => state.WithEntry(hash, null, store));
        busyUntil.Remove(hash);
        counting?.Completed(changed, length, fileOnDisk ?? length);
        return TimeSpan.Zero;
    }

    /// <summary>"Check stored files": every file hashed with read sharing, one per step, skipping held files and an interrupt STOP's file.</summary>
    private TimeSpan CheckStep(StorageLocationState location)
    {
        if (check is null)
        {
            try
            {
                check = new CheckRound(StorageCompressionScope.List(context.Layout, context.Commit.Root).Files);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The check itself could not list the files: it ends, and any STOP stays.
                var failed = $"The check could not list the stored files ({exception.GetType().Name}); nothing was changed.";
                Record(state => state with { CheckRequested = false, LastCheck = new StorageWorkResult(0, 0, 0, 0, 0, 0, context.UtcNow().Ticks, failed) });
                progress = failed;
                return TimeSpan.Zero;
            }
        }
        var current = check;
        var skip = location.Stop is { Kind: StorageStopKind.Interrupt, Hash: { } interrupting } ? interrupting : null;
        while (current.Next < current.Files.Count)
        {
            var file = current.Files[current.Next];
            if (file.Hash == skip || context.IsHeld(file.Hash))
            {
                current.Skipped++;
                current.Next++;
                continue;
            }
            progress = $"Checking stored files: {current.Next} of {current.Files.Count}.";
            return WithFile(file.Hash, () =>
            {
                current.Next++;
                var opened = context.Compression.Open(file.Path, write: false, out var reader);
                using (reader)
                {
                    if (opened != CompressionOpen.Opened || reader is null)
                    {
                        current.Skipped++;
                        return TimeSpan.Zero;
                    }
                    var hash = Hash(reader);
                    Checkpoint?.Invoke("checked", file.Hash);
                    if (hash is null || !string.Equals(hash, file.Hash, StringComparison.Ordinal))
                        current.Mismatched.Add(file.Hash);
                    else
                        current.Matched++;
                    current.Logical += file.Length;
                    current.OnDisk += reader.OnDiskBytes() ?? file.Length;
                }
                return TimeSpan.Zero;
            });
        }
        var finished = current;
        check = null;
        var now = context.UtcNow().Ticks;
        string text;
        if (finished.Mismatched.Count != 0)
        {
            var first = finished.Mismatched[0];
            text = $"The check found {finished.Mismatched.Count} file(s) that do not match their hash; they were kept as found.";
            // An interrupt STOP already raised is kept (its D-E choice stays offered); the check's result is recorded with it.
            RaiseStop(StorageStopKind.Hash, first, false,
                $"STOP: stored file {Short(first)} does not match its hash (found by \"Check stored files\"). It was kept as found, not deleted or rewritten.",
                null, state => state with { CheckRequested = false, LastCheck = new StorageWorkResult(finished.Files.Count, 0, finished.Matched, finished.Skipped,
                    finished.Logical, finished.OnDisk, now, text) });
        }
        else
        {
            text = finished.Skipped == 0
                ? $"Every stored file matched its hash ({finished.Matched} file(s))."
                : $"{finished.Matched} file(s) matched their hash; {finished.Skipped} in use or skipped were not read.";
            Record(state =>
            {
                var result = new StorageWorkResult(finished.Files.Count, 0, finished.Matched, finished.Skipped, finished.Logical, finished.OnDisk, now, text);
                // 4.7: a hash or listing STOP is cleared only by a check that read every file and found each matching; an interrupt STOP never is.
                var clear = state.Stop is { Kind: not StorageStopKind.Interrupt } && finished.Skipped == 0;
                return state with { CheckRequested = false, LastCheck = result, Stop = clear ? null : state.Stop };
            });
            // Every file was read and matched: none needs its busy wait any more, so recovery can continue at once.
            if (finished.Skipped == 0)
                busyUntil.Clear();
        }
        progress = text;
        return TimeSpan.Zero;
    }

    private TimeSpan Busy(string hash, Round? counting)
    {
        busyUntil[hash] = context.UtcNow() + BusyRetry;
        counting?.InUse();
        return TimeSpan.Zero;
    }

    /// <summary>Rows 3 and 3a: an orderly end; the count is unchanged.</summary>
    private void EndOrderly(string hash, bool store, bool needsHash) =>
        Record(state => state.Entry(hash, store) is { } entry ? state.WithEntry(hash, entry with { Open = false, NeedsHash = entry.NeedsHash || needsHash }) : null);

    /// <summary>Cancelling: operation none and not open; removed when it has no crash history.</summary>
    private static StorageFileEntry? Cancelled(StorageFileEntry entry) =>
        entry.Interrupted == 0 ? null : entry with { Operation = StorageFileOperation.None, Open = false };

    private void RaiseStop(StorageStopKind kind, string? hash, bool store, string text, Func<StorageFileEntry, StorageFileEntry>? entryChange = null,
        Func<StorageLocationState, StorageLocationState>? also = null)
    {
        var stop = Stop(kind, hash, text);
        var kept = Record(state =>
        {
            // An interrupt STOP is never replaced by another STOP: it is cleared only by D-E or the owner's reset.
            var next = state.Stop is { Kind: StorageStopKind.Interrupt } ? state : state with { Stop = stop };
            if (hash is not null && entryChange is not null && next.Entry(hash, store) is { } entry)
                next = next.WithEntry(hash, entryChange(entry));
            return also is null ? next : also(next);
        }, (hash is null ? "a STOP was raised" : $"a STOP for stored file {Short(hash)} was raised") +
            " but could not be recorded, so it is not in force; the file's entry was left as it was, so its next attempt checks it first");
        round = null;
        // A STOP that could not be recorded is not shown as one in force.
        if (kept)
            progress = text;
    }

    private StorageStopMarker Stop(StorageStopKind kind, string? hash, string text)
    {
        IReadOnlyList<string> looks = [];
        var inCache = false;
        if (hash is not null)
        {
            try
            {
                looks = HumanCatalogueStore.UsingReadOnly(context.Layout.Catalogue(context.Commit.Root), hash).Looks.Select(look => look.Label).ToList();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
            inCache = File.Exists(Path.Combine(context.Layout.Cache(context.Commit.Root), StorageCompressionScope.CacheFormat, StorageCompressionScope.CacheBlobs,
                hash[..2], hash));
        }
        return new StorageStopMarker(kind, context.Commit.Generation, hash, looks, inCache, text, context.UtcNow().Ticks);
    }

    /// <summary>
    /// One change to this location's state, under the record lock for that
    /// write only. It never waits: it may run while the worker holds its gate
    /// turn, and a foreground step must wait behind at most one file. Null
    /// when written (or nothing to write). Used for a start, which writes
    /// nothing when it cannot be recorded (row 17).
    /// </summary>
    private string? Change(Func<StorageLocationState, StorageLocationState?> change)
    {
        var commit = context.Commit;
        return StorageCompressionStates.Change(context.Layout, context.Locks, record =>
        {
            var location = record.LocationOrNew(commit.CatalogueId, commit.Root);
            var next = change(location);
            return next is null ? null : record.With(next);
        }, out _);
    }

    /// <summary>
    /// An outcome that must not be lost (an end, a completion, a STOP, a
    /// result): written as <see cref="Change"/>. When the record lock is busy
    /// or the write failed, it is kept in order and written (outside any gate
    /// turn) before this worker does anything else. A refusal that will not
    /// clear by itself (the record's bounds, or a record that cannot be read)
    /// is not kept: it is shown, and the file's entry is left as it is, so
    /// the next start treats it as 4.3 says.
    /// </summary>
    private bool Record(Func<StorageLocationState, StorageLocationState?> change,
        string dropped = "the file's entry was left as it was, so its next attempt checks it first")
    {
        if (unwritten.Count != 0)
        {
            unwritten.Add(change);
            return true;
        }
        var failure = Change(change);
        if (failure is null)
            return true;
        if (Retryable(failure))
        {
            unwritten.Add(change);
            return true;
        }
        Dropped(failure, dropped);
        return false;
    }

    /// <summary>Writes the outcomes kept by <see cref="Record"/>, oldest first. Null when none remains.</summary>
    private string? Flush()
    {
        while (unwritten.Count != 0)
        {
            if (Change(unwritten[0]) is { } failure)
            {
                if (Retryable(failure))
                    return failure;
                // Dropped, as in Record: it would never be written.
                Dropped(failure, "a queued outcome was dropped; any file entry it concerned was left as it was, so that file is checked again before it is changed");
            }
            unwritten.RemoveAt(0);
        }
        return null;
    }

    /// <summary>
    /// Only a refusal by the record's bounds is permanent. An unreadable record
    /// may be a passing sharing violation (antivirus, a backup, the indexer),
    /// so that outcome is kept and written later; a record that stays
    /// unreadable pauses all work anyway.
    /// </summary>
    private static bool Retryable(string failure) => failure != StorageCompressionStates.TooMany;

    /// <summary>A dropped outcome stays shown with the status line for the rest of this load.</summary>
    private void Dropped(string failure, string what)
    {
        dropped = "An outcome could not be recorded (" + failure + "): " + what + ".";
        progress = dropped;
    }

    private string Status(StorageFileOperation wanted, Round current, StorageLocationState location)
    {
        var verb = wanted == StorageFileOperation.Compress ? "Compressing" : "Decompressing";
        var paused = context.Gate.ForegroundActive ? " (paused while appearances are in use)" : string.Empty;
        var busy = current.Busy == 0 ? string.Empty : $"; {current.Busy} file(s) in use, retried later";
        _ = location;
        return $"{verb} existing files: {current.Next} of {current.Files.Count}{paused}{busy}.";
    }

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>SHA-256 through the worker's own handle, with a bounded buffer; null when it cannot be read.</summary>
    internal static string? Hash(ICompressionFile handle)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long offset = 0;
            while (true)
            {
                var read = handle.Read(buffer.AsSpan(0, BufferBytes), offset);
                if (read <= 0)
                    break;
                sha.AppendData(buffer, 0, read);
                offset += read;
            }
            return Convert.ToHexStringLower(sha.GetHashAndReset());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string Short(string hash) => hash[..12];

    private sealed class Round(StorageFileOperation operation, IReadOnlyList<StorageCompressionFile> files, long coveredChanges)
    {
        public StorageFileOperation Operation { get; } = operation;

        /// <summary>The session's change count read before this round listed its files.</summary>
        public long CoveredChanges { get; } = coveredChanges;
        public IReadOnlyList<StorageCompressionFile> Files { get; } = files;
        public long LogicalTotal { get; } = files.Sum(file => file.Length);
        public int Next { get; set; }
        public int Done { get; private set; }
        public int Already { get; private set; }
        public int Busy { get; set; }
        public long Logical { get; private set; }
        public long OnDisk { get; private set; }

        public void Skip() => Next++;

        public void InUse()
        {
            Busy++;
            Next++;
        }

        public void AlreadySo()
        {
            Already++;
            Next++;
        }

        public void Completed(bool changed, long logical, long onDisk)
        {
            if (changed)
                Done++;
            else
                Already++;
            Logical += logical;
            OnDisk += onDisk;
            Next++;
        }
    }

    private sealed class CheckRound(IReadOnlyList<StorageCompressionFile> files)
    {
        public IReadOnlyList<StorageCompressionFile> Files { get; } = files;
        public int Next { get; set; }
        public int Matched { get; set; }
        public int Skipped { get; set; }
        public long Logical { get; set; }
        public long OnDisk { get; set; }
        public List<string> Mismatched { get; } = [];
    }
}
