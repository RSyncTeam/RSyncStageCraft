using Dalamud.Plugin;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;
using RSyncStageCraft.Core.Diagnostics;

namespace RSyncStageCraft;

/// <summary>
/// Resolve storage before constructing the cache, catalogue or human host. Check the process lease, recover
/// any interrupted move, then resolve the location record. A pending move that starts defers appearance
/// services until the next load.
/// <para>Admit a compression pass at load under the record and exclusive in-use locks. Settings can queue or
/// withdraw requests. <see cref="ApplyFolderCompression"/> handles folder flags.</para>
/// <para>For a live switch, prepare the prospective session, latch and drain operations, commit under the
/// maintenance byte and record lock, then publish and hand off the worker. Each session has its own
/// cancellation token. Unload waits for all workers. Never apply <c>storage-redirect.json</c>.</para>
/// </summary>
internal sealed class StorageLocationRun : IStoragePreferenceHost
{
    private static readonly TimeSpan UnloadWait = TimeSpan.FromSeconds(5);

    private readonly Action<string> log;
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private readonly StorageMoveWorker? move;
    private readonly Task? worker;
    private readonly StorageCompressionWorker? pass;
    private readonly Task? passWorker;
    private readonly FileStorageLocks locks;
    private readonly FileStorageSlots slots;
    private readonly HumanCatalogueProcess process;
    private readonly ProcessStorageMoveLease lease;
    private readonly NativeFileCompression compression = new();
    private StorageSlotHold? slot;
    // Live data root: the current session's worker, its own token source, the session it works for, and every worker task
    // of this load (unload waits for all of them, and a session's root hold is released only after its worker ended).
    private StorageBackgroundWorker? background;
    private Task? backgroundTask;
    private CancellationTokenSource? backgroundCancel;
    private StorageSession? backgroundSession;
    private readonly List<Task> workerTasks = [];
    private Func<bool>? settingOn;
    // Live data root: which switch runs, and the worker's deferred start across switches.
    private readonly StorageWorkerStarts starts = new();
    private int listGeneration;
    private Task? switchTask;
    private string? switchText;
    private Func<AppearanceBlobCache, AppearanceTransferClient>? transferFactory;
    // "Compress RSC files" changes apply serially to the latest choice. The
    // preference coordinator (Preferences) commits an explicit choice or a decompression's Off first, then applies the token;
    // a load's token and a peer's are applied the same way. Whether this load itself published its token:
    private bool loadPublished;
    private readonly BackgroundStorageSnapshot<StoragePreferenceState> preferenceView;
    private int released;
    private string? workMessage;
    private readonly StorageSnapshot<IReadOnlyList<StorageLocationEntry>> knownLocations = new(TimeSpan.FromSeconds(2));
    private readonly StorageSnapshot<IReadOnlyList<(string Staging, string? Refusal)>> setupFolders = new(TimeSpan.FromSeconds(2));
    private readonly BackgroundStorageSnapshot<StorageLocationState?> workState;
    private readonly BackgroundStorageSnapshot<bool> upgradeNotice;
    private readonly BackgroundStorageSnapshot<IReadOnlyList<(StorageLocationEntry Location, long? Bytes)>> oldDownloads;
    private readonly StorageSnapshot<StorageClearDownloadsRequest?> clearPending = new(TimeSpan.FromSeconds(2));
    private readonly StorageSnapshot<string?> firstLoadChoice = new(TimeSpan.FromSeconds(2));
    private readonly StorageSnapshot<(bool Present, string? Root)> leftoverRedirect = new(TimeSpan.FromSeconds(2));
    private StorageCompressionRecord? passRecord;
    private string? passMessage;
    private IReadOnlyList<string> folderNotes = [];
    private string? pendingRoot;
    private bool hasPending;
    private string? moveText;
    private volatile bool shutDown;
    private StorageLockHold? inUse;
    // The Ready load's root hold until its session is composed (the session then owns it).
    private StorageLockHold? loadRootHold;

    internal StorageLocationRun(StorageLayout layout, HumanCatalogueProcess process, IReadOnlyList<string> forbidden, Func<string?> modFolder,
        Action<string> log)
    {
        Layout = layout ?? throw new ArgumentNullException(nameof(layout));
        Forbidden = forbidden ?? throw new ArgumentNullException(nameof(forbidden));
        ModFolder = modFolder ?? throw new ArgumentNullException(nameof(modFolder));
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        // The preference authority's cache (log unavailability once as a Problem) and the one
        // coordinator that commits and applies it, off the framework thread.
        Preferences = new StoragePreferenceCoordinator(this, new StoragePreferenceCache(layout, line => this.log(line)), stopping.Token);
        var interval = TimeSpan.FromSeconds(2);
        preferenceView = new(interval, Preferences.Refresh, log, "the compression preference", stopping.Token);
        upgradeNotice = new(interval, () => StorageWork.NeedsUpgradeConfirmation(Layout, settingOn: true),
            log, "the compression upgrade notice", stopping.Token);
        workState = new(interval, () => Commit is { } commit ? StorageWork.Location(Layout, commit) : null,
            log, "stored file status", stopping.Token);
        oldDownloads = new(TimeSpan.FromMinutes(1), ReadOldDownloads, log, "previous download locations", stopping.Token);
        this.process = process;
        var lease = this.lease = new ProcessStorageMoveLease();
        locks = new FileStorageLocks(layout);
        slots = new FileStorageSlots(layout);
        // Every load coordinates its data root (design section 2.1); the final path from an open handle is the canonical one.
        Roots = new StorageRootContext(StorageLayout.NewInstallationRoot, locks) { CanonicalFolder = StorageNative.FinalFolderPath };
        StorageStartup startup;
        // After its slot and the maintenance byte, a starting load reads the
        // location record again; if a switch committed meanwhile (root, catalogue id or generation differ) it lets go of what it
        // took and resolves once more. A second change fails closed.
        var attempt = 0;
        while (true)
        {
            // Resolved here, in the constructor itself (the release checks name it as the resolver's only caller).
            try
            {
                startup = StorageStartupResolver.Resolve(new StorageStartupContext(layout, process, lease, forbidden, modFolder,
                    HumanSharedActorRun.HoldFolder, () => HumanCatalogueRetentionMarker.IsSet(process, out _), StorageDestination.LocalFixedDrive,
                    StorageDestination.FreeBytes)
                {
                    JournalCleanup = StorageNative.JournalCleanup,
                    Locks = locks,
                    Compression = compression,
                    Roots = Roots,
                    Slots = slots,
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Log only the exception type. Messages may expose local paths.
                startup = new StorageStartup(StorageStartupKind.Unavailable, null, null, null, null, null, false,
                    [$"Saved looks and downloads are unavailable for this load: the storage location could not be checked ({exception.GetType().Name})."], []);
            }
            if (startup.Kind != StorageStartupKind.Ready)
                break;
            // A Ready load takes one slot, then locks and releases the maintenance byte, before any
            // stored file is touched (the download cache's first read included). No slot within 30 s: the load fails closed.
            StorageSlotHold? taken;
            string? slotRefusal;
            try
            {
                taken = StorageSlotUse.Begin(slots, Roots.Wait, Roots.UtcNow, out slotRefusal);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                taken = null;
                slotRefusal = $"storage busy: the storage slots could not be checked ({exception.GetType().Name})";
            }
            if (taken is not null && !StillCommitted(layout, startup.Commit))
            {
                taken.Dispose();
                taken = null;
                slotRefusal = "storage busy: the data root changed twice while this load started; try again";
                if (attempt++ == 0)
                {
                    startup.Hold?.Dispose();
                    startup.RootHold?.Dispose();
                    startup.Notes.ToList().ForEach(note => log.Routine("RSC storage: " + note));
                    log.Routine("RSC storage: the data root changed while this load started; it is resolved again.");
                    continue;
                }
            }
            if (taken is null)
            {
                startup.Hold?.Dispose();
                startup.RootHold?.Dispose();
                startup = startup with
                {
                    Kind = StorageStartupKind.Unavailable,
                    CatalogueRoot = null,
                    CacheRoot = null,
                    Hold = null,
                    RootHold = null,
                    Notes = startup.Notes.Append($"Saved looks and downloads are unavailable for this load: {slotRefusal}.").ToList(),
                };
            }
            else
            {
                slot = taken;
                if (FileStorageSlots.StreamOf(taken) is { } slotStream)
                    StorageInUseRetention.RegisterSlot(slotStream, taken.Slot, process);
            }
            break;
        }
        Startup = startup;
        // A Ready load keeps its shared in-use lock for the whole load; it stays with any files retained at unload.
        if (startup is { Kind: StorageStartupKind.Ready, Hold: { } shared })
        {
            inUse = shared;
            if (FileStorageLocks.StreamOf(shared) is { } stream)
                StorageInUseRetention.Register(stream);
        }
        // The shared root hold is kept for the whole Ready load too, and stays with any files retained at unload. Live data
        // root: it goes to the load's first session (ComposeAtLoad), which releases it when it is disposed.
        if (startup is { Kind: StorageStartupKind.Ready, RootHold: { } root })
        {
            loadRootHold = root;
            if (FileStorageLocks.StreamOf(root) is { } stream)
                StorageInUseRetention.Register(stream);
        }
        pendingRoot = startup.PendingRoot;
        hasPending = startup.HasPending;
        foreach (var note in startup.Notes)
            log.Routine("RSC storage: " + note);
        if (startup is { Kind: StorageStartupKind.MoveStarting, Plan: { } plan })
        {
            var begun = StorageMoveWorker.Begin(layout, plan, lease, process, Guid.NewGuid().ToString("N"), out var refusal);
            move = begun;
            if (begun is null)
            {
                startup.RootHold?.Dispose();
                startup.Hold?.Dispose();
                moveText = $"The move was not started: {refusal}.";
                log.Routine("RSC storage: " + moveText);
            }
            else
            {
                // The worker owns the exclusive in-use lock and releases it after the lease, when it has wholly exited.
                if (startup.Hold is { } exclusive)
                    begun.Own(exclusive);
                if (startup.RootHold is { } sourceRoot)
                    begun.OwnSourceRoot(sourceRoot);
                // The destination is claimed before the copy and again before the commit.
                if (startup.InstallId is { } id)
                    begun.Claims = (Roots, id);
                // The lease is already held; the worker releases it only when it has wholly exited.
                worker = Task.Run(async () =>
                {
                    var (_, text) = await begun.RunAsync(stopping.Token).ConfigureAwait(false);
                    if (!shutDown)
                        log("RSC storage: " + text);
                });
            }
        }
        if (startup is { Kind: StorageStartupKind.CompressionStarting, Pass: { } admitted })
        {
            // The resolver took the lease and recorded the attempt; the worker owns both locks and releases them after the lease.
            var begun = StorageCompressionWorker.Begin(layout, admitted, lease, compression, StorageDestination.FreeBytes);
            begun.Own(startup.Hold!, startup.RecordHold!);
            pass = begun;
            passWorker = Task.Run(async () =>
            {
                string text;
                try
                {
                    (_, text) = await begun.RunAsync(stopping.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // The type only. The lease and both locks are already released; the record stays Running and the next load counts the attempt.
                    text = $"The compression pass stopped unexpectedly ({exception.GetType().Name}); the next load counts it as an interrupted attempt.";
                }
                if (!shutDown)
                    log("RSC storage: " + text);
            });
        }
        ReadPassRecord();
    }

    /// <summary>Step 5's re-read: the record on disk still names the commit this load resolved (root, catalogue id and generation).</summary>
    private static bool StillCommitted(StorageLayout layout, StorageCommitRecord? resolved)
    {
        try
        {
            return StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? now) == StorageReadStatus.Read && StorageLiveSwitch.SameCommit(now, resolved);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal StorageLayout Layout { get; }

    /// <summary>Live data root: the load's storage sessions (empty while storage is unavailable).</summary>
    internal StorageSessionSource Sessions { get; } = new();

    /// <summary>Live data root: the top-level storage operations and the switch's latch.</summary>
    internal StorageOperations Operations { get; } = new();

    /// <summary>
    /// True while any hold set tagged
    /// with a session holds a file (HV-6's retention coordinator); set by the
    /// connection. A session is disposed only when this is false for it.
    /// </summary>
    internal Func<StorageSession, bool> Holding { get; set; } = _ => false;

    /// <summary>Live data root: true while the Debug weapon probe holds saved-look files (a switch is refused); set by the connection.</summary>
    internal Func<bool> ProbeHolding { get; set; } = () => false;

    /// <summary>Live data root: what a session's cache and transfer client are composed with (the connection's settings).</summary>
    internal void UseTransfer(Func<AppearanceBlobCache, AppearanceTransferClient> factory) =>
        transferFactory = factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>
    /// Live data root: the Ready load's first session, at the location it
    /// resolved, in the root's recorded mode (a hands-off root's cache and
    /// store delete nothing on their own). Its refusals are probed by the
    /// load's rules: a stale <c>retained.json</c> is cleared only at a managed
    /// root. Null with the reason when the cache folder could not be prepared.
    /// </summary>
    internal StorageSession? ComposeAtLoad(out string? refusal)
    {
        refusal = null;
        if (Startup is not { Kind: StorageStartupKind.Ready, CatalogueRoot: { } catalogueRoot, CacheRoot: { } cacheRoot, Commit: { } commit })
        {
            refusal = "the storage location is unavailable";
            return null;
        }
        if (transferFactory is not { } factory)
            throw new InvalidOperationException("The transfer client's factory is not set.");
        StorageRootMode mode;
        try
        {
            mode = StorageRootModes.ModeOf(Layout, commit.Root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Unreadable: nothing is deleted on its own (fail closed, as an unreadable record reads).
            mode = StorageRootMode.HandsOff;
        }
        AppearanceBlobCache cache;
        try
        {
            cache = new AppearanceBlobCache(cacheRoot, AppearanceBlobCache.DefaultLimitBytes,
                mode == StorageRootMode.Managed ? AppearanceCacheMode.Managed : AppearanceCacheMode.HandsOff);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            refusal = $"the appearance cache folder could not be prepared ({exception.GetType().Name})";
            return null;
        }
        var refusals = StorageSessionRefusals.Probe(catalogueRoot, process, StorageNative.JournalCleanup, mayClear: mode == StorageRootMode.Managed,
            HumanCatalogueRetentionMarker.IsSet(process, out var markedCount), markedCount);
        var session = new StorageSession(commit, catalogueRoot, mode, Startup.RootOwned, cache, factory(cache), refusals,
            Interlocked.Exchange(ref loadRootHold, null));
        Sessions.MakeCurrent(session);
        lock (gate)
            starts.Publish(session);
        return session;
    }

    /// <summary>
    /// At load, after folder compression was applied (so the store's blobs
    /// folder is created by that step, with its owner decided, never first by
    /// the store): a managed session's store is made now, and
    /// its leftover temporary files (RSC's own names only) are removed here,
    /// never later at an operation's first use of the store.
    /// </summary>
    internal void PrepareStoreAtLoad(StorageSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Mode != StorageRootMode.Managed)
            return;
        try
        {
            _ = session.PrepareStoreAtLoad();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Reported at the store's first use, as before.
            log($"RSC storage: the saved-looks folder could not be prepared at load ({exception.GetType().Name}).");
        }
    }

    /// <summary>
    /// Live data root, framework thread, every update: the old sessions that
    /// nothing uses or holds any more are disposed (their root holds released).
    /// </summary>
    internal void Sweep()
    {
        if (shutDown)
            return;
        Sessions.Sweep(session => Holding(session) || WorkerOf(session));
    }

    /// <summary>A session whose worker task has not ended keeps its root hold.</summary>
    private bool WorkerOf(StorageSession session)
    {
        lock (gate)
            return ReferenceEquals(backgroundSession, session) && backgroundTask is { IsCompleted: false };
    }

    internal StorageRootContext Roots { get; }

    /// <summary>The folders a destination may not overlap (besides the settings folder and the current root).</summary>
    internal IReadOnlyList<string> Forbidden { get; }

    /// <summary>Penumbra's mod folder, read when a root is checked; null when Penumbra does not report one (the root is then refused).</summary>
    internal Func<string?> ModFolder { get; }

    internal StorageStartup Startup { get; }

    /// <summary>Live data root: true while a storage session is current (from the load's Ready start, or after a switch).</summary>
    internal bool Ready => Sessions.Current is not null;

    /// <summary>The data root in use now (null: the settings folder's older default, or no session).</summary>
    internal string? ActiveRoot => Sessions.Current?.Root ?? Startup.ActiveRoot;

    internal bool MoveRunning => worker is { IsCompleted: false };

    /// <summary>True while this load's compression pass runs.</summary>
    internal bool PassRunning => passWorker is { IsCompleted: false };

    /// <summary>The pass record as last read (at load, or after a choice or withdrawal here); null when there is none or it is unreadable.</summary>
    internal StorageCompressionRecord? PassRecord
    {
        get
        {
            lock (gate)
                return passRecord;
        }
    }

    /// <summary>This load's pass worker's step or result, or the last choice's outcome.</summary>
    internal string? PassText => pass?.Progress ?? passMessage;

    /// <summary>What the folder sequence did at this load (relative names only).</summary>
    internal IReadOnlyList<string> FolderNotes
    {
        get
        {
            lock (gate)
                return folderNotes;
        }
    }

    /// <summary>The move worker's step, or why it did not start; null when no move belongs to this load.</summary>
    internal string? MoveText => move?.Progress ?? moveText;

    internal (bool HasPending, string? Root) Pending
    {
        get
        {
            lock (gate)
                return (hasPending, pendingRoot);
        }
    }

    /// <summary>Records a move for the next load (null: back to the default); null when recorded, otherwise why not.</summary>
    internal string? Choose(string? root)
    {
        if (!Ready)
            return "A location can be chosen only while saved looks are available.";
        // A move is never recorded beside a pending compression pass.
        if (StorageCompressionPass.IsActive(Layout))
            return "A compression pass is pending; withdraw it first.";
        // No migration while a switch runs.
        if (Switching)
            return "A data root change is running; try again when it has finished.";
        string? full = null;
        if (root is not null && (full = StorageDestination.Normalize(root, out var refusal)) is null)
            return refusal;
        var result = StoragePending.Choose(Layout, full, ActiveRoot, Forbidden, ModFolder, StorageDestination.LocalFixedDrive);
        if (result is null)
        {
            lock (gate)
            {
                hasPending = true;
                pendingRoot = full;
            }
        }
        return result;
    }

    /// <summary>Withdraws a pending choice; true when none remains.</summary>
    internal bool Withdraw()
    {
        if (MoveRunning)
            return false;
        var withdrawn = StoragePending.Withdraw(Layout);
        if (withdrawn)
        {
            lock (gate)
            {
                hasPending = false;
                pendingRoot = null;
            }
        }
        return withdrawn;
    }

    /// <summary>The locations used before (Settings lists each with "Use this data root"). Read at most every 2 s (Settings draws every frame).</summary>
    internal IReadOnlyList<StorageLocationEntry> KnownLocations() => knownLocations.Get(() =>
    {
        try
        {
            return StorageKnownLocations.Read(Layout);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return [];
        }
    });

    /// <summary>
    /// Before the first load has finished there is
    /// no location to switch from: a new installation's first data root is
    /// recorded for its next first load. Null when recorded, otherwise why not.
    /// Every other choice of a data root is a live switch (<see cref="SwitchAsync"/>).
    /// </summary>
    internal string? ChooseFirstRoot(string root)
    {
        if (Startup.InstallId is null)
            return "This installation's id is not in place yet; reload the plugin first.";
        string? result;
        try
        {
            result = StorageFiles.Read(Layout.CommitPath, out StorageCommitRecord? _) == StorageReadStatus.Absent
                ? StorageFirstLoad.ChooseRoot(Layout, Startup.InstallId, root, Forbidden, ModFolder, StorageDestination.LocalFixedDrive)
                : "This installation already has a data root; use Change… to switch to another one.";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            result = $"The choice could not be checked ({exception.GetType().Name}).";
        }
        firstLoadChoice.Reset();
        return result;
    }

    /// <summary>
    /// This load is unavailable because its data root
    /// could not be used, and Settings offers "Choose a data root" (or the
    /// take-over). The choice is recorded only, and every check runs again at
    /// the next load; nothing is created now.
    /// </summary>
    internal bool CanRecoverRoot =>
        Startup is { Kind: StorageStartupKind.Unavailable, RootIssue.Offer: StorageRootOffer.ChooseRoot or StorageRootOffer.TakeOver or StorageRootOffer.TryAgain,
            InstallId: not null };

    /// <summary>A new installation's chosen first data root that differs from the default, if any. Read at most every 2 s.</summary>
    internal string? FirstLoadChoice => firstLoadChoice.Get(ReadFirstLoadChoice);

    /// <summary>Withdraws a new installation's chosen first data root; the next first load uses the default again.</summary>
    internal string? WithdrawFirstLoadChoice()
    {
        firstLoadChoice.Reset();
        if (Startup.InstallId is not { } id)
            return "This installation's id is not in place yet; reload the plugin first.";
        try
        {
            return StorageFirstLoad.ChooseRoot(Layout, id, Roots.DefaultRoot, Forbidden, ModFolder, _ => true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"It could not be recorded ({exception.GetType().Name}).";
        }
    }

    private string? ReadFirstLoadChoice()
    {
        try
        {
            return StorageFiles.Read(Layout.CommitPath, out StorageCommitRecord? _) == StorageReadStatus.Absent &&
                StorageFirstLoad.Chosen(Layout) is { } chosen && !StorageLayout.SameRoot(chosen, Roots.DefaultRoot)
                ? chosen
                : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// "Take over this data root", after the
    /// owner's confirmation. It needs the root's exclusive hold, so it is
    /// refused while any new-build installation uses the root. The next load
    /// uses it. Null when this installation owns the root afterwards.
    /// </summary>
    internal string? TakeOver(string root)
    {
        if (Startup.InstallId is not { } id)
            return "This installation's id is not in place yet; reload the plugin first.";
        var notes = new List<string>();
        string? refusal;
        try
        {
            refusal = StorageRootAccess.Claim(Layout, Roots, id, root, takeOver: true, "take-over", notes);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            refusal = $"the data root could not be taken over ({exception.GetType().Name})";
        }
        foreach (var note in notes)
            log("RSC storage: " + note);
        return refusal is null ? null : char.ToUpperInvariant(refusal[0]) + refusal[1..] + ".";
    }

    /// <summary>"Try again" after a first load's rename attempts failed; the next load makes 3 more.</summary>
    internal string? TryFirstLoadAgain()
    {
        try
        {
            return StorageFirstLoad.TryAgain(Layout);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"It could not be recorded ({exception.GetType().Name}).";
        }
    }

    /// <summary>This installation's unfinished setup folders, each with why it is only listed (null: removal may be offered). Read at most every 2 s.</summary>
    internal IReadOnlyList<(string Staging, string? Refusal)> SetupFolders() => setupFolders.Get(ReadSetupFolders);

    private IReadOnlyList<(string Staging, string? Refusal)> ReadSetupFolders()
    {
        try
        {
            var id = Startup.InstallId;
            return StorageFirstLoad.Unfinished(Layout)
                .Select(attempt => (attempt.Staging, id is null ? "this installation's id is not in place" : StorageFirstLoad.RemovalRefusal(Layout, id, attempt.Staging)))
                .ToList();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return [];
        }
    }

    /// <summary>"Remove unfinished setup folder", after the owner's confirmation. Null when removed.</summary>
    internal string? RemoveSetupFolder(string staging)
    {
        if (Startup.InstallId is not { } id)
            return "This installation's id is not in place.";
        try
        {
            setupFolders.Reset();
            var refusal = StorageFirstLoad.Remove(Layout, id, staging);
            return refusal is null ? null : char.ToUpperInvariant(refusal[0]) + refusal[1..] + ".";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"The folder could not be removed ({exception.GetType().Name}).";
        }
    }

    /// <summary>
    /// The committed location the
    /// current session was composed for, as its identity (root, catalogue id
    /// and generation); null while no session is current.
    /// </summary>
    internal StorageCommitRecord? Commit => Sessions.Current?.Commit;

    /// <summary>The status line: the background worker's step or result, or the last owner action's outcome.</summary>
    internal string? WorkText => background?.Progress ?? ActionText;

    /// <summary>The last owner action's outcome (shown beside the status line).</summary>
    internal string? ActionText
    {
        get
        {
            lock (gate)
                return workMessage;
        }
    }

    /// <summary>True while this load's background worker runs.</summary>
    internal bool WorkRunning => backgroundTask is { IsCompleted: false };

    /// <summary>
    /// Starts the current session's
    /// background worker, after the cache, the store and the runner were
    /// composed. It runs only while this installation owns the data root, and
    /// only when NTFS compression is available. <paramref name="settingOn"/>
    /// is read again before each file. Live data root: each session gets its
    /// own worker instance, with its own token source linked to the load's
    /// stopping token, so handing one off cancels nothing else.
    /// </summary>
    internal void StartBackground(Func<bool> settingOn)
    {
        ArgumentNullException.ThrowIfNull(settingOn);
        this.settingOn = settingOn;
        if (Sessions.Current is { } session)
            StartWorker(session);
    }

    private void StartWorker(StorageSession session)
    {
        if (settingOn is not { } on)
            return;
        // Admission is decided under the gate, against the session published under the gate (at
        // load, and by a switch's commit before its handoff reads the running worker under the gate). A start delayed past a
        // later publication is refused here; one admitted before it is the worker that handoff cancels. The session source's
        // own Current is not read: its lock is never taken inside the gate.
        lock (gate)
        {
            // Also refused while another session's worker still runs (it holds the lease): the handoff that cancelled it
            // starts this one when it has ended.
            if (shutDown || slot is not { } own || !starts.MayStart(session, backgroundSession, backgroundTask is null or { IsCompleted: true }))
                return;
            if (!session.Owned)
            {
                workMessage = "Stored-file work does not run: this installation does not own the data root (it is used for saved looks and downloads only).";
                return;
            }
            var worker = new StorageBackgroundWorker(new StorageWorkerContext(Layout, session.Commit, locks, slots, own, compression, lease, process,
                HumanSharedActorRun.HoldFolder)
            {
                SettingOn = on,
                // The authority is read again before each file and at each poll; a peer's commit is seen
                // without a reload, and an unavailable preference admits no new transformation.
                Preference = Preferences.Refresh,
                FreeBytes = StorageDestination.FreeBytes,
                RetentionMarkerSet = () => HumanCatalogueRetentionMarker.IsSet(process, out _),
                // This session's own change count; another session's writes never wake this worker.
                Changes = () => session.Changes.Value,
            });
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            var task = Task.Run(async () =>
            {
                try
                {
                    await worker.RunAsync(cancel.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // The type only. An open file entry stays open; the next start counts it as interrupted.
                    if (!shutDown)
                        log($"RSC storage: stored-file work stopped unexpectedly ({exception.GetType().Name}).");
                }
            });
            background = worker;
            backgroundTask = task;
            backgroundCancel = cancel;
            backgroundSession = session;
            workerTasks.Add(task);
            workerTasks.RemoveAll(done => done.IsCompleted && done != task);
        }
    }

    /// <summary>Every worker task of this load that has not ended (unload waits for them all).</summary>
    private Task[] RunningWorkers()
    {
        lock (gate)
            return workerTasks.Where(task => !task.IsCompleted).ToArray();
    }

    /// <summary>
    /// "Compress RSC files" applied at once, in the
    /// running process: the folder sequence runs off the framework thread.
    /// Changes are applied one at a time by one task, always to the latest
    /// choice: a change made while another is being applied is applied next,
    /// and an older choice never finishes after a newer one. If another game
    /// process holds the record lock, it is retried once a second for up to
    /// 30 s, then left to the next idle moment (it stays pending until
    /// applied, superseded by a newer choice or ended by unload; see
    /// <see cref="StorageSettingRetry"/>).
    /// The choice is first committed to the preference
    /// authority (pending in memory, "Not saved yet", while the record lock
    /// is held elsewhere), then applied with its token; a step that finds a
    /// newer token changes nothing and is not reported as applied.
    /// The task is waited for at unload, and this load's holds are kept until it has ended.
    /// </summary>
    internal void ApplyCompressionNow(bool on)
    {
        Preferences.Choose(on);
        preferenceView.Reset();
    }

    /// <summary>
    /// "Decompress stored files", after the
    /// owner's confirmation. Queued at once and nothing more on the framework
    /// thread: Off is committed (or the Off already committed is taken) and
    /// applied, then the request is recorded with that exact Off token, all
    /// by the preference coordinator. Null when queued; the status line says how it ends.
    /// </summary>
    internal string? DecompressStoredFiles()
    {
        // A decompression is bound to the location confirmed now, so none is queued without one.
        if (!Ready || Commit is not { } confirmed)
            return NotReady;
        Preferences.Decompress(confirmed);
        preferenceView.Reset();
        return null;
    }

    /// <summary>
    /// At a Ready load, before folder
    /// compression: the authority is loaded under the record lock (a
    /// receipt completed, first use migrated from the saved configuration or
    /// adopted, an available Unset adopted). Nothing is decided while another
    /// game process holds the lock; the next load tries again.
    /// </summary>
    internal StoragePreferenceState LoadPreference(string? configurationFile)
    {
        StoragePreferenceState state;
        bool published;
        try
        {
            state = StoragePreferences.Load(Layout, locks, () => StoragePreferences.ReadConfiguration(configurationFile), out published);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            state = StoragePreferenceState.Unavailable(StoragePreferences.UnreadableReason, StoragePreferenceRepair.Choose);
            published = false;
        }
        loadPublished = published;
        PreferenceCache.Set(state);
        preferenceView.Reset();
        if (published)
            SaveMirror();
        return state;
    }

    /// <summary>
    /// After applying folder compression at load, the
    /// load's token is applied in full through the coordinator (the state
    /// step too, and a folder step that found the record lock held), also
    /// when another load published it, so an application a crash or an
    /// unload left unfinished is completed. Nothing already so is written again.
    /// </summary>
    internal void ApplyAfterLoad(StoragePreferenceState state, StoragePreferenceStep folders) =>
        Preferences.ApplyLoaded(state, folders, loadPublished);

    /// <summary>Set by the connection: its one whole-configuration save, which writes the best-effort mirror.</summary>
    internal Action? PreferenceSaved { get; set; }

    private void SaveMirror()
    {
        try
        {
            PreferenceSaved?.Invoke();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Best effort only: the authority is already committed. The type only.
            log.Routine($"RSC storage: the configuration's copy of the compression setting was not saved ({exception.GetType().Name}).");
        }
    }

    /// <summary>The coordinator that commits and applies the compression preference.</summary>
    internal StoragePreferenceCoordinator Preferences { get; }

    /// <summary>This load's preference cache and pending choice.</summary>
    // The UI can observe already-published conditions without starting a disk read.
    internal bool RequiresAttention => Startup.Kind == StorageStartupKind.Unavailable ||
        (Ready && (PreferenceCache.State.Repair is StoragePreferenceRepair.Choose or StoragePreferenceRepair.ByHand ||
            workState.Latest?.Stop is not null));

    internal StoragePreferenceCache PreferenceCache => Preferences.Cache;

    /// <summary>The preference as the Storage section shows it. Read at most every 2 s (a peer's new token is then applied too).</summary>
    internal StoragePreferenceState PreferenceView =>
        preferenceView.Get(PreferenceCache.State);

    // Routes storage operations from the preference coordinator to the plugin.
    StorageLayout IStoragePreferenceHost.Layout => Layout;

    IStorageLocks IStoragePreferenceHost.Locks => locks;

    StorageCommitRecord? IStoragePreferenceHost.Commit => Commit;

    bool IStoragePreferenceHost.ForegroundActive => StorageActivityGate.Shared.ForegroundActive;

    IDisposable? IStoragePreferenceHost.EnterOperation() => Operations.TryEnter();

    StoragePreferenceStep IStoragePreferenceHost.ApplyFolders(bool on, bool logRepeatedNotes, Func<bool> stillCurrent) =>
        ApplyFolderCompression(on, logRepeatedNotes, stillCurrent);

    void IStoragePreferenceHost.Show(string? text, Func<string?, bool>? onlyIf)
    {
        workState.Reset();
        upgradeNotice.Reset();
        preferenceView.Reset();
        lock (gate)
        {
            if (onlyIf is null || onlyIf(workMessage))
                workMessage = text;
        }
    }

    void IStoragePreferenceHost.Saved() => SaveMirror();

    void IStoragePreferenceHost.Problem(string line) => log(line);

    /// <summary>
    /// Whether the one-time upgrade notice is due. Read at most every 2 s.
    /// Only for an On migrated from a saved <c>true</c>; an explicit or adopted On confirmed the existing files itself.
    /// </summary>
    internal bool NeedsUpgradeConfirmation() =>
        Ready && PreferenceView is { On: true, Origin: StoragePreferenceOrigin.Migrated } &&
        upgradeNotice.Get(false);

    /// <summary>The owner confirmed: existing files are compressed in the background from now on.</summary>
    internal string? ConfirmExistingFiles() => Report(StorageWork.ConfirmExistingFiles(Layout, locks), "Existing files are compressed in the background when RSC is idle.");

    internal string? StopDecompression() =>
        Commit is { } commit ? Report(StorageWork.StopDecompression(Layout, locks, commit), "Decompression stops between files.") : NotReady;

    internal string? RequestCheck() =>
        Commit is { } commit ? Report(StorageWork.RequestCheck(Layout, locks, commit), "Stored files are checked when RSC is idle.") : NotReady;

    /// <summary>4.7: the owner's reset of an interrupt STOP (confirmed).</summary>
    internal string? ResetInterrupt() =>
        Commit is { } commit ? Report(StorageWork.ResetInterrupt(Layout, locks, commit), "The file's stop was reset; work there starts again.") : NotReady;

    /// <summary>This location's compression state as recorded; null when not Ready or unreadable. Read at most every 2 s.</summary>
    internal StorageLocationState? WorkState => workState.Get(null);

    internal IStorageLocks RemovalLocks => locks;
    internal IStorageSlots RemovalSlots => slots;
    internal int OwnRemovalSlot => Volatile.Read(ref slot)?.Slot ?? -1;

    internal RemovalPreview? PreviewRemoval(StorageStopMarker shown)
    {
        using var operation = Operations.TryEnter();
        if (operation is null || shutDown)
            return null;
        using var use = Sessions.Capture();
        if (use is null || use.Session.JournalRefusal is not null ||
            !StorageCompressionStates.SameStop(shown, StorageWork.Location(Layout, use.Session.Commit)?.Stop))
            return null;
        return use.Session.Store().PreviewRemoval(use.Session, shown);
    }

    /// <summary>After "Remove these saved looks", the STOP goes once its file is gone.</summary>
    internal string? AfterRemoval(RemovalPreview preview) => ReferenceEquals(Sessions.Current, preview.Session)
        ? Report(StorageWork.AfterRemoval(Layout, locks, preview.Session.Commit, preview.Stop), null) : NotReady;

    /// <summary>5.1: the old download caches by location (not the active one), with their sizes. Measured at most once a minute.</summary>
    internal IReadOnlyList<(StorageLocationEntry Location, long? Bytes)> OldDownloads() =>
        oldDownloads.Get([]);

    private IReadOnlyList<(StorageLocationEntry Location, long? Bytes)> ReadOldDownloads()
    {
        var active = ActiveRoot;
        return KnownLocations().Where(location => !StorageLayout.SameRoot(location.Root, active))
            .Select(location => (location, StorageClearDownloads.Size(Layout, location.Root))).ToList();
    }

    /// <summary>5.1: "Clear old downloads", recorded for the next load. Null when recorded.</summary>
    internal string? RequestClearDownloads(StorageLocationEntry location, bool noOlderBuildConfirmed)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (Commit is not { } commit)
            return NotReady;
        try
        {
            clearPending.Reset();
            return StorageClearDownloads.Request(Layout, commit, location.CatalogueId, location.Root, noOlderBuildConfirmed, Startup.InstallId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"The request could not be saved ({exception.GetType().Name}).";
        }
    }

    /// <summary>5.1: the pending "Clear old downloads" request, if any. Read at most every 2 s.</summary>
    internal StorageClearDownloadsRequest? ClearDownloadsPending =>
        clearPending.Get(() => StorageClearDownloads.Read(Layout, out var request) == StorageReadStatus.Read ? request : null);

    internal bool WithdrawClearDownloads()
    {
        var withdrawn = StorageClearDownloads.Withdraw(Layout);
        clearPending.Reset();
        return withdrawn;
    }

    private const string NotReady = "Saved looks and downloads are not available at this load.";

    private string? Report(string? refusal, string? done)
    {
        workState.Reset();
        upgradeNotice.Reset();
        var text = refusal is null ? done : char.ToUpperInvariant(refusal[0]) + refusal[1..] + (refusal.EndsWith('.') ? string.Empty : ".");
        if (text is not null)
        {
            lock (gate)
                workMessage = text;
        }
        return refusal;
    }

    /// <summary>Records a pass for the next load; null when recorded, otherwise why not (nothing written).</summary>
    internal string? ChooseCompression(StorageCompressionAction action)
    {
        if (!Ready)
            return "A compression pass can be chosen only while saved looks are available.";
        var refusal = StorageCompressionPass.Choose(Layout, locks, action);
        passMessage = refusal;
        ReadPassRecord();
        return refusal;
    }

    /// <summary>Withdraws a pending pass; null when withdrawn, otherwise why not (a failed write says the pass still runs).</summary>
    internal string? WithdrawCompression()
    {
        var refusal = StorageCompressionPass.Withdraw(Layout, locks);
        passMessage = refusal;
        ReadPassRecord();
        return refusal;
    }

    /// <summary>
    /// "Compress new files", applied at a Ready load after the cache's
    /// constructor and before any RSC write. While it has never been on,
    /// nothing is touched, written or called.
    /// </summary>
    /// <returns>Busy only when the record lock was held by another load or game process (retry later). C4: Superseded when
    /// the preference authority no longer reads the token <paramref name="stillCurrent"/> checks (nothing was changed).</returns>
    /// <param name="on">The setting.</param>
    /// <param name="logRepeatedNotes">False for a retry of one change, so the same notes are logged once per change.</param>
    /// <param name="stillCurrent">The token check, called under the record lock before anything is changed.</param>
    internal StoragePreferenceStep ApplyFolderCompression(bool on, bool logRepeatedNotes = true, Func<bool>? stillCurrent = null)
    {
        if (!Ready)
            return StoragePreferenceStep.Applied;
        IReadOnlyList<string> notes;
        try
        {
            notes = StorageCompressionFolders.Apply(Layout, on, compression, locks, isLocalFixed: StorageDestination.LocalFixedDrive, perLocation: true,
                stillCurrent: stillCurrent);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            notes = [$"Folder compression was not applied ({exception.GetType().Name})."];
        }
        var outcome = StorageCompressionFolders.Outcome(notes);
        // A superseded step changed nothing and shows nothing; the newer choice's own notes stand.
        if (outcome == StoragePreferenceStep.Superseded)
            return outcome;
        IReadOnlyList<string> before;
        lock (gate)
        {
            before = folderNotes;
            folderNotes = notes;
        }
        // A change left waiting for the record lock is retried for as long as it is pending; its retries log only new notes.
        if (logRepeatedNotes || !notes.SequenceEqual(before))
        {
            foreach (var note in notes)
                log.Routine("RSC storage: " + note);
        }
        return outcome;
    }

    private void ReadPassRecord()
    {
        StorageCompressionRecord? read = null;
        try
        {
            if (StorageCompressionPass.Read(Layout, out var record) == StorageReadStatus.Read)
                read = record;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
        lock (gate)
            passRecord = read;
    }

    /// <summary>
    /// Unload: a running worker is cancelled and waited for within the 5 s
    /// bound. One still running after it keeps its lease until it reaches its
    /// next cancellation check and exits, and a reload in this game process
    /// is refused until then.
    /// </summary>
    internal void Shutdown()
    {
        lock (gate)
        {
            // Under the gate: a switch starting now either sees this flag or is seen below as switchTask.
            if (shutDown)
                return;
            shutDown = true;
        }
        stopping.Cancel();
        // One 5 s bound for every task this load started: the move, the legacy pass, the background worker and a
        // setting change are waited for together. An in-flight native call is never interrupted; a task still running after
        // the bound keeps its lease, and (ReleaseInUse) this load's storage holds, until it has wholly exited.
        // No switch begins from now on, and a pending worker start is superseded.
        starts.Close();
        Task? switchRunning;
        lock (gate)
            switchRunning = switchTask;
        var tasks = new[] { worker, passWorker, Preferences.Running, switchRunning }.Concat(RunningWorkers()).Where(task => task is not null)
            .Select(task => task!).ToArray();
        try
        {
            if (tasks.Length != 0)
                Task.WaitAll(tasks, UnloadWait);
        }
        catch (AggregateException)
        {
            // Each task reports its own failure where it can; the next load recovers (journal, open entries, a Running pass record).
        }
        if (worker is { IsCompleted: false })
            log("RSC storage: the move did not stop within the 5 s bound; a reload in this game process waits until it has.");
        if (passWorker is { IsCompleted: false })
            log("RSC storage: the compression pass did not stop within the 5 s bound (a file's native call may still be running); " +
                "a reload in this game process waits until it has.");
        if (tasks.Any(task => !task.IsCompleted && task != worker && task != passWorker && task != switchRunning))
            log("RSC storage: stored-file work did not stop within the 5 s bound (a file's native call may still be running); " +
                "this load's storage holds are kept until it has.");
        // A choice still pending is not saved; that is logged once as a Problem, and nothing claims it survives.
        // A confirmed decompression whose request was not recorded is said once too (an Off already saved stays saved).
        if (Preferences.AtUnload() is { } unsaved)
            log(unsaved);
    }

    /// <summary>
    /// The last unload step, after the human hosts have detached any
    /// retained files: the shared in-use lock is released. If it was detached
    /// with retained files, it stays open until the game exits.
    /// </summary>
    internal void ReleaseInUse()
    {
        // The slot, root and in-use holds protect the files needed by background workers,
        // preference changes and root switches. An operation can outlive the bounded unload wait.
        // Close admission and drain both current and retiring sessions before disposing their holds.
        // Keep the same protection through BC7 cleanup if settlement began before unload.
        // A detached conversion keeps its own protection until process exit.
        if (StorageDeferredRelease.After([.. RunningWorkers(), Preferences.Running, Operations.CloseAdmission(),
                Sessions.DrainForUnloadAsync(switchTask), HumanBc7Gate.UnloadKeeper], ReleaseHolds))
            log("RSC storage: this load's storage holds are kept until its stored-file work has stopped.");
    }

    /// <summary>
    /// The slot, then every session (each releases its root hold), then the
    /// in-use hold; once. Handles detached with retained files stay open.
    /// </summary>
    private void ReleaseHolds()
    {
        if (Interlocked.Exchange(ref released, 1) != 0)
            return;
        Interlocked.Exchange(ref slot, null)?.Dispose();
        Interlocked.Exchange(ref loadRootHold, null)?.Dispose();
        foreach (var session in Sessions.Close())
            session.Dispose();
        Interlocked.Exchange(ref inUse, null)?.Dispose();
    }

    /// <summary>The drain's bound: operations in flight must finish within it.</summary>
    internal static readonly TimeSpan DrainBound = TimeSpan.FromSeconds(30);

    /// <summary>How long the old worker's task is awaited at the handoff (step 6).</summary>
    internal static readonly TimeSpan WorkerHandoff = TimeSpan.FromSeconds(5);

    internal const string OtherGame =
        "another game is using RSC storage; close it and try again (older builds of RSC take no slot and are not seen: do not run them on this storage at the same time)";

    internal const string StorageBusy = "storage busy; try again";

    internal bool Switching => starts.Switching;

    /// <summary>
    /// Raised by a finished Scan/Refresh and by a data root change: Appearances
    /// reads the saved-look list again when it next draws (through its own step).
    /// </summary>
    internal int ListGeneration => Volatile.Read(ref listGeneration);

    /// <summary>Cancelled at unload: Settings links its own scans and actions to it.</summary>
    internal CancellationToken Stopping => stopping.Token;

    /// <summary>The last switch's step or outcome, for Settings.</summary>
    internal string? SwitchText
    {
        get
        {
            lock (gate)
                return switchText;
        }
    }

    private void SwitchSays(string text)
    {
        lock (gate)
            switchText = text;
    }

    /// <summary>
    /// The location a switch starts from: the current session's commit, or,
    /// while storage is unavailable, the record on disk (a switch away from a
    /// missing drive needs no reload). Null when there is none to read.
    /// </summary>
    private StorageCommitRecord? SwitchBasis()
    {
        if (Sessions.Current is { } session)
            return session.Commit;
        try
        {
            return StorageFiles.Read(Layout.CommitPath, out StorageCommitRecord? commit) == StorageReadStatus.Read ? commit : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Step 2 of the flow: the redirect's checks, read
    /// only. <paramref name="modFolder"/> is Penumbra's mod folder, read once
    /// on the framework thread by the caller. A hand copy of a known catalogue
    /// is reported (<paramref name="isHandCopy"/>), and accepted only with
    /// <paramref name="separateCopy"/>. Null when the root may be used.
    /// </summary>
    internal string? CheckRoot(string root, string? modFolder, bool separateCopy, out bool isHandCopy)
    {
        isHandCopy = false;
        if (Startup.InstallId is not { } id)
            return "This installation's id is not in place yet; reload the plugin first.";
        if (SwitchBasis() is not { } active)
            return "The storage location record could not be read; choose the first data root instead.";
        if (MoveRunning || PassRunning)
            return "A copy of saved looks or a compression pass is running; try again when it has finished.";
        // A load that started a copy or a compression pass composed no saved-look run for it: a switch would leave it half composed.
        if (Startup.Kind is StorageStartupKind.MoveStarting or StorageStartupKind.CompressionStarting)
            return "This load started a copy of saved looks or a compression pass; reload the plugin, then change the data root.";
        try
        {
            return StorageLiveSwitch.Validate(Layout, id, root, active, Forbidden, modFolder, StorageDestination.LocalFixedDrive, separateCopy, out isHandCopy);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return $"That folder could not be checked ({exception.GetType().Name}).";
        }
    }

    /// <summary>
    /// Step 3: the read-only scan of a validated root
    /// (off the framework thread). It creates, writes and deletes nothing, and
    /// takes no lock on the root. Its figures are only shown.
    /// </summary>
    internal StorageScanResult ScanRoot(string root, CancellationToken cancellationToken)
    {
        var full = StorageLayout.Normalize(root);
        var claimed = Startup.InstallId is { } id && Directory.Exists(full) && StorageRootAccess.ReadOwner(full, out var owner) == StorageReadStatus.Read &&
            owner == id;
        return new StorageRootScanner(Layout, process, StorageNative.JournalCleanup.Presence)
            .Scan(full, AppearanceBlobCache.DefaultLimitBytes, claimed, StorageRootScanner.DefaultBound, cancellationToken);
    }

    /// <summary>
    /// Step 4, "Use this data root", off the framework
    /// thread: validate again, prepare the target and compose its prospective
    /// session, check the other game processes, set the latch and drain (30 s),
    /// take the maintenance byte and check again, commit, then make the new
    /// session current and hand the worker off. <paramref name="mode"/> is
    /// the mode the scan found (a mode already recorded is kept). Before the
    /// commit, a refusal, a cancellation or an unload undoes everything and
    /// leaves the target's existing files as they were. Null when the new root
    /// is in use.
    /// </summary>
    internal Task<string?> SwitchAsync(string root, StorageRootMode mode, bool separateCopy, string? modFolder, CancellationToken cancellationToken)
    {
        Task<string?> task;
        lock (gate)
        {
            // Under the gate, with the unload's flag: either the unload sees this task and waits for it, or this switch sees
            // the unload and never starts.
            if (shutDown)
                return Task.FromResult<string?>("The plugin is unloading.");
            // A new switch takes any pending start of an earlier switch's worker in the same step (A to B to C: B's worker does
            // not start after C commits). If this switch then ends without a commit, that start is armed again.
            if (!starts.TryBeginSwitch(out var tookPending))
                return Task.FromResult<string?>("A data root change is already running.");
            task = Task.Run(() => RunSwitchAsync(root, mode, separateCopy, modFolder, tookPending, cancellationToken));
            switchTask = task;
        }
        return task;
    }

    private async Task<string?> RunSwitchAsync(string root, StorageRootMode mode, bool separateCopy, string? modFolder, bool tookPending,
        CancellationToken cancellationToken)
    {
        var committed = false;
        try
        {
            var refusal = await SwitchCoreAsync(root, mode, separateCopy, modFolder, () => committed = true, cancellationToken).ConfigureAwait(false);
            SwitchSays(refusal is null ? "Saved looks and downloads now use the chosen data root. Nothing was moved, copied or deleted."
                : $"The data root was not changed: {refusal.TrimEnd('.')}.");
            return refusal;
        }
        catch (OperationCanceledException)
        {
            SwitchSays("The data root change was cancelled; nothing changed.");
            return "The data root change was cancelled.";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SwitchSays($"The data root change failed ({exception.GetType().Name}).");
            return $"The data root change failed ({exception.GetType().Name}).";
        }
        finally
        {
            // A start that became ready during the switch runs now; one this switch took is armed again if it did not commit.
            Task? running;
            lock (gate)
                running = backgroundTask;
            starts.EndSwitch(committed, tookPending, running, StartCurrentWorker);
        }
    }

    /// <summary>A deferred start: the worker of the session current when it runs (StartWorker admits only the published one).</summary>
    private void StartCurrentWorker()
    {
        if (!shutDown && Sessions.Current is { } current)
            StartWorker(current);
    }

    private async Task<string?> SwitchCoreAsync(string root, StorageRootMode mode, bool separateCopy, string? modFolder, Action onCommit,
        CancellationToken cancellationToken)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, cancellationToken);
        var token = cancel.Token;
        if (transferFactory is not { } factory)
            return "appearances are unavailable for this load; reload the plugin";
        if (Startup.InstallId is not { } id)
            return "this installation's id is not in place yet; reload the plugin first";
        if (ProbeHolding())
            return "the weapon visibility probe holds saved-look files; remove its actor first";
        var notes = new List<string>();
        // 1. Validate again.
        SwitchSays("Checking the data root...");
        if (CheckRoot(root, modFolder, separateCopy, out _) is { } invalid)
            return invalid;
        var active = SwitchBasis()!;
        var old = Sessions.Current;
        // An unavailable load takes the in-use lock and a slot (with the maintenance byte) first, as a load does.
        StorageLockHold? takenInUse = null;
        StorageSlotHold? takenSlot = null;
        StorageSession? prospective = null;
        StorageOperations.Latch? latch = null;
        IDisposable? gateEntry = null;
        StorageLockHold? maintenance = null;
        AppearanceCacheMode? oldMode = null;
        var committed = false;
        try
        {
            if (old is null)
            {
                if (Volatile.Read(ref inUse) is null && (takenInUse = locks.TryInUse(exclusive: false)) is null)
                    return StorageBusy;
                if (Volatile.Read(ref slot) is null)
                {
                    takenSlot = StorageSlotUse.Begin(slots, Roots.Wait, Roots.UtcNow, out var slotRefusal);
                    if (takenSlot is null)
                        return slotRefusal;
                }
            }
            token.ThrowIfCancellationRequested();
            // 1 and 2: the claim (an owned root only gets its shared hold), the mode recorded first, RSC's empty layout and a catalogue id.
            SwitchSays("Preparing the data root...");
            var target = StorageLiveSwitch.Prepare(Layout, Roots, id, root, mode, separateCopy, notes, out var refusal);
            if (target is null)
                return refusal;
            var next = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, active.Generation + 1, target.Root, target.CatalogueId);
            // 2. The prospective session: a complete count, nothing deleted whatever the root's mode; refusals probed, never cleared.
            try
            {
                var cache = new AppearanceBlobCache(Layout.Cache(target.Root), AppearanceBlobCache.DefaultLimitBytes, AppearanceCacheMode.Prospective);
                var refusals = StorageSessionRefusals.Probe(Layout.Catalogue(target.Root), process, StorageNative.JournalCleanup, mayClear: false,
                    HumanCatalogueRetentionMarker.IsSet(process, out var markedCount), markedCount);
                prospective = new StorageSession(next, Layout.Catalogue(target.Root), target.Mode, target.Owned, cache, factory(cache), refusals, target.Hold);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                target.Hold.Dispose();
                return $"the download cache there could not be counted in full ({exception.GetType().Name})";
            }
            // 3. Other game processes: an early check, saving a pointless drain.
            var ownSlot = (takenSlot ?? Volatile.Read(ref slot))?.Slot ?? -1;
            if (slots.OtherSlotsInUse(ownSlot, StorageRetainedSlots.Read(process)))
                return OtherGame;
            token.ThrowIfCancellationRequested();
            // 4. The latch, then one foreground entry in the gate (the worker finishes its current file and pauses), then the drain.
            SwitchSays("Waiting for storage work in progress to finish...");
            latch = Operations.TryLatch();
            if (latch is null)
                return "a data root change is already running";
            var deadline = DateTime.UtcNow + DrainBound;
            TimeSpan Left()
            {
                var left = deadline - DateTime.UtcNow;
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
            using (var bounded = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                bounded.CancelAfter(Left());
                try
                {
                    gateEntry = await StorageActivityGate.Shared.EnterAsync(bounded.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return StorageBusy;
                }
            }
            if (!await latch.WaitDrainedAsync(Left(), token).ConfigureAwait(false))
                return StorageBusy;
            // 4b. The old session's cache stops deleting on its own before the commit: a trim or
            // eviction already running holds the cache's eviction gate, so it has ended when this returns, and none starts
            // afterwards. Restored below if the switch does not commit.
            if (old is not null)
            {
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
                bounded.CancelAfter(Left());
                try
                {
                    oldMode = await old.MakeHandsOffAsync(bounded.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return StorageBusy;
                }
            }
            // 5. The maintenance byte (polled every 250 ms within the bound), the slots again, then the commit under the record lock.
            while ((maintenance = slots.TryMaintenance()) is null)
            {
                if (Left() <= TimeSpan.Zero)
                    return StorageBusy;
                await Task.Delay(StorageSlotUse.Poll, token).ConfigureAwait(false);
            }
            if (slots.OtherSlotsInUse(ownSlot, StorageRetainedSlots.Read(process)))
                return OtherGame;
            StorageCommitRecord? written;
            while (true)
            {
                using var record = locks.TryRecord();
                if (record is not null)
                {
                    // The last point of no change: an unload or a cancellation from here on refuses the switch.
                    token.ThrowIfCancellationRequested();
                    written = StorageLiveSwitch.Commit(Layout, active, target.Root, target.CatalogueId, Roots.UtcNow(), notes, out refusal,
                        writeFreshId: target.FreshId);
                    break;
                }
                if (Left() <= TimeSpan.Zero)
                    return StorageBusy;
                await Task.Delay(StorageSlotUse.Poll, token).ConfigureAwait(false);
            }
            if (written is null)
                return refusal;
            if (!StorageLiveSwitch.SameCommit(written, next))
            {
                // Defensive: the record names another location than the session was composed for; the next load decides.
                log("RSC storage: the data root change wrote an unexpected location record; reload the plugin.");
                return "the location record does not match the change; reload the plugin";
            }
            committed = true;
            onCommit();
            // 6. The new session becomes current, and the maintenance byte is released at once. Everything from here runs
            // whatever fails: the record has changed, so a failure below is logged and the worker handoff still runs.
            var current = prospective;
            prospective = null;
            // Published first, under the gate: from here no worker of an earlier session is admitted (a delayed start for one
            // is refused), and a worker admitted before is in backgroundTask when the handoff below reads it, so it is cancelled.
            lock (gate)
                starts.Publish(current);
            try
            {
                Sessions.MakeCurrent(current);
            }
            catch (ObjectDisposedException)
            {
                // Unload closed the sessions meanwhile (it waits for this task, so this is defensive): the new session and the
                // holds this switch took are released here; the next load uses the committed record.
                current.Dispose();
                takenSlot?.Dispose();
                takenInUse?.Dispose();
                log("RSC storage: the plugin unloaded while the data root changed; the new data root is used from the next load.");
                return null;
            }
            if (takenInUse is not null)
            {
                Volatile.Write(ref inUse, takenInUse);
                if (FileStorageLocks.StreamOf(takenInUse) is { } inUseStream)
                    StorageInUseRetention.Register(inUseStream);
                takenInUse = null;
            }
            if (takenSlot is not null)
            {
                Volatile.Write(ref slot, takenSlot);
                if (FileStorageSlots.StreamOf(takenSlot) is { } slotStream)
                    StorageInUseRetention.RegisterSlot(slotStream, takenSlot.Slot, process);
                takenSlot = null;
            }
            if (FileStorageLocks.StreamOf(target.Hold) is { } rootStream)
                StorageInUseRetention.Register(rootStream);
            maintenance.Dispose();
            maintenance = null;
            foreach (var note in notes)
                log("RSC storage: " + note);
            string? warning = null;
            // The old root's snapshots and folder notes are dropped first, so the new root's notes are kept and shown.
            ResetSnapshots();
            try
            {
                // The old session's cache stopped deleting before the commit (4b). The new one leaves prospective mode (a managed
                // root's clean-up runs now, before the latch is cleared, so no operation is in flight while temporary files are removed).
                await current.LeaveProspectiveAsync(CancellationToken.None).ConfigureAwait(false);
                // Folder compression is applied to the new location, from the committed record.
                // Apply the value and token from the preference record and log each diagnostic once.
                if (settingOn is not null && PreferenceCache.Refresh() is { Token: { } applying } now)
                    ApplyFolderCompression(now.On, stillCurrent: () => PreferenceCache.IsCurrent(applying));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                warning = $"the data root was changed, but its clean-up did not finish ({exception.GetType().Name}); reload the plugin if " +
                    "saved looks or downloads do not work";
                log("RSC storage: " + warning + ".");
            }
            Interlocked.Increment(ref listGeneration);
            // The worker handoff: the old worker's own token is cancelled and its task awaited (5 s); the gate entry is kept until
            // it has ended, so it cannot open a file; then the new session's worker starts.
            var entry = gateEntry;
            gateEntry = null;
            await HandOffWorkerAsync(current, entry!).ConfigureAwait(false);
            if (warning is not null)
                lock (gate)
                    workMessage = char.ToUpperInvariant(warning[0]) + warning[1..] + ".";
            return null;
        }
        finally
        {
            // Not committed: the old session stays current, and its cache returns to the mode it had before the latch is cleared.
            if (!committed && old is not null && oldMode is { } previous)
                await old.RestoreModeAsync(previous).ConfigureAwait(false);
            // Every path: the latch is cleared (the waiting operations continue, in the new session after a commit).
            latch?.Dispose();
            maintenance?.Dispose();
            gateEntry?.Dispose();
            if (!committed)
            {
                prospective?.Dispose();
                takenSlot?.Dispose();
                takenInUse?.Dispose();
            }
        }
    }

    private async Task HandOffWorkerAsync(StorageSession current, IDisposable entry)
    {
        Task? oldTask;
        CancellationTokenSource? oldCancel;
        lock (gate)
        {
            // A deferred start may have admitted the new session's worker after the publication (the earlier
            // worker had ended). It is the current worker: not cancelled, not started again.
            if (!StorageWorkerStarts.NeedsHandOff(current, backgroundSession))
            {
                entry.Dispose();
                return;
            }
            oldTask = backgroundTask;
            oldCancel = backgroundCancel;
        }
        oldCancel?.Cancel();
        if (oldTask is null || oldTask.IsCompleted || await Task.WhenAny(oldTask, Task.Delay(WorkerHandoff)).ConfigureAwait(false) == oldTask)
        {
            entry.Dispose();
            StartWorker(current);
            return;
        }
        // Not ended within 5 s: the latch is cleared by the caller; the entry stays until the old task ends, then the new worker
        // starts if its session is still current (at once, or when a switch running then ends). A new switch supersedes it.
        lock (gate)
            workMessage = "Stored-file work will start at the new data root shortly.";
        starts.StartWhenEnded(oldTask, () =>
        {
            if (!shutDown && ReferenceEquals(Sessions.Current, current))
                StartWorker(current);
        }, entry);
    }

    private void ResetSnapshots()
    {
        workState.Reset();
        upgradeNotice.Reset();
        knownLocations.Reset();
        oldDownloads.Reset();
        clearPending.Reset();
        lock (gate)
            folderNotes = [];
    }

    /// <summary>
    /// A leftover <c>storage-redirect.json</c> (a test or development build's):
    /// shown, never applied. Its root, if readable. Read at most every 2 s.
    /// </summary>
    internal (bool Present, string? Root) LeftoverRedirect() => leftoverRedirect.Get(() =>
    {
        try
        {
            return StorageLiveSwitch.LeftoverRedirect(Layout, out var root) ? (true, root) : (false, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (false, null);
        }
    });

    /// <summary>
    /// True when a location record exists to switch from (the current
    /// session's, or the record on disk while storage is unavailable). False:
    /// only a first data root can be chosen (<see cref="ChooseFirstRoot"/>).
    /// Reads the record when no session is current; call it on a click only.
    /// </summary>
    internal bool HasLocationRecord() => SwitchBasis() is not null;

    /// <summary>"Dismiss" a leftover redirect record (RSC's own configuration, not content). True when none remains.</summary>
    internal bool DismissRedirect()
    {
        try
        {
            return StorageLiveSwitch.DismissRedirect(Layout);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            leftoverRedirect.Reset();
        }
    }

    /// <summary>
    /// One top-level storage operation in the current session, for an
    /// explicit action off the framework thread: it waits while a switch holds
    /// the latch, then works in the session current at that moment.
    /// </summary>
    private async Task<string> InSessionAsync(Func<StorageSession, Task<string>> work, CancellationToken cancellationToken)
    {
        using var operation = await Operations.EnterAsync(cancellationToken).ConfigureAwait(false);
        using var use = Sessions.Capture();
        if (use is null)
            return "Saved looks and downloads are unavailable at this load.";
        if (MoveRunning || PassRunning)
            return "A copy of saved looks or a compression pass is running; try again when it has finished.";
        return await work(use.Session).ConfigureAwait(false);
    }

    /// <summary>
    /// Scan/Refresh: the download cache's index is
    /// rebuilt (within its bound; an unfinished rebuild swaps nothing and
    /// keeps every new reservation refused until a complete recount), then the
    /// read-only scanner runs. Nothing is deleted. The saved-look list is read
    /// again by the caller.
    /// </summary>
    internal async Task<(AppearanceCacheRebuild? Rebuild, StorageScanResult? Scan, string? Refusal)> ScanAndRefreshAsync(CancellationToken cancellationToken)
    {
        AppearanceCacheRebuild? rebuild = null;
        StorageScanResult? scan = null;
        var refusal = await InSessionAsync(async session =>
        {
            rebuild = await session.Cache.RebuildIndexAsync(AppearanceBlobCache.RebuildBound, cancellationToken).ConfigureAwait(false);
            var claimed = session.Owned;
            var root = session.Root ?? Layout.ConfigDirectory;
            scan = session.Root is null
                ? null
                : new StorageRootScanner(Layout, process, StorageNative.JournalCleanup.Presence)
                    .Scan(root, AppearanceBlobCache.DefaultLimitBytes, claimed, StorageRootScanner.DefaultBound, cancellationToken);
            return string.Empty;
        }, cancellationToken).ConfigureAwait(false);
        if (refusal.Length == 0)
            Interlocked.Increment(ref listGeneration);
        return (rebuild, scan, refusal.Length == 0 ? null : refusal);
    }

    /// <summary>"Clear unused downloads" (section 7), confirmed: unused cache entries only.</summary>
    internal Task<string> ClearUnusedDownloadsAsync(CancellationToken cancellationToken) => InSessionAsync(async session =>
        Removed("unused download(s)", await session.Cache.ClearUnusedAsync(cancellationToken).ConfigureAwait(false)), cancellationToken);

    /// <summary>"Remove damaged downloads" (section 7), confirmed: the entries verification marked unusable here.</summary>
    internal Task<string> RemoveDamagedDownloadsAsync(CancellationToken cancellationToken) => InSessionAsync(async session =>
        Removed("damaged download(s)", await session.Cache.RemoveDamagedAsync(cancellationToken).ConfigureAwait(false)), cancellationToken);

    /// <summary>"Remove leftover temporary files" (section 7), confirmed: RSC's own temporary names in the cache's and the store's folders.</summary>
    internal Task<string> RemoveLeftoverTemporaryFilesAsync(CancellationToken cancellationToken) => InSessionAsync(async session =>
    {
        var cache = await session.Cache.RemoveLeftoverTemporaryFilesAsync(cancellationToken).ConfigureAwait(false);
        var store = session.Store().RemoveLeftoverTemporaryFiles();
        return $"Removed {cache.Removed + store} leftover temporary file(s); nothing else was touched.";
    }, cancellationToken);

    /// <summary>What "Let RSC manage this data root" would remove at its first trim, at most (for the confirmation).</summary>
    internal long BytesAboveLimit => Sessions.Current?.Cache.BytesAboveLimit ?? 0;

    /// <summary>
    /// "Let RSC manage this data root" (section 7), confirmed: the mode is
    /// recorded as managed, then the cache trims to its limit and verification
    /// removes damaged entries again, as on any managed root.
    /// </summary>
    internal Task<string> ManageRootAsync(CancellationToken cancellationToken) => InSessionAsync(async session =>
    {
        if (session.Root is not { } root)
            return "The settings folder's default is always managed.";
        // The last point a cancellation refuses: once the mode is recorded, the cache follows it (no token from here on).
        cancellationToken.ThrowIfCancellationRequested();
        if (!StorageRootModes.Set(Layout, root, StorageRootMode.Managed, Roots.UtcNow()))
            return "The data root's mode could not be recorded; nothing changed.";
        return Removed("download(s) above the limit", await session.Cache.ManageAsync(CancellationToken.None).ConfigureAwait(false)) +
            " RSC manages this data root from now on.";
    }, cancellationToken);

    /// <summary>
    /// "Clear the stale retention record" (section 4, step 2), confirmed: the
    /// guarded clear a managed load makes (only a record whose process is
    /// positively absent, only the bytes probed), then the session's refusals
    /// are probed again.
    /// </summary>
    internal Task<string> ClearStaleRetentionAsync(CancellationToken cancellationToken) => InSessionAsync(session =>
    {
        var state = HumanCatalogueJournal.ClearStale(session.CatalogueRoot, process, StorageNative.JournalCleanup);
        session.Refresh(StorageSessionRefusals.Probe(session.CatalogueRoot, process, StorageNative.JournalCleanup, mayClear: false,
            HumanCatalogueRetentionMarker.IsSet(process, out var markedCount), markedCount));
        return Task.FromResult(state == HumanCatalogueJournalState.Cleared
            ? "The stale retention record was cleared."
            : "The retention record was not cleared: its process may still be running, or it changed.");
    }, cancellationToken);

    private static string Removed(string what, AppearanceCacheTrim trim) =>
        $"Removed {trim.Removed} {what} ({trim.RemovedBytes} bytes); {trim.Kept} kept.";

    /// <summary>
    /// Penumbra's mod folder through its <c>GetModDirectory</c> read (the
    /// one already on the allowlist); null when Penumbra is not ready or
    /// reports none, so the root is refused rather than accepted unchecked.
    /// </summary>
    internal static Func<string?> PenumbraModFolder(IDalamudPluginInterface pluginInterface)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        var read = new Penumbra.Api.IpcSubscribers.GetModDirectory(pluginInterface);
        return () =>
        {
            try
            {
                return read.Invoke();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return null;
            }
        };
    }

    /// <summary>
    /// The folders a chosen root may not overlap: every plugin's settings, this
    /// plugin's installed files, Dalamud, and the game. A drive's root is never
    /// added (it would refuse the whole drive).
    /// </summary>
    internal static IReadOnlyList<string> ForbiddenRoots(IDalamudPluginInterface pluginInterface, string configDirectory)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        var found = new List<string>();
        void Add(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
                return;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (!string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? string.Empty), StringComparison.OrdinalIgnoreCase))
                found.Add(full);
        }
        try
        {
            Add(Path.GetDirectoryName(configDirectory));
            Add(pluginInterface.AssemblyLocation.DirectoryName);
            Add(Path.GetDirectoryName(typeof(IDalamudPluginInterface).Assembly.Location));
            var game = Path.GetDirectoryName(Environment.ProcessPath);
            Add(game);
            Add(Path.GetDirectoryName(game));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
        }
        return found;
    }
}
