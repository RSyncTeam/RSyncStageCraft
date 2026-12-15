namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// The count of top-level storage
/// operations and the switch's latch. A top-level operation is counted once,
/// where it starts (a saved look's capture, save, rename or delete; a share,
/// publication, unshare or editor send; any other appearance authoring call;
/// an HV-6 preparation from its download to its hold; a compression setting
/// change; Scan/Refresh; an explicit cache action). It is separate from
/// <see cref="StorageActivityGate"/>, which nested calls enter again.
/// <list type="bullet">
/// <item>The latch check and the count's increment are one atomic step (one
/// lock), so no operation starts unseen after the latch is set.</item>
/// <item>On the framework thread an operation only checks (<see cref="TryEnter"/>):
/// one that finds the latch set is queued by the caller's scheduler and never
/// waits there. Elsewhere it may wait (<see cref="EnterAsync"/>).</item>
/// <item>One switch holds the latch at a time. It waits for the count to reach
/// zero, within its bound; every operation in flight finishes in the session
/// it started in, and nothing is cancelled.</item>
/// </list>
/// Thread safe.
/// </summary>
public sealed class StorageOperations
{
    private readonly object sync = new();
    private int active;
    private TaskCompletionSource? closing;

    // Unload owns this signal separately from a live switch's temporary latch.
    public Task CloseAdmission()
    {
        lock (sync)
        {
            closing ??= NewSignal();
            if (active == 0)
                closing.TrySetResult();
            released.TrySetResult();
            return closing.Task;
        }
    }
    private Latch? latch;
    private TaskCompletionSource released = NewSignal();
    private TaskCompletionSource drained = NewSignal();

    public int Active
    {
        get
        {
            lock (sync)
                return active;
        }
    }

    /// <summary>A switch holds the latch: new operations wait.</summary>
    public bool Latched
    {
        get
        {
            lock (sync)
                return latch is not null;
        }
    }

    /// <summary>
    /// Counts an operation, unless the latch is set (null). For the framework
    /// thread, which must never wait: the caller queues it and tries again.
    /// </summary>
    public StorageOperation? TryEnter()
    {
        lock (sync)
        {
            if (closing is not null || latch is not null)
                return null;
            active++;
            return new StorageOperation(this);
        }
    }

    /// <summary>Counts an operation, waiting while a switch holds the latch.</summary>
    public async Task<StorageOperation> EnterAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task wait;
            lock (sync)
            {
                if (closing is not null)
                    throw new OperationCanceledException("Storage is unloading.");
                if (latch is null)
                {
                    active++;
                    return new StorageOperation(this);
                }
                wait = released.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A switch's step 4: sets the latch, or null when another switch holds it.
    /// From now on no new operation is counted until the latch is disposed.
    /// </summary>
    public Latch? TryLatch()
    {
        lock (sync)
        {
            if (closing is not null || latch is not null)
                return null;
            latch = new Latch(this);
            if (active == 0)
                drained.TrySetResult();
            return latch;
        }
    }

    private void Exit()
    {
        lock (sync)
        {
            active--;
            if (active == 0)
                closing?.TrySetResult();
            if (active == 0 && latch is not null)
                drained.TrySetResult();
        }
    }

    private Task Drained(Latch owner)
    {
        lock (sync)
            return ReferenceEquals(latch, owner) ? drained.Task : Task.CompletedTask;
    }

    private void Clear(Latch owner)
    {
        TaskCompletionSource wake;
        lock (sync)
        {
            if (!ReferenceEquals(latch, owner))
                return;
            latch = null;
            drained = NewSignal();
            wake = released;
            released = NewSignal();
        }
        // Outside the lock: the waiters re-check and count themselves in.
        wake.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A switch's latch. Disposing it clears the latch and lets the waiting operations start.</summary>
    public sealed class Latch : IDisposable
    {
        private readonly StorageOperations owner;
        private int disposed;

        internal Latch(StorageOperations owner) => this.owner = owner;

        /// <summary>
        /// True once every operation counted before the latch has finished;
        /// false when <paramref name="bound"/> passes first. Nothing is cancelled.
        /// </summary>
        public async Task<bool> WaitDrainedAsync(TimeSpan bound, CancellationToken cancellationToken = default)
        {
            var drained = owner.Drained(this);
            if (drained.IsCompleted)
                return true;
            try
            {
                await drained.WaitAsync(bound, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                owner.Clear(this);
        }
    }

    /// <summary>One counted operation. Dispose it when the operation has finished.</summary>
    public sealed class StorageOperation : IDisposable
    {
        private readonly StorageOperations owner;
        private int disposed;

        internal StorageOperation(StorageOperations owner) => this.owner = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                owner.Exit();
        }
    }
}
