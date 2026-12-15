using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// Each BC7 lease holds two resources for the duration of the save. They are the
/// lock's shared handle plus one use of the save's captured storage session
/// (which keeps that root's shared <c>rsc-root.lock</c>). It has two kinds of
/// holder: the consumer (the save's foreground step, from creation until it
/// releases) and each native writer (a Penumbra task, from just before the
/// converter is invoked until that task ends). Native completion ends only
/// that holder. Whichever holder releases last settles the lease, exactly
/// once: owner.json is marked Ready, the shared handle is closed, the cleanup
/// procedure runs against the captured root, then the session use is
/// released. <see cref="Detach"/> (unload) wins over a later release: the
/// handles stay open until the game exits and nothing is settled.
/// <para>Claiming a lease for cleanup and
/// finishing it are separate. <see cref="IsSettled"/> is true only once the
/// settlement has finished (cleanup done and the session use released);
/// <see cref="Settlement"/> completes then. A detach after the claim is
/// refused (<see cref="HumanBc7DetachResult.Settling"/>): unload then keeps
/// the storage holds until <see cref="Settlement"/> completes, by the
/// deferred-release rule, instead of closing the root hold under it.</para>
/// Thread safe.
/// </summary>
public sealed class HumanBc7Lease
{
    private readonly object gate = new();
    private readonly StorageLockHold lockHold;
    private readonly StorageSessionUse? sessionUse;
    private readonly HumanBc7Ownership ownership;
    private readonly Func<FileStream, bool> detacher;
    private readonly Action<HumanBc7Lease> settled;
    private readonly Action<HumanBc7Lease, HumanBc7SettleStep>? step;
    private readonly TaskCompletionSource settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int holders;
    private bool claimed;
    private bool finished;
    private bool detached;
    private bool nativeStopped;

    /// <param name="lockHold">The lease lock, created new and shared, with its ownership record written.</param>
    /// <param name="sessionUse">The lease's own use of the captured session (null only in tests that run without one).</param>
    /// <param name="convertFolder">The captured root's <c>convert/</c>; cleanup never uses another.</param>
    /// <param name="detacher">Unload: keeps one handle open until the game exits (production: <see cref="HumanCatalogueHoldSet.DetachHandle"/>).</param>
    /// <param name="settled">Called once, after cleanup, when the lease is settled (not when detached).</param>
    /// <param name="step">Test seam only: called on the settling thread at each <see cref="HumanBc7SettleStep"/> (production: null).</param>
    internal HumanBc7Lease(StorageLockHold lockHold, StorageSessionUse? sessionUse, string convertFolder, HumanBc7Ownership ownership,
        Func<FileStream, bool> detacher, Action<HumanBc7Lease> settled, Action<HumanBc7Lease, HumanBc7SettleStep>? step = null)
    {
        this.step = step;
        this.lockHold = lockHold ?? throw new ArgumentNullException(nameof(lockHold));
        this.sessionUse = sessionUse;
        ConvertFolder = convertFolder ?? throw new ArgumentNullException(nameof(convertFolder));
        this.ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
        this.detacher = detacher ?? throw new ArgumentNullException(nameof(detacher));
        this.settled = settled ?? throw new ArgumentNullException(nameof(settled));
        // The consumer holds the lease from its creation.
        holders = 1;
        Consumer = new Holder(this);
    }

    public string Id => ownership.Id;

    public string ConvertFolder { get; }

    public string Workspace => HumanBc7Workspaces.WorkspacePath(ConvertFolder, Id);

    /// <summary>The consumer's hold: released once, when the save no longer reads the workspace (after the entry write or refusal).</summary>
    public IDisposable Consumer { get; }

    /// <summary>The cleanup's outcome, once settled; null before.</summary>
    public HumanBc7CleanupOutcome? Outcome { get; private set; }

    /// <summary>True once the settlement has <b>finished</b>: cleanup done and the session use (and with it the root's protection) released.</summary>
    public bool IsSettled
    {
        get
        {
            lock (gate)
                return finished;
        }
    }

    /// <summary>True from the claim of the settlement until it has finished.</summary>
    public bool IsSettling
    {
        get
        {
            lock (gate)
                return claimed && !finished;
        }
    }

    /// <summary>Completes once the settlement has finished (never for a detached lease).</summary>
    public Task Settlement => settlement.Task;

    public bool IsDetached
    {
        get
        {
            lock (gate)
                return detached;
        }
    }

    /// <summary>
    /// A native writer's hold, taken <b>before</b> the converter is invoked.
    /// Null once the lease is settled or detached: the caller must then not invoke it.
    /// </summary>
    public IDisposable? TryAddNative()
    {
        lock (gate)
        {
            if (claimed || detached || nativeStopped || holders == 0)
                return null;
            holders++;
        }
        return new Holder(this);
    }

    /// <summary>
    /// Unload: keeps the lock's handle and the session's root hold open until
    /// the game exits, so no cleanup can touch the workspace while a native
    /// writer or the consumer may still use it. A later release then settles
    /// nothing and closes nothing. Once the settlement is claimed, nothing is
    /// detached: <see cref="HumanBc7DetachResult.Settling"/> (the caller keeps
    /// the storage holds until <see cref="Settlement"/> completes) or
    /// <see cref="HumanBc7DetachResult.Settled"/>.
    /// </summary>
    public HumanBc7DetachResult Detach()
    {
        lock (gate)
        {
            if (finished)
                return HumanBc7DetachResult.Settled;
            if (claimed)
                return HumanBc7DetachResult.Settling;
            if (detached)
                return HumanBc7DetachResult.Detached;
            detached = true;
        }
        var kept = Keep(FileStorageLocks.StreamOf(lockHold));
        if (sessionUse?.Session.TakeRootHold() is { } root)
            kept &= Keep(FileStorageLocks.StreamOf(root));
        return kept ? HumanBc7DetachResult.Detached : HumanBc7DetachResult.DetachedNotKept;
    }

    /// <summary>
    /// Unload started during construction. Refuse the save before calling Penumbra.
    /// Keep the root protected until the consumer releases the lease and cleanup finishes.
    /// No new conversion can start in this state.
    /// </summary>
    internal void StopNative()
    {
        lock (gate)
            nativeStopped = true;
    }

    /// <summary>True once <see cref="StopNative"/> ran: the save must not copy or convert another file.</summary>
    internal bool NativeStopped
    {
        get
        {
            lock (gate)
                return nativeStopped;
        }
    }

    private bool Keep(FileStream? stream)
    {
        if (stream is null)
            return true;
        try
        {
            return detacher(stream);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private void Release()
    {
        lock (gate)
        {
            holders--;
            if (holders > 0 || claimed || detached)
                return;
            claimed = true;
        }
        Settle();
    }

    private void Settle()
    {
        try
        {
            Step(HumanBc7SettleStep.Claimed);
            // 1. Ready, by atomic rename; a failure here only leaves Converting, which cleanup accepts.
            try
            {
                HumanBc7Workspaces.WriteOwnerState(Workspace, new HumanBc7OwnerState(HumanBc7OwnerState.CurrentFormat, ownership.Id,
                    ownership.CatalogueId, ownership.ProcessId, ownership.ProcessStartTicksUtc, HumanBc7OwnerState.Ready));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
            // 2. The shared handle closes: nothing of this save reads or writes the workspace any more.
            lockHold.Dispose();
            Step(HumanBc7SettleStep.LockClosed);
            // 3. Cleanup against the captured root (a sweep that wins does it instead). It never throws into the
            // holder's release: a release runs after a written entry, and must not turn that save into a failure.
            try
            {
                Outcome = HumanBc7Workspaces.Cleanup(ConvertFolder, ownership.Id, ownership.CatalogueId);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Outcome = HumanBc7CleanupOutcome.Failed;
            }
        }
        finally
        {
            // 4. Then the session use, and with it the root hold. Only then is the lease settled, and unload's deferred
            // release (which waits for Settlement) may close the root hold.
            sessionUse?.Dispose();
            lock (gate)
                finished = true;
            try
            {
                settled(this);
            }
            finally
            {
                settlement.TrySetResult();
            }
        }
    }

    private void Step(HumanBc7SettleStep at)
    {
        try
        {
            step?.Invoke(this, at);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
    }

    /// <summary>One holder's release, once.</summary>
    private sealed class Holder(HumanBc7Lease lease) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                lease.Release();
        }
    }
}

/// <summary>
/// "Timeouts and other limits": one BC7 save at a time in this
/// game process, including one still settling on an old root and one
/// detached at an earlier unload. This load's state is static; a detached
/// lease is also recorded in the process's <see cref="AppDomain"/> data (a
/// plain boolean, which outlives the plugin's unload), so a later load refuses
/// BC7 until the game restarts, whichever root it uses. The sweep's
/// same-process check remains as a second guard for the captured root.
/// </summary>
public static class HumanBc7Gate
{
    /// <summary>The process-wide record of a lease detached at unload (AppDomain data: a boolean, never an RSC type).</summary>
    internal const string DetachedKey = "RSyncStageCraft.Bc7LeaseDetached";

    private static readonly object Gate = new();
    private static HumanBc7Lease? active;
    private static bool reserved;
    private static bool closed;
    private static Task? keeper;
    private static TaskCompletionSource? reservation;

    /// <summary>True when this game process detached a BC7 lease at an earlier (or this) unload: BC7 waits for a game restart.</summary>
    public static bool DetachedInThisProcess => AppDomain.CurrentDomain.GetData(DetachedKey) is true;

    /// <summary>Reserves the one BC7 save; false while another is running or settling, or after unload.</summary>
    public static bool TryReserve()
    {
        lock (Gate)
        {
            if (reserved || closed)
                return false;
            reserved = true;
            // Protect construction before any folder access. Attach transfers the reservation to the lease.
            // Free ends it if construction fails. UnloadKeeper waits for either path.
            reservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    /// <summary>
    /// The reservation's lease, once created: protection passes from the
    /// reservation to the lease. After unload has closed the gate (a save
    /// reserved before unload and still creating its lease, while unload's
    /// keeper waits for the reservation), no native writer may start, and the
    /// reservation ends only when the lease has settled: its workspace is
    /// cleaned up under the root that unload keeps until then.
    /// </summary>
    internal static void Attach(HumanBc7Lease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        bool late;
        TaskCompletionSource? reserving;
        lock (Gate)
        {
            active = lease;
            late = closed;
            reserving = reservation;
        }
        if (!late)
        {
            reserving?.TrySetResult();
            return;
        }
        lease.StopNative();
        _ = lease.Settlement.ContinueWith(static (_, state) => ((TaskCompletionSource?)state)?.TrySetResult(), reserving,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Ends the reservation: when the lease is settled, or when a save ends before creating one.</summary>
    internal static void Free(HumanBc7Lease? lease)
    {
        TaskCompletionSource? reserving = null;
        lock (Gate)
        {
            if (lease is not null && !ReferenceEquals(active, lease))
                return;
            active = null;
            reserved = false;
            // A save that ends before creating a lease ends its reservation's protection here (a lease's ends at Attach,
            // or, when attached after unload, when it has settled).
            if (lease is null)
                reserving = reservation;
        }
        reserving?.TrySetResult();
    }

    /// <summary>
    /// Unload: closes the gate (no new reservation; a lease attached later
    /// starts no conversion and settles under the kept holds), then detaches the active lease unless its
    /// settlement is claimed. A settlement already claimed is never detached:
    /// it is <see cref="UnloadKeeper"/>, which the storage run's deferred
    /// release waits for before it closes any session's root hold. Never waits.
    /// </summary>
    public static HumanBc7DetachResult DetachAtUnload()
    {
        HumanBc7Lease? lease;
        lock (Gate)
        {
            closed = true;
            lease = active;
            // The reservation covers the sweep and workspace creation, even before a lease exists.
            // Keep the storage holds until the reservation ends or the attached lease settles.
            if (lease is null && reservation is { Task.IsCompleted: false } reserving)
            {
                keeper = reserving.Task;
                return HumanBc7DetachResult.Reserving;
            }
        }
        if (lease is null)
            return HumanBc7DetachResult.Settled;
        var result = DetachLease(lease);
        if (result == HumanBc7DetachResult.Settling)
        {
            lock (Gate)
                keeper = lease.Settlement;
        }
        return result;
    }

    /// <summary>
    /// Unload: the settlement claimed before unload, while it has not finished;
    /// null otherwise. The storage run releases its holds (the sessions' root
    /// holds among them) only after it has ended.
    /// </summary>
    public static Task? UnloadKeeper
    {
        get
        {
            lock (Gate)
                return keeper is { IsCompleted: false } running ? running : null;
        }
    }

    private static HumanBc7DetachResult DetachLease(HumanBc7Lease lease)
    {
        var result = lease.Detach();
        if (result is HumanBc7DetachResult.Detached or HumanBc7DetachResult.DetachedNotKept)
            AppDomain.CurrentDomain.SetData(DetachedKey, true);
        return result;
    }

    /// <summary>Test seam: forget any reservation, the closed gate and the process record (tests only; production frees through settlement).</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            active = null;
            reserved = false;
            closed = false;
            keeper = null;
            reservation = null;
        }
        AppDomain.CurrentDomain.SetData(DetachedKey, null);
    }
}

public enum HumanBc7DetachResult
{
    /// <summary>Detached now (or earlier): its handles stay open until the game exits.</summary>
    Detached,

    /// <summary>Detached, but a handle could not be kept open (it may have closed): reported.</summary>
    DetachedNotKept,

    /// <summary>The settlement was claimed and is still running: nothing was detached; the storage holds wait for it.</summary>
    Settling,

    /// <summary>Nothing to do: no lease, or it has settled.</summary>
    Settled,

    /// <summary>
    /// A reservation had no lease yet (sweeping or creating its workspace): nothing was detached; the storage holds wait
    /// for it to end, or, if its lease is attached after unload, for that lease to settle (no conversion starts).
    /// </summary>
    Reserving,
}

/// <summary>Test seam: the points of a reservation's construction a test may pause at.</summary>
public enum HumanBc7ConstructionStep
{
    /// <summary>Right after the reservation, before any folder work (convert/, the sweep).</summary>
    Reserved,

    /// <summary>In the lease's creation: the lock and the session use taken, before the workspace folder and owner.json.</summary>
    WorkspaceCreating,

    /// <summary>The lease created (its workspace published), before it is attached.</summary>
    BeforeAttach,
}

/// <summary>Test seam: the points of a settlement a test may pause at.</summary>
public enum HumanBc7SettleStep
{
    /// <summary>Right after the claim, before owner.json is marked Ready.</summary>
    Claimed,

    /// <summary>After the shared handle closed, before cleanup.</summary>
    LockClosed,
}
