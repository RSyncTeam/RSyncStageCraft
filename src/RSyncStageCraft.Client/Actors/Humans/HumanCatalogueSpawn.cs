using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;
using RSyncStageCraft.Core.Diagnostics;

namespace RSyncStageCraft.Core.Actors.Humans;

// A spawn from one local catalogue entry. The entry is
// read and never modified; its stored files are held open for the actor's
// whole life and released last, only once the actor's deletion and the
// temporary collection's removal are both confirmed.

/// <summary>
/// One held lease on a stored file: opened for reading, sharing only reading,
/// re-hashed through this handle, and kept open. Never names its path in text.
/// </summary>
public sealed class HumanCatalogueHold : IDisposable
{
    private readonly IDisposable? owner;

    internal HumanCatalogueHold(string hash, long size, string filePath, FileStream stream)
    {
        Hash = hash;
        Size = size;
        FilePath = filePath;
        Stream = stream;
    }

    /// <summary>
    /// A hold on a verified appearance-cache entry. The cache's held
    /// lease owns the handle: disposing this hold disposes the lease (the
    /// handle is closed, then the entry unpinned), while a detach of
    /// <see cref="Stream"/> leaves both the handle and the pin in place.
    /// </summary>
    internal static HumanCatalogueHold FromCache(AppearanceCacheHeldLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.HeldStream is not { } stream)
            throw new ArgumentException("the lease is no longer held", nameof(lease));
        return new HumanCatalogueHold(lease.Blob.Hash.Value, lease.Blob.Size, lease.Path, stream, lease);
    }

    /// <summary>
    /// A hold on a stored file of the local store that also
    /// keeps one use of the store (<see cref="HumanCatalogueStore.UseAsync"/>):
    /// disposing it closes the handle, then releases the use. A detach of
    /// <see cref="Stream"/> leaves the use in place, as it leaves the handle.
    /// </summary>
    internal static HumanCatalogueHold Stored(string hash, long size, string filePath, FileStream stream, IDisposable use)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(use);
        // Named while held; a detached handle is never disposed, so it stays named until the game exits.
        StorageHeldFiles.Add(hash);
        return new HumanCatalogueHold(hash, size, filePath, stream, new StoredOwner(hash, stream, use));
    }

    /// <summary>Closes the handle, then releases the store use, once.</summary>
    private sealed class StoredOwner(string hash, FileStream stream, IDisposable use) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            try
            {
                stream.Dispose();
            }
            finally
            {
                use.Dispose();
                StorageHeldFiles.Remove(hash);
            }
        }
    }

    private HumanCatalogueHold(string hash, long size, string filePath, FileStream stream, IDisposable owner)
        : this(hash, size, filePath, stream)
    {
        this.owner = owner;
    }

    public string Hash { get; }

    public long Size { get; }

    /// <summary>The stored file's full path: given to Penumbra as a redirect target, never logged.</summary>
    internal string FilePath { get; }

    internal FileStream Stream { get; }

    /// <summary>The 8-character hash used in log lines.</summary>
    public string ShortHash => Hash[..8];

    public void Dispose()
    {
        if (owner is not null)
            owner.Dispose();
        else
            Stream.Dispose();
    }

    /// <summary>Never the path.</summary>
    public override string ToString() => $"held file {ShortHash}";
}

/// <summary>The game process, as the retention journal records it: its id and its start time (UTC ticks).</summary>
public readonly record struct HumanCatalogueProcess(int Id, long StartTicksUtc);

public enum HumanCatalogueJournalState
{
    None,

    /// <summary>Clear another process's journal only after confirming its process ID is absent.</summary>
    Cleared,

    /// <summary>A journal of this game process: HV-5 spawn and capture are refused until the game restarts.</summary>
    SameProcess,

    /// <summary>A journal that could not be read or cleared: refused as for <see cref="SameProcess"/> (fail closed).</summary>
    Unreadable,

    /// <summary>
    /// A journal of another game process whose process id is present, or
    /// whose status cannot be established: kept byte-identical and refused as
    /// for <see cref="SameProcess"/>. A reused process id refuses too (the
    /// disclosed limitation), until no process has that id.
    /// </summary>
    Foreign,
}

public enum ProcessPresence
{
    /// <summary>Positively absent: no process has this id.</summary>
    Absent,

    /// <summary>A process (or a process object) has this id, or access to it was denied.</summary>
    Present,

    /// <summary>Not established (an invalid id, an unexpected error or an exception).</summary>
    Unknown,
}

/// <summary>The process-presence query (production: the plugin's native class).</summary>
public interface IProcessPresence
{
    ProcessPresence Query(int processId);
}

/// <summary>
/// Deletes a file only if its bytes are still <paramref name="expected"/>,
/// through one handle that no other opener can write or replace while it is
/// open (production: the plugin's native class).
/// </summary>
public interface IGuardedFileDelete
{
    bool DeleteIfUnchanged(string file, byte[] expected);
}

/// <summary>
/// How a load may clear a retention journal of another game process.
/// Only a positively absent, valid process id permits it, through the guarded
/// delete. File timestamps and process start times are never evidence.
/// </summary>
public sealed record HumanCatalogueJournalCleanup(IProcessPresence Presence, IGuardedFileDelete Delete)
{
    /// <summary>Never clears: every foreign journal is kept and refuses (fail closed).</summary>
    public static HumanCatalogueJournalCleanup Never { get; } = new(new UnknownPresence(), new NoDelete());

    private sealed class UnknownPresence : IProcessPresence
    {
        public ProcessPresence Query(int processId) => ProcessPresence.Unknown;
    }

    private sealed class NoDelete : IGuardedFileDelete
    {
        public bool DeleteIfUnchanged(string file, byte[] expected) => false;
    }
}

/// <summary>
/// The retention journal, <c>retained.json</c> in the catalogue folder: the
/// hashes of stored files whose holds outlived a failed or unconfirmed step,
/// and the game process's id and start time. No path, name or label. Written
/// atomically (a temporary file, flushed, then renamed over the journal).
/// </summary>
public static class HumanCatalogueJournal
{
    public const string FileName = "retained.json";

    private const string Format = "hv5-retained-1";
    private const int MaximumBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    };

    private sealed record JournalFile(string Format, int ProcessId, long ProcessStartTicksUtc, IReadOnlyList<string> Blobs);

    /// <summary>True when the journal now lists exactly <paramref name="hashes"/> for <paramref name="process"/>.</summary>
    public static bool TryWrite(string root, HumanCatalogueProcess process, IEnumerable<string> hashes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(hashes);
        var listed = hashes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (listed.Any(hash => !ContentHash.TryParse(hash, out _)))
            return false;
        var final = Path.Combine(root, FileName);
        var temporary = Path.Combine(root, $"{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(root);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new JournalFile(Format, process.Id, process.StartTicksUtc, listed), Options);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, final, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return false;
        }
    }

    /// <summary>
    /// At load, read only: no journal; a journal of this game process; a
    /// journal of another (<see cref="HumanCatalogueJournalState.Foreign"/>,
    /// with its recorded process id in <paramref name="ownerId"/> and its bytes
    /// in <paramref name="bytes"/>); or one that cannot be read. Nothing is
    /// deleted or rewritten. <paramref name="listed"/> is the number of hashes a readable journal lists.
    /// </summary>
    public static HumanCatalogueJournalState Probe(string root, HumanCatalogueProcess process, out int listed, out int ownerId, out byte[]? bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        listed = 0;
        ownerId = 0;
        bytes = null;
        var file = Path.Combine(root, FileName);
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists)
                return HumanCatalogueJournalState.None;
            if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is 0 or > MaximumBytes)
                return HumanCatalogueJournalState.Unreadable;
            var read = File.ReadAllBytes(file);
            return Inspect(read, process, out listed, out ownerId, out bytes);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return HumanCatalogueJournalState.Unreadable;
        }
    }

    /// <summary>
    /// What <see cref="Probe"/> decides,
    /// from bytes a caller already read (the scanner reads with full sharing).
    /// </summary>
    public static HumanCatalogueJournalState Inspect(byte[] read, HumanCatalogueProcess process, out int listed, out int ownerId, out byte[]? bytes)
    {
        ArgumentNullException.ThrowIfNull(read);
        listed = 0;
        ownerId = 0;
        bytes = null;
        try
        {
            if (read.Length is 0 or > MaximumBytes)
                return HumanCatalogueJournalState.Unreadable;
            var journal = JsonSerializer.Deserialize<JournalFile>(read, Options);
            if (journal is null || journal.Format != Format || journal.Blobs is null ||
                journal.Blobs.Any(hash => !ContentHash.TryParse(hash, out _)))
                return HumanCatalogueJournalState.Unreadable;
            listed = journal.Blobs.Count;
            if (journal.ProcessId == process.Id && journal.ProcessStartTicksUtc == process.StartTicksUtc)
                return HumanCatalogueJournalState.SameProcess;
            ownerId = journal.ProcessId;
            bytes = read;
            return HumanCatalogueJournalState.Foreign;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return HumanCatalogueJournalState.Unreadable;
        }
    }

    /// <summary>The largest journal read.</summary>
    public const int MaximumJournalBytes = MaximumBytes;

    /// <summary>
    /// At load: as <see cref="Probe"/>, and the retention rule for a journal of another
    /// game process. It is cleared only when its recorded process id is valid
    /// (above 0) and positively absent, by the guarded delete of exactly the
    /// bytes probed (<see cref="HumanCatalogueJournalState.Cleared"/>).
    /// Otherwise it is kept byte-identical (<see cref="HumanCatalogueJournalState.Foreign"/>).
    /// The same-process check (id and start ticks) only decides which journal
    /// is this process's own; it never permits a clear.
    /// </summary>
    public static HumanCatalogueJournalState AtLoad(string root, HumanCatalogueProcess process, HumanCatalogueJournalCleanup cleanup, out int listed) =>
        AtLoad(root, process, cleanup, mayClear: true, out listed);

    /// <summary>
    /// As above, but a stale journal is
    /// cleared only when <paramref name="mayClear"/> is true (a managed root).
    /// At a hands-off root, and for a switch's prospective session, it is only
    /// probed: a foreign journal is kept and refuses, as one whose process is
    /// still present does, until the owner's explicit "Clear the stale
    /// retention record" (<see cref="ClearStale"/>).
    /// </summary>
    public static HumanCatalogueJournalState AtLoad(string root, HumanCatalogueProcess process, HumanCatalogueJournalCleanup cleanup, bool mayClear, out int listed)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        var state = Probe(root, process, out listed, out var ownerId, out var bytes);
        if (!mayClear || state != HumanCatalogueJournalState.Foreign || ownerId <= 0 || bytes is null)
            return state;
        try
        {
            if (cleanup.Presence.Query(ownerId) != ProcessPresence.Absent)
                return HumanCatalogueJournalState.Foreign;
            return cleanup.Delete.DeleteIfUnchanged(Path.Combine(root, FileName), bytes)
                ? HumanCatalogueJournalState.Cleared
                : HumanCatalogueJournalState.Foreign;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return HumanCatalogueJournalState.Foreign;
        }
    }

    /// <summary>
    /// Live data root: true when a foreign journal is there whose recorded
    /// process is positively absent, so "Clear the stale retention record" may
    /// be offered. Reads only.
    /// </summary>
    public static bool IsStale(string root, HumanCatalogueProcess process, HumanCatalogueJournalCleanup cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        if (Probe(root, process, out _, out var ownerId, out var bytes) != HumanCatalogueJournalState.Foreign || ownerId <= 0 || bytes is null)
            return false;
        try
        {
            return cleanup.Presence.Query(ownerId) == ProcessPresence.Absent;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// Live data root: the owner's explicit "Clear the stale retention record".
    /// The same guarded clear a managed load makes: only a foreign journal
    /// whose process is positively absent, and only the exact bytes probed.
    /// </summary>
    public static HumanCatalogueJournalState ClearStale(string root, HumanCatalogueProcess process, HumanCatalogueJournalCleanup cleanup) =>
        AtLoad(root, process, cleanup, mayClear: true, out _);

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Holds leases for the captured files. Thread safe.
/// <list type="bullet">
/// <item><see cref="ReleaseConfirmed"/>: the caller has confirmed both the
/// actor's deletion and the temporary collection's removal; the holds are
/// closed, last.</item>
/// <item><see cref="Retain"/>: either was not confirmed. The journal is
/// written first; then the holds stay open in the retained set, and no new
/// spawn is allowed. Nothing is retried.</item>
/// <item><see cref="DetachAll"/>: unload with holds still held. Each OS
/// handle is detached from its managed owner, so it stays open until the
/// game exits; a detach that fails is reported as "hold lost, file
/// unprotected" with the 8-character hash.</item>
/// </list>
/// There is never a journal-only fallback chosen here (D13: that is the owner's).
/// <para>A set opened by a <see cref="HumanRetentionCoordinator"/> is one
/// human pipeline's own holds. It shares the coordinator's lock, closes only
/// its own handles, and never writes the journal or the marker itself: its
/// <see cref="Retain"/> and <see cref="DetachAll"/> go through the
/// coordinator, which writes the union of every pipeline's retained holds.
/// Its <see cref="Take"/> is also refused while any pipeline's hold is
/// retained (the owner's conservative rule: no new human until unload).</para>
/// </summary>
public sealed class HumanCatalogueHoldSet
{
    private readonly object gate;
    private readonly List<HumanCatalogueHold> active = [];
    private readonly List<HumanCatalogueHold> retained = [];
    private readonly string root;
    private readonly HumanCatalogueProcess process;
    private readonly Action<string> log;
    private readonly string prefix;
    private readonly HumanRetentionCoordinator? coordinator;

    public HumanCatalogueHoldSet(string root, HumanCatalogueProcess process, Action<string> log, string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        gate = new object();
        this.root = root;
        this.process = process;
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
    }

    /// <summary>One pipeline's set, opened by <paramref name="coordinator"/> (see <see cref="HumanRetentionCoordinator.Open"/>).</summary>
    internal HumanCatalogueHoldSet(HumanRetentionCoordinator coordinator, string prefix)
    {
        this.coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        gate = coordinator.Gate;
        root = coordinator.Root;
        process = coordinator.Process;
        log = coordinator.Log;
        this.prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
    }

    /// <summary>Under the coordinator's lock: this pipeline's active holds.</summary>
    internal List<HumanCatalogueHold> ActiveUnsafe => active;

    /// <summary>Under the coordinator's lock: this pipeline's retained holds.</summary>
    internal List<HumanCatalogueHold> RetainedUnsafe => retained;

    /// <summary>Under the coordinator's lock: the pipeline left the host (<see cref="HumanRetentionCoordinator.Retire"/>); no later take.</summary>
    internal bool RetiredUnsafe { get; set; }

    /// <summary>Live data root, under the coordinator's lock: the storage session whose files this set takes (<see cref="HumanRetentionCoordinator.Tag"/>).</summary>
    internal object? TagUnsafe { get; set; }

    /// <summary>Test seam: detaches one handle so that disposal no longer closes it (production: <see cref="DetachHandle"/>).</summary>
    internal Func<FileStream, bool> Detacher { get; set; } = DetachHandle;

    /// <summary>Test seam: the same-process marker (production: <see cref="HumanCatalogueRetentionMarker.TrySet"/>).</summary>
    internal Func<HumanCatalogueProcess, int, bool> MarkerWriter { get; set; } = HumanCatalogueRetentionMarker.TrySet;

    /// <summary>Test seam: the journal write (production: <see cref="HumanCatalogueJournal.TryWrite"/>).</summary>
    internal Func<string, HumanCatalogueProcess, IEnumerable<string>, bool> JournalWriter { get; set; } = HumanCatalogueJournal.TryWrite;

    /// <summary>Holds of the actor that exists or is being spawned.</summary>
    public int Active
    {
        get
        {
            lock (gate)
                return active.Count;
        }
    }

    /// <summary>Holds kept past a failed or unconfirmed step.</summary>
    public int Retained
    {
        get
        {
            lock (gate)
                return retained.Count;
        }
    }

    /// <summary>
    /// Takes the holds of a new spawn. Refused (false) while any hold is active
    /// or retained; for a coordinated set, also while any pipeline's hold
    /// is retained, after the coordinator detached everything at unload, or
    /// once this set was retired.
    /// </summary>
    public bool Take(IReadOnlyList<HumanCatalogueHold> holds)
    {
        ArgumentNullException.ThrowIfNull(holds);
        lock (gate)
        {
            if (active.Count > 0 || retained.Count > 0)
                return false;
            if (coordinator is not null && (RetiredUnsafe || coordinator.RetainedUnsafe() > 0 || coordinator.DetachedUnsafe))
                return false;
            active.AddRange(holds);
            return true;
        }
    }

    /// <summary>Both confirmations hold: the active holds are closed, last.</summary>
    public void ReleaseConfirmed()
    {
        lock (gate)
        {
            if (active.Count == 0)
                return;
            var count = active.Count;
            foreach (var hold in active)
                Close(hold);
            active.Clear();
            coordinator?.Released(this);
            log.Routine(prefix + $"holds released last: {count} file(s), after the actor's deletion and the collection's removal were confirmed.");
        }
    }

    /// <summary>A confirmation is missing: the journal first, then the active holds stay open in the retained set.</summary>
    public void Retain(string why)
    {
        ArgumentNullException.ThrowIfNull(why);
        if (coordinator is not null)
        {
            coordinator.Retain(this, why);
            return;
        }
        lock (gate)
        {
            if (active.Count == 0)
                return;
            var marked = Mark(active.Count + retained.Count);
            var written = Write(active.Concat(retained));
            retained.AddRange(active);
            active.Clear();
            log(prefix + $"holds retained: {retained.Count} file(s) stay open and protected ({why}); retention journal " +
                $"{(written ? "written" : "NOT WRITTEN")}; same-process marker {(marked ? "set" : "NOT SET")}; no HV-5 spawn until unload; " +
                "nothing is retried.");
        }
    }

    /// <summary>
    /// Unload with holds still held: the journal again, then every handle
    /// detached and left open until the game exits. For a coordinated set,
    /// the coordinator's one <see cref="HumanRetentionCoordinator.DetachAll"/>,
    /// which covers every pipeline.
    /// </summary>
    public void DetachAll()
    {
        if (coordinator is not null)
        {
            coordinator.DetachAll();
            return;
        }
        lock (gate)
        {
            var all = retained.Concat(active).ToList();
            if (all.Count == 0)
                return;
            var marked = Mark(all.Count);
            var written = Write(all);
            var kept = 0;
            var lost = new List<string>();
            foreach (var hold in all)
            {
                bool detached;
                try
                {
                    detached = Detacher(hold.Stream);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    detached = false;
                }
                if (detached)
                {
                    kept++;
                    continue;
                }
                lost.Add(hold.ShortHash);
                Close(hold);
            }
            retained.Clear();
            active.Clear();
            // The load's shared storage in-use lock stays with the retained files (only when one was kept).
            if (kept > 0)
                StorageInUseRetention.DetachWithRetained(Detacher, log, prefix);
            log(prefix + $"unload: {kept} held file(s) detached and left open until the game exits; retention journal " +
                $"{(written ? "written" : "NOT WRITTEN")}; same-process marker {(marked ? "set" : "NOT SET")}; " +
                (written || marked ? "the next load in this game process refuses HV-5 spawn and capture."
                    : "NEITHER RECORD WAS KEPT: a reload in this game process would not refuse; restart the game before any HV-5 step."));
            foreach (var hash in lost)
                log(prefix + $"hold lost, file unprotected ({hash}).");
        }
    }

    /// <summary>
    /// Marks the stream's OS handle as no longer owned, so neither disposal
    /// nor finalization closes it: the operating system keeps it open until
    /// the game process exits. False when the handle was already closed.
    /// </summary>
    public static bool DetachHandle(FileStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var handle = stream.SafeFileHandle;
        if (handle.IsInvalid || handle.IsClosed)
            return false;
        handle.SetHandleAsInvalid();
        return handle.IsClosed;
    }

    private bool Mark(int count)
    {
        try
        {
            return MarkerWriter(process, count);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private bool Write(IEnumerable<HumanCatalogueHold> holds)
    {
        try
        {
            return JournalWriter(root, process, holds.Select(hold => hold.Hash).ToList());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    internal static void Close(HumanCatalogueHold hold)
    {
        try
        {
            hold.Dispose();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
    }
}

/// <summary>
/// Keep the spawn's holds until actor cleanup completes.
/// <see cref="Start"/> takes the prepared holds and spawns with the plan;
/// <see cref="Settle"/>, after every step, releases the holds last once the
/// actor is gone, if its deletion and the temporary collection's removal by
/// its receipt were both confirmed, and otherwise retains them (with the
/// journal). Game thread.
/// </summary>
public sealed class HumanCatalogueSpawnSession
{
    private readonly HumanActorBaseline baseline;
    private readonly HumanActorPenumbraStage penumbra;
    private readonly HumanCatalogueHoldSet holds;
    private (int Residue, int Unconfirmed, int CollectionResidue) atSpawn;

    public HumanCatalogueSpawnSession(HumanActorBaseline baseline, HumanActorPenumbraStage penumbra, HumanCatalogueHoldSet holds)
    {
        this.baseline = baseline ?? throw new ArgumentNullException(nameof(baseline));
        this.penumbra = penumbra ?? throw new ArgumentNullException(nameof(penumbra));
        this.holds = holds ?? throw new ArgumentNullException(nameof(holds));
    }

    /// <summary>The spawn whose holds are active, or null.</summary>
    public HumanCatalogueSpawnReady? Current { get; private set; }

    /// <summary>
    /// Takes <paramref name="ready"/>'s holds and spawns with
    /// <paramref name="plan"/>. False, with every hold of
    /// <paramref name="ready"/> closed, when an actor exists or any hold is
    /// active or retained; otherwise the baseline's answer (the holds then
    /// follow <see cref="Settle"/>).
    /// </summary>
    public bool Start(HumanCatalogueSpawnReady ready, HumanActorSpawnPlan plan)
    {
        ArgumentNullException.ThrowIfNull(ready);
        ArgumentNullException.ThrowIfNull(plan);
        if (Current is not null || baseline.LiveCount != 0 || !holds.Take(ready.Holds))
        {
            ready.Abandon();
            return false;
        }
        Current = ready;
        atSpawn = (baseline.Residue, baseline.UnconfirmedDeletions, penumbra.Residue);
        var spawned = baseline.Spawn(plan);
        Settle();
        return spawned;
    }

    /// <summary>
    /// After every step: nothing while the actor exists. Once it is gone, the
    /// holds are released if no new residue and no unconfirmed deletion were
    /// recorded (the actor's deletion is confirmed) and no collection is held
    /// or was left unconfirmed (its removal by receipt answered success);
    /// otherwise they are retained.
    /// </summary>
    public void Settle()
    {
        if (Current is null || baseline.LiveCount != 0)
            return;
        Current = null;
        var actorDeleted = baseline.Residue == atSpawn.Residue && baseline.UnconfirmedDeletions == atSpawn.Unconfirmed;
        var collectionRemoved = !penumbra.Holding && penumbra.Residue == atSpawn.CollectionResidue;
        if (actorDeleted && collectionRemoved && baseline.ProviderCleanupFailed)
            holds.Retain("provider cleanup was not confirmed");
        else if (actorDeleted && collectionRemoved)
            holds.ReleaseConfirmed();
        else
            holds.Retain(!actorDeleted ? "the actor's deletion was not confirmed" : "the collection's removal was not confirmed");
    }

    /// <summary>The package of the spawn in progress, for the Penumbra stage's <see cref="HumanActorPenumbraStage.PackageSource"/>.</summary>
    public (HumanActorPenumbraPackage? Package, string? Meta, string? Refusal) CurrentPackage() =>
        Current is { } spawn ? (spawn.Package, spawn.Entry.Manipulations, null) : (null, null, "no entry is being spawned");
}

/// <summary>What a spawn reads at its start, on the framework thread: the versions now, and S-1 (the player's resolved resources and the mod root).</summary>
public sealed record HumanCatalogueSpawnRead(HumanCatalogueVersions Versions, string? ModDirectory, IReadOnlyList<AppearanceResourceEntry>? PlayerResources)
{
    /// <summary>Never the paths.</summary>
    public override string ToString() => $"spawn read ({PlayerResources?.Count ?? 0} resource entries)";
}

/// <summary>A prepared spawn: the entry, its holds, the package built from them, phase 1's required paths and whether the deformer is packaged.</summary>
public sealed record HumanCatalogueSpawnReady(
    HumanCatalogueEntry Entry,
    IReadOnlyList<HumanCatalogueHold> Holds,
    HumanActorPenumbraPackage Package,
    IReadOnlySet<string> PhaseOneRequired,
    bool Deformer)
{
    /// <summary>Never the paths.</summary>
    public override string ToString() => $"prepared spawn of entry {Entry.ShortId} ({Holds.Count} held file(s))";

    /// <summary>Closes every hold (a spawn that never started).</summary>
    public void Abandon()
    {
        foreach (var hold in Holds)
        {
            try
            {
                hold.Dispose();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
            }
        }
    }
}

/// <summary>
/// Everything a spawn needs before anything is created, off the
/// framework thread:
/// <list type="number">
/// <item>the label, and the one entry with it, read only;</item>
/// <item>Any recorded version that differs from the
/// running game's or a provider's refuses;</item>
/// <item>An entry with its own Customize+ profile refuses the test
/// scale and needs Customize+ loaded;</item>
/// <item>the entry's skeleton summary must be comparable;</item>
/// <item>D3-a and D15: the deformer the player's collection resolves
/// now must have the stored deformer's content hash, or both must have none;
/// otherwise "deformer differs from the current one (GAP-K4)";</item>
/// <item>one held lease per stored file, each re-hashed;</item>
/// <item>the package: each stored game path to its held file, each swap as stored.</item>
/// </list>
/// Any refusal closes every hold taken, and nothing is created.
/// </summary>
public static class HumanCatalogueSpawnPreparation
{
    private const int BufferBytes = 81920;

    public static async Task<(HumanCatalogueSpawnReady? Ready, string? Refusal)> PrepareAsync(
        string? labelText, bool testScale, HumanCatalogueStore store, HumanCatalogueSpawnRead current, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(current);
        if (HumanCatalogueLabel.Normalize(labelText, out var labelRefusal) is not { } label)
            return (null, labelRefusal);
        if (store.FindEntry(label, out var unknown) is not { } entry)
            return (null, "the label is unknown: " + unknown);
        if (VersionMismatch(entry.Versions, current.Versions.Bounded()) is { } stale)
            return (null, stale);
        if (entry.Profile is not null && testScale)
            return (null, "the test scale and the entry's own Customize+ profile are mutually exclusive; spawn it without the test scale");
        if (entry.Profile is not null && current.Versions.CustomizePlus is null)
            return (null, "the entry's Customize+ profile needs Customize+ loaded");
        if (testScale && current.Versions.CustomizePlus is null)
            return (null, "the test scale needs Customize+ loaded");
        if (!HumanCatalogueSkeletonSummary.Comparable(entry.SkeletonSummary))
            return (null, "the entry's skeleton summary cannot be compared");
        if (IdentityRefusal(entry) is { } identity)
            return (null, identity);
        if (await DeformerMismatchAsync(entry, current, cancellationToken).ConfigureAwait(false) is { } deformer)
            return (null, deformer);

        var holds = new List<HumanCatalogueHold>(entry.Blobs.Count);
        var complete = false;
        try
        {
            foreach (var blob in entry.Blobs)
            {
                var (hold, problem) = await store.HoldAsync(blob, cancellationToken).ConfigureAwait(false);
                if (hold is null)
                    return (null, $"a stored file of the entry {problem} ({blob.Hash[..8]}); it was kept as it is, and nothing was created");
                holds.Add(hold);
            }
            var byHash = holds.ToDictionary(hold => hold.Hash, StringComparer.Ordinal);
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int redirects = 0, swaps = 0;
            foreach (var path in entry.Paths)
            {
                if (path.Blob is { } hash)
                {
                    paths.Add(path.GamePath, byHash[hash].FilePath);
                    redirects++;
                }
                else
                {
                    paths.Add(path.GamePath, path.Swap!);
                    swaps++;
                }
            }
            var required = PhaseOneMembers(entry);
            var ready = new HumanCatalogueSpawnReady(entry, holds, new HumanActorPenumbraPackage(paths, redirects, swaps, 0, 0), required,
                entry.Skeleton?.Deformer ?? false);
            complete = true;
            return (ready, null);
        }
        finally
        {
            if (!complete)
            {
                foreach (var hold in holds)
                    hold.Dispose();
            }
        }
    }

    /// <summary>
    /// On the game thread just before the plan is made: the
    /// entry's own profile as the payload, re-checked against its stored hash
    /// and counts; null with no refusal for an entry without a profile, and
    /// null with the refusal when the profile does not check or the test
    /// scale was also asked for.
    /// </summary>
    public static HumanCustomizePlusPayload? ProfilePayload(HumanCatalogueEntry entry, bool testScale, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(entry);
        refusal = null;
        if (entry.Profile is not { } profile)
            return null;
        if (testScale)
            refusal = "the test scale and the entry's own Customize+ profile are mutually exclusive";
        else if (entry.ProfileCounts is not { } counts || entry.ProfileHash is null ||
                 !string.Equals(HumanCatalogueEntry.HashOf(profile), entry.ProfileHash, StringComparison.Ordinal))
            refusal = "the entry's Customize+ profile does not match its stored hash";
        else
            return new HumanCustomizePlusPayload(profile, counts.Describe());
        return null;
    }

    /// <summary>
    /// Phase 1's required redirects, the stored skeleton-group members
    /// the actor loads before Glamourer whatever it wears, once its identity is
    /// the entry's (G8, checked by <see cref="IdentityRefusal"/>): the base partial
    /// skeleton's files and the deformer. Face, hair and gear skeletons are
    /// the saved look's, confirmed in phase 2.
    /// </summary>
    public static IReadOnlySet<string> PhaseOneMembers(HumanCatalogueEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in entry.Skeleton?.Members ?? [])
        {
            if (SkeletonResourcePaths.TryClassify(member, out var path) &&
                (path.Role == SkeletonResourceRole.Deformer || path.Slot == SkeletonPartialSlot.Base))
                required.Add(member);
        }
        return required;
    }

    /// <summary>
    /// HV-6 G8, before any hold: the entry's race, clan and gender must map to
    /// a playable race code with the adult body type 1, and a stored skeleton
    /// group must be for exactly that code. The actor is initialized from this
    /// identity, so phase 1 waits for this group's base skeleton whatever the
    /// receiving player's own race is. Null when it holds; values are small integers only.
    /// </summary>
    public static string? IdentityRefusal(HumanCatalogueEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var identity = FormattableString.Invariant($"race {entry.Race} clan {entry.Tribe} gender {entry.Sex} body {entry.BodyType}");
        if (!AppearanceRaceCodes.TryFromCustomize(entry.Race, entry.Tribe, entry.Sex, out var code) || entry.BodyType != 1)
            return $"the entry's identity ({identity}) is not a playable race, clan, gender and adult body type";
        if (entry.Skeleton is { } group && group.RaceCode != code)
            return FormattableString.Invariant($"the entry's skeleton group is for c{group.RaceCode:D4}, not its identity's c{code:D4} ({identity})");
        return null;
    }

    /// <summary>Null when every recorded version equals the running one (none recorded equals none running); otherwise the refusal.</summary>
    public static string? VersionMismatch(HumanCatalogueVersions recorded, HumanCatalogueVersions now)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(now);
        foreach (var (name, then, running) in new[]
                 {
                     ("game", recorded.Game, now.Game), ("Penumbra", recorded.Penumbra, now.Penumbra),
                     ("Glamourer", recorded.Glamourer, now.Glamourer), ("Customize+", recorded.CustomizePlus, now.CustomizePlus),
                 })
        {
            if (!string.Equals(then, running, StringComparison.Ordinal))
                return $"the recorded {name} version differs ({then ?? "none"} recorded, {running ?? "none"} now); an entry is spawned only with the versions it was captured with";
        }
        return null;
    }

    /// <summary>D3-a and D15: null when the player's current deformer and the stored one have the same content, or neither exists.</summary>
    internal static async Task<string?> DeformerMismatchAsync(HumanCatalogueEntry entry, HumanCatalogueSpawnRead current, CancellationToken cancellationToken)
    {
        const string differs = "deformer differs from the current one (GAP-K4)";
        var stored = entry.Paths.FirstOrDefault(path => path.GamePath == SkeletonResourcePaths.DeformerGamePath)?.Blob;
        if (current.PlayerResources is not { } resources)
            return "the player's resource paths could not be read, so the deformer cannot be compared (GAP-K4)";
        if (resources.Any(resource => resource?.ActualPath is not { Length: > 0 } || resource.GamePaths is null))
            return "the player's resource paths are incomplete, so the deformer cannot be compared (GAP-K4)";
        var actuals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in AppearanceCapturePlanner.CanonicalizeReported(resources))
        {
            if (resource.GamePaths.Any(gamePath => string.Equals(gamePath, SkeletonResourcePaths.DeformerGamePath, StringComparison.OrdinalIgnoreCase)))
                actuals.Add(resource.ActualPath);
        }
        string? playing = null;
        if (actuals.Count > 1)
            return "the player's deformer has more than one source, so it cannot be compared (GAP-K4)";
        if (actuals.Count == 1)
        {
            var actual = actuals.First();
            if (!AppearanceCapturePlanner.IsLocalFile(actual))
            {
                if (!string.Equals(actual, SkeletonResourcePaths.DeformerGamePath, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(actual, SkeletonResourcePaths.ReportedDeformerGamePath, StringComparison.OrdinalIgnoreCase))
                    return "the player's deformer is swapped to another game path, so it cannot be compared (GAP-K4)";
            }
            else
            {
                if (AppearanceCapturePlanner.ContainedFile(current.ModDirectory, actual) is not { } contained)
                    return "the player's deformer is not an existing file inside the mod folder, so it cannot be compared (GAP-K4)";
                playing = await HashAsync(contained, cancellationToken).ConfigureAwait(false);
                if (playing is null)
                    return "the player's deformer could not be read, so it cannot be compared (GAP-K4)";
            }
        }
        return string.Equals(stored, playing, StringComparison.Ordinal) ? null : differs;
    }

    /// <summary>The file's SHA-256 (lower-case hex) within the blob limit, or null.</summary>
    private static async Task<string?> HashAsync(string file, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > AppearanceLimits.MaximumBlobBytes)
                    return null;
                sha.AppendData(buffer, 0, read);
            }
            return total == 0 ? null : Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

/// <summary>
/// Compare the actor's skeleton summary to the stored entry.
/// Normalize both sides the same way as the captured
/// player's: the reader's prefix dropped and the hash of the resource file
/// name removed (it can name a local path), leaving per partial the bone
/// count and the hashes of the bone names, parents and reference pose.
/// Compared exactly; a difference is described as
/// <see cref="HumanPuppetT3Observations.CompareSkeletons"/> describes it
/// (field names only, no values).
/// </summary>
public static class HumanCatalogueSkeletonSummary
{
    /// <summary>One reader's facts (<c>"&lt;who&gt; skeleton …"</c>) as stored lines (<c>"skeleton …: …"</c>).</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<KeyValuePair<string, string>> facts, string who)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentException.ThrowIfNullOrWhiteSpace(who);
        var lead = who + " ";
        return facts.Select(fact => (fact.Key.StartsWith(lead, StringComparison.Ordinal) ? fact.Key[lead.Length..] : fact.Key) + ": " +
            HumanCatalogueEntryCodec.WithoutFileHash(fact.Value)).ToList();
    }

    /// <summary>The reader's value for a partial slot that has no skeleton resource.</summary>
    private const string NoResource = "no resource";

    /// <summary>
    /// True when the summary is exactly the reader's complete shape: the line
    /// <c>skeleton partials: N</c> (N at least one), then one line per slot in
    /// slot order, <c>skeleton 0: bones …</c> for the base slot and, for every
    /// later slot, <c>skeleton i: bones …</c> or exactly
    /// <c>skeleton i: no resource</c> (a slot the game left empty), and
    /// nothing else. A missing, repeated or out-of-order slot, a base slot
    /// with no resource, any other value, or any <c>skeleton: …</c> line (no
    /// draw object, none, unreadable) is not comparable.
    /// </summary>
    public static bool Comparable(IReadOnlyList<string> summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        const string countLead = "skeleton partials: ";
        if (summary.Count < 2 || summary[0] is not { } first || !first.StartsWith(countLead, StringComparison.Ordinal) ||
            Count(first.AsSpan(countLead.Length)) is not { } count || summary.Count != count + 1)
            return false;
        for (var index = 0; index < count; index++)
        {
            var lead = $"skeleton {index}: ";
            if (summary[index + 1] is not { } line || !line.StartsWith(lead, StringComparison.Ordinal))
                return false;
            var value = line.AsSpan(lead.Length);
            if (Bones(value))
                continue;
            if (index == 0 || !value.Equals(NoResource, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>One to four ASCII digits with no leading zero, as a count of at least one; otherwise null.</summary>
    private static int? Count(ReadOnlySpan<char> text)
    {
        if (text.Length is < 1 or > 4 || text[0] == '0')
            return null;
        var count = 0;
        foreach (var character in text)
        {
            if (!char.IsAsciiDigit(character))
                return null;
            count = count * 10 + (character - '0');
        }
        return count;
    }

    /// <summary><c>bones B</c> (B one or more ASCII digits), alone or followed by <c>", "</c> and the hashed fields.</summary>
    private static bool Bones(ReadOnlySpan<char> value)
    {
        const string lead = "bones ";
        if (!value.StartsWith(lead, StringComparison.Ordinal))
            return false;
        var rest = value[lead.Length..];
        var digits = 0;
        while (digits < rest.Length && char.IsAsciiDigit(rest[digits]))
            digits++;
        return digits > 0 && (digits == rest.Length || rest[digits..].StartsWith(", ", StringComparison.Ordinal));
    }

    /// <summary>Null when the actor's lines equal the entry's; otherwise why not.</summary>
    public static string? Mismatch(IReadOnlyList<string> stored, IReadOnlyList<string> actor)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(actor);
        if (stored.SequenceEqual(actor, StringComparer.Ordinal))
            return null;
        return "the actor's skeleton summary differs from the entry's (" +
            HumanPuppetT3Observations.CompareSkeletons(Facts(actor, "puppet"), Facts(stored, "player")).TrimEnd('.') + ")";
    }

    /// <summary>
    /// U-1, phase 1: null when the actor's base partial skeleton (partial 0,
    /// the game's base skeleton) equals the entry's; otherwise why not. The
    /// partial count and the other partials (face, hair, gear) are the saved
    /// look's and are compared whole after Glamourer by <see cref="Mismatch"/>
    /// (SK-2: a difference there with this partial equal is a warning, see <see cref="NonBaseOnly"/>).
    /// </summary>
    public static string? BaseMismatch(IReadOnlyList<string> stored, IReadOnlyList<string> actor)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(actor);
        const string lead = "skeleton 0: ";
        var mine = stored.FirstOrDefault(line => line.StartsWith(lead, StringComparison.Ordinal));
        if (mine is null)
            return "the entry has no base skeleton line";
        var theirs = actor.FirstOrDefault(line => line.StartsWith(lead, StringComparison.Ordinal));
        if (theirs is null)
            return "the actor's base skeleton is not read yet";
        if (string.Equals(mine, theirs, StringComparison.Ordinal))
            return null;
        return "the actor's base skeleton differs from the entry's (" +
            HumanPuppetT3Observations.CompareSkeletons(Facts(["skeleton partials: 1", theirs], "puppet"), Facts(["skeleton partials: 1", mine], "player")).TrimEnd('.') + ")";
    }

    /// <summary>
    /// True only when both summaries are complete (<see cref="Comparable"/>),
    /// their base partial lines are equal and the summaries still differ: the
    /// partial count or a later partial. Anything unread, incomplete or in the
    /// base partial is false, so the difference halts as before.
    /// </summary>
    public static bool NonBaseOnly(IReadOnlyList<string> stored, IReadOnlyList<string> actor)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(actor);
        return Comparable(stored) && Comparable(actor) && BaseMismatch(stored, actor) is null &&
            !stored.SequenceEqual(actor, StringComparer.Ordinal);
    }

    private static List<KeyValuePair<string, string>> Facts(IReadOnlyList<string> lines, string who) =>
        lines.Select(line =>
        {
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            return colon < 0 ? new KeyValuePair<string, string>(who + " " + line, string.Empty)
                : new KeyValuePair<string, string>(who + " " + line[..colon], line[(colon + 2)..]);
        }).ToList();
}
/// <summary>
/// The deformer comparison of the preparation, again, between
/// the Glamourer apply and the show. <see cref="Begin"/> (game thread) reads
/// the player's resources once and starts the content comparison off the
/// framework thread; <see cref="Poll"/> (game thread, before the show) answers
/// it, then reads the resources again and refuses if the deformer's source
/// (its path, size and write time) changed since <see cref="Begin"/>. A
/// refusal halts the actor while it is hidden. Nothing here is logged with a
/// path.
/// </summary>
public sealed class HumanCatalogueDeformerRecheck : IHumanActorShowCheck
{
    private const string Changed = "the player's deformer changed after the re-check began (GAP-K4)";

    private readonly HumanCatalogueEntry entry;
    private readonly Func<HumanCatalogueSpawnRead?> readNow;
    private readonly CancellationToken cancellationToken;
    private Task<string?>? comparison;
    private string? source;

    public HumanCatalogueDeformerRecheck(HumanCatalogueEntry entry, Func<HumanCatalogueSpawnRead?> readNow, CancellationToken cancellationToken)
    {
        this.entry = entry ?? throw new ArgumentNullException(nameof(entry));
        this.readNow = readNow ?? throw new ArgumentNullException(nameof(readNow));
        this.cancellationToken = cancellationToken;
    }

    /// <summary>Starts a new comparison (including after a redraw seen while visible); <see cref="Poll"/> answers the latest one.</summary>
    public void Begin()
    {
        source = null;
        if (readNow() is not { } read)
        {
            comparison = Task.FromResult<string?>("the player's resources could not be read again, so the deformer cannot be compared (GAP-K4)");
            return;
        }
        source = Source(read);
        var token = cancellationToken;
        comparison = Task.Run(() => HumanCatalogueSpawnPreparation.DeformerMismatchAsync(entry, read, token), token);
    }

    public string? Poll(out bool pending)
    {
        pending = false;
        if (comparison is not { } task)
            return "the deformer re-check was not begun";
        if (!task.IsCompleted)
        {
            pending = true;
            return null;
        }
        if (task.IsCanceled)
            return "the deformer re-check was cancelled";
        if (task.IsFaulted)
            return $"the deformer re-check failed ({task.Exception?.InnerException?.GetType().Name ?? "unknown"})";
        if (task.Result is { } refusal)
            return refusal;
        return readNow() is { } again && string.Equals(Source(again), source, StringComparison.Ordinal) ? null : Changed;
    }

    /// <summary>The deformer's sources as reported, each with its size and write time when it is a local file; memory only.</summary>
    private static string? Source(HumanCatalogueSpawnRead read)
    {
        if (read.PlayerResources is not { } resources || resources.Any(resource => resource?.ActualPath is null || resource.GamePaths is null))
            return null;
        var parts = new List<string>();
        foreach (var resource in AppearanceCapturePlanner.CanonicalizeReported(resources))
        {
            if (!resource.GamePaths.Any(gamePath => string.Equals(gamePath, SkeletonResourcePaths.DeformerGamePath, StringComparison.OrdinalIgnoreCase)))
                continue;
            var part = resource.ActualPath;
            if (AppearanceCapturePlanner.IsLocalFile(part))
            {
                try
                {
                    var info = new FileInfo(part);
                    part += info.Exists ? $"|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : "|missing";
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    part += "|unreadable";
                }
            }
            parts.Add(part);
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join("\n", parts);
    }
}
/// <summary>
/// The same-process record of retained holds, independent of
/// the disk. An environment variable of the game process (never written to
/// the system or user environment) holds the process's id and start time and
/// the number of holds retained; it outlives a plugin unload and reload in
/// that process and ends with it. It is set before the journal is written, so
/// a reload in the same process refuses spawn and capture even when both
/// journal writes fail. No path, name or hash.
/// </summary>
public static class HumanCatalogueRetentionMarker
{
    public const string Variable = "RSC_HV5_RETAINED";
    private const string Format = "hv5-retained-1";

    /// <summary>True when the marker now names <paramref name="process"/> (with at least <paramref name="count"/> holds).</summary>
    public static bool TrySet(HumanCatalogueProcess process, int count)
    {
        try
        {
            var total = IsSet(process, out var earlier) ? Math.Max(earlier, count) : count;
            Environment.SetEnvironmentVariable(Variable, $"{Format} {process.Id} {process.StartTicksUtc} {total}", EnvironmentVariableTarget.Process);
            return IsSet(process, out _);
        }
        catch (Exception exception) when (exception is ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>True when the marker names this game process; <paramref name="count"/> is the number it records.</summary>
    public static bool IsSet(HumanCatalogueProcess process, out int count)
    {
        count = 0;
        var value = Environment.GetEnvironmentVariable(Variable, EnvironmentVariableTarget.Process);
        if (value is null)
            return false;
        var parts = value.Split(' ');
        if (parts.Length != 4 || parts[0] != Format || !int.TryParse(parts[1], out var id) || !long.TryParse(parts[2], out var start) ||
            !int.TryParse(parts[3], out count))
        {
            // A marker this format does not read: fail closed for this process.
            count = 0;
            return true;
        }
        return id == process.Id && start == process.StartTicksUtc;
    }
}
