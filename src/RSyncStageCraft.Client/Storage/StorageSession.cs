using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// A session's refusals, computed when
/// the session is composed, by the rules a normal load uses. A data root's
/// <c>retained.json</c> is cleared at a normal load of a managed root only
/// (<paramref name="mayClear"/>); a hands-off root and a switch only probe it.
/// </summary>
/// <param name="Journal">Why spawn and capture are refused in this session; null when they are not.</param>
/// <param name="StaleRetention">A foreign record whose process is positively absent: "Clear the stale retention record" may be offered.</param>
public sealed record StorageSessionRefusals(string? Journal, bool StaleRetention)
{
    public static StorageSessionRefusals None { get; } = new(null, false);

    /// <summary>
    /// The data root's <c>retained.json</c> and the process marker, with the
    /// texts a load has always used. Reads only, unless <paramref name="mayClear"/>.
    /// </summary>
    public static StorageSessionRefusals Probe(string catalogueRoot, HumanCatalogueProcess process, HumanCatalogueJournalCleanup cleanup, bool mayClear,
        bool marked, int markedCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogueRoot);
        ArgumentNullException.ThrowIfNull(cleanup);
        var state = HumanCatalogueJournal.AtLoad(catalogueRoot, process, cleanup, mayClear, out var listed);
        var stale = state == HumanCatalogueJournalState.Foreign && HumanCatalogueJournal.IsStale(catalogueRoot, process, cleanup);
        var refusal = state switch
        {
            HumanCatalogueJournalState.Foreign when stale =>
                "stored files were recorded as held by a game process that has ended; spawn and capture are refused until the stale " +
                "retention record is cleared (Settings, Storage, \"Clear the stale retention record\")",
            HumanCatalogueJournalState.Foreign =>
                "stored files may still be held by another game process; spawn and capture are refused (" + StorageStartupResolver.ForeignJournalNote + ")",
            HumanCatalogueJournalState.SameProcess =>
                $"an earlier load of this game process kept {listed} stored file(s) held after an unconfirmed cleanup; spawn and capture are refused until the game restarts",
            HumanCatalogueJournalState.Unreadable =>
                "the retention journal could not be read or cleared; spawn and capture are refused (remove it by hand only after the game has restarted)",
            _ when marked =>
                $"an earlier load of this game process recorded {markedCount} stored file(s) held after an unconfirmed cleanup (same-process marker); " +
                "spawn and capture are refused until the game restarts",
            _ => null,
        };
        return new StorageSessionRefusals(refusal, stale);
    }
}

/// <summary>
/// One data root, one catalogue id and
/// one generation, with its download cache, transfer client, authoring and
/// saved-looks store. A load has one current session; after a switch the old
/// one drains and is disposed when nothing uses it.
/// <list type="bullet">
/// <item>A use (<see cref="TryUse"/>) is taken by every top-level operation
/// and every HV-6 preparation that works in this session, and is kept by a
/// preparation's result until its hold set has taken the files. Hold sets
/// are counted by the retention coordinator under this session's tag.</item>
/// <item>The store is made at its first use, and then never removes
/// anything. A managed session composed at load makes it at once
/// (<see cref="PrepareStoreAtLoad"/>) and removes RSC's own leftover
/// temporary names; a switch's managed session does so when it leaves
/// prospective mode. Never in a prospective, hands-off or draining
/// session, and never a foreign name.</item>
/// <item>Disposal disposes the transfer client and releases the root hold
/// (unless it was taken out for retention, <see cref="TakeRootHold"/>).</item>
/// </list>
/// Thread safe.
/// </summary>
public sealed class StorageSession : IDisposable
{
    private readonly object sync = new();
    private readonly long storeLimit;
    private HumanCatalogueStore? store;
    private AppearanceLibrary? library;

    public AppearanceLibrary Library()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if (!Owned || Prospective || JournalRefusal != null)
                throw new InvalidOperationException("The appearance library requires active private storage.");
            return library ??= new AppearanceLibrary(CatalogueRoot,this);
        }
    }
    private StorageLockHold? rootHold;
    private StorageSessionRefusals refusals;
    private int uses;
    private TaskCompletionSource? unloading;

    internal Task StopUses()
    {
        lock (sync)
        {
            unloading ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (uses == 0)
                unloading.TrySetResult();
            return unloading.Task;
        }
    }
    private bool disposed;

    public StorageSession(StorageCommitRecord commit, string catalogueRoot, StorageRootMode mode, bool owned, AppearanceBlobCache cache,
        AppearanceTransferClient transfer, StorageSessionRefusals refusals, StorageLockHold? rootHold, long storeLimit = HumanCatalogueStore.DefaultLimitBytes)
    {
        Commit = commit ?? throw new ArgumentNullException(nameof(commit));
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogueRoot);
        CatalogueRoot = Path.GetFullPath(catalogueRoot);
        Mode = mode;
        Owned = owned;
        Cache = cache ?? throw new ArgumentNullException(nameof(cache));
        // This session's cache reports its committed files to this session's counter only.
        Cache.Committed = Changes.Bump;
        Transfer = transfer ?? throw new ArgumentNullException(nameof(transfer));
        Authoring = new AppearanceAuthoring(transfer);
        this.refusals = refusals ?? throw new ArgumentNullException(nameof(refusals));
        this.rootHold = rootHold;
        this.storeLimit = storeLimit;
    }

    /// <summary>The files committed by this session's store and cache (the stored-file worker's change signal).</summary>
    public StorageChangeCounter Changes { get; } = new();

    /// <summary>The commit this session was composed for: its identity (root, catalogue id and generation).</summary>
    public StorageCommitRecord Commit { get; }

    /// <summary>The data root (null: the settings folder's older default).</summary>
    public string? Root => Commit.Root;

    public string CatalogueRoot { get; }

    public StorageRootMode Mode { get; }

    /// <summary>This installation owns the data root (the background worker runs only then).</summary>
    public bool Owned { get; }

    public AppearanceBlobCache Cache { get; }

    public AppearanceTransferClient Transfer { get; }

    public AppearanceAuthoring Authoring { get; }

    /// <summary>True until the prospective session left prospective mode (no operation may use it before).</summary>
    public bool Prospective => Cache.Mode == AppearanceCacheMode.Prospective;

    public StorageSessionRefusals Refusals
    {
        get
        {
            lock (sync)
                return refusals;
        }
    }

    /// <summary>Why spawn and capture are refused in this session; null when they are not.</summary>
    public string? JournalRefusal => Refusals.Journal;

    /// <summary>After "Clear the stale retention record": the refusals probed again.</summary>
    public void Refresh(StorageSessionRefusals probed)
    {
        ArgumentNullException.ThrowIfNull(probed);
        lock (sync)
            refusals = probed;
    }

    /// <summary>Uses now: operations and preparations in this session, and prepared results not yet held.</summary>
    public int Uses
    {
        get
        {
            lock (sync)
                return uses;
        }
    }

    public bool Disposed
    {
        get
        {
            lock (sync)
                return disposed;
        }
    }

    /// <summary>Counts one use; null once the session is disposed or still prospective.</summary>
    public StorageSessionUse? TryUse()
    {
        lock (sync)
        {
            if (disposed || unloading is not null || Prospective)
                return null;
            uses++;
            return new StorageSessionUse(this);
        }
    }

    internal void Exit()
    {
        lock (sync)
        {
            if (--uses == 0)
                unloading?.TrySetResult();
        }
    }

    /// <summary>
    /// The saved-looks store, made at its first use. Made here it never
    /// removes anything. A session can switch from hands-off to managed
    /// without cleanup on first use. Only
    /// <see cref="PrepareStoreAtLoad"/>, <see cref="LeaveProspectiveAsync"/> and
    /// the explicit action remove leftovers, and only RSC's own names.
    /// </summary>
    public HumanCatalogueStore Store()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return store ??= new HumanCatalogueStore(CatalogueRoot, storeLimit, removeLeftovers: false) { Committed = Changes.Bump };
        }
    }

    /// <summary>
    /// At load, a managed session's store is made at once and
    /// removes its leftover temporary files: only RSC's own temporary names
    /// (<see cref="HumanCatalogueStore.IsOwnTemporaryName"/>). Any other
    /// session's store is made without removing anything. Returns how many were
    /// removed.
    /// </summary>
    public int PrepareStoreAtLoad()
    {
        var made = Store();
        return Cache.Mode == AppearanceCacheMode.Managed ? made.RemoveLeftoverTemporaryFiles() : 0;
    }

    /// <summary>
    /// Step 6: the new session leaves prospective mode.
    /// On a managed root the clean-up a load runs at construction runs now: the
    /// cache's temporary files and trim, then the store's leftover temporary
    /// files. Returns what the cache's trim removed.
    /// </summary>
    public async Task<AppearanceCacheTrim> LeaveProspectiveAsync(CancellationToken cancellationToken = default)
    {
        var managed = Mode == StorageRootMode.Managed;
        var trim = await Cache.LeaveProspectiveAsync(managed, cancellationToken).ConfigureAwait(false);
        if (managed)
            Store().RemoveLeftoverTemporaryFiles();
        return trim;
    }

    /// <summary>
    /// Before the commit (step 5): the old session's cache stops deleting on
    /// its own, and a trim already running has ended when this returns (its
    /// store, if not made yet, will not clean up either). Returns the cache's
    /// mode before, for <see cref="RestoreModeAsync"/>.
    /// </summary>
    public Task<AppearanceCacheMode> MakeHandsOffAsync(CancellationToken cancellationToken = default) => Cache.MakeHandsOffAsync(cancellationToken);

    /// <summary>The switch did not commit: the cache's mode before <see cref="MakeHandsOffAsync"/> is restored.</summary>
    public Task RestoreModeAsync(AppearanceCacheMode previous) => Cache.RestoreModeAsync(previous);

    /// <summary>
    /// Unload: the root hold, taken out of the session for the retention of
    /// files that stay held until the game exits. Disposal then leaves it open.
    /// </summary>
    public StorageLockHold? TakeRootHold()
    {
        lock (sync)
        {
            var hold = rootHold;
            rootHold = null;
            return hold;
        }
    }

    public void Dispose()
    {
        StorageLockHold? hold;
        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;
            hold = rootHold;
            rootHold = null;
        }
        Transfer.Dispose();
        hold?.Dispose();
    }
}

/// <summary>One use of a <see cref="StorageSession"/>. Dispose it once.</summary>
public sealed class StorageSessionUse : IDisposable
{
    private int disposed;

    internal StorageSessionUse(StorageSession session) => Session = session;

    public StorageSession Session { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
            Session.Exit();
    }
}

/// <summary>
/// The load's sessions. The catalogue
/// run, HV-6 and the UI read the current one; a switch makes a new one
/// current, and the old one drains. Empty while storage is unavailable. Thread safe.
/// </summary>
public sealed class StorageSessionSource
{
    private readonly object sync = new();
    private readonly List<StorageSession> draining = [];
    private StorageSession? current;
    private bool closed;

    /// <summary>The current session; null while storage is unavailable (or after unload).</summary>
    public StorageSession? Current
    {
        get
        {
            lock (sync)
                return current;
        }
    }

    /// <summary>The sessions that still drain, oldest first.</summary>
    public IReadOnlyList<StorageSession> Draining
    {
        get
        {
            lock (sync)
                return draining.ToArray();
        }
    }

    /// <summary>Raised, outside the lock, after a session became current.</summary>
    public event Action<StorageSession>? Changed;

    /// <summary>One use of the current session; null when there is none.</summary>
    public StorageSessionUse? Capture() => Current?.TryUse();

    /// <summary>
    /// Step 6: <paramref name="next"/> becomes current; the previous one (if
    /// any) drains and is returned. Refused (an exception) after unload.
    /// </summary>
    public StorageSession? MakeCurrent(StorageSession next)
    {
        ArgumentNullException.ThrowIfNull(next);
        StorageSession? old;
        lock (sync)
        {
            if (closed)
                throw new ObjectDisposedException(nameof(StorageSessionSource));
            old = current;
            current = next;
            if (old is not null)
                draining.Add(old);
        }
        Changed?.Invoke(next);
        return old;
    }

    /// <summary>
    /// The old sessions that nothing uses any more (no use, and
    /// <paramref name="holding"/> false: no hold set tagged with it holds a
    /// file) are disposed, which releases their root holds. Returns how many.
    /// <paramref name="holding"/> is called outside this source's lock (it may
    /// take the caller's own locks, which may in turn read <see cref="Current"/>);
    /// a session is removed only if it still drains and still has no use.
    /// </summary>
    public int Sweep(Func<StorageSession, bool> holding)
    {
        ArgumentNullException.ThrowIfNull(holding);
        StorageSession[] candidates;
        lock (sync)
            candidates = draining.Where(session => session.Uses == 0).ToArray();
        var idle = candidates.Where(session => !holding(session)).ToList();
        var ended = new List<StorageSession>();
        lock (sync)
        {
            foreach (var session in idle)
            {
                // A use counted meanwhile keeps it. New uses start only through the current session, which a draining one
                // never is again (A to B to A composes a new session for A).
                if (session.Uses == 0 && draining.Remove(session))
                    ended.Add(session);
            }
        }
        foreach (var session in ended)
            session.Dispose();
        return ended.Count;
    }

    // Keep Current readable to earlier owners. Reject new leases before observing the counts.
    public async Task DrainForUnloadAsync(Task? switchInFlight)
    {
        if (switchInFlight is not null)
            await switchInFlight.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Task[] pending;
        lock (sync)
        {
            closed = true;
            pending = (current is null ? draining.AsEnumerable() : draining.Prepend(current))
                .Select(session => session.StopUses()).ToArray();
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    /// <summary>Unload: no session is current from now on; every session is returned (current first) for the caller to retain or dispose.</summary>
    public IReadOnlyList<StorageSession> Close()
    {
        lock (sync)
        {
            closed = true;
            var all = current is null ? draining.ToList() : draining.Prepend(current).ToList();
            current = null;
            draining.Clear();
            return all;
        }
    }
}
