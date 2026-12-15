using System.Collections.Concurrent;

namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// Give foreground storage operations priority. A waiter reserves its place before yielding, so
/// <see cref="TryTakeFile"/> cannot admit another file until it enters or cancels. A foreground operation
/// waits for at most the current file.
/// <para>Use <see cref="TryEnter"/> on the framework thread and await <see cref="EnterAsync"/> off it.
/// Sharing the gate across loads prevents a retiring worker from delaying a new load beyond one file.</para>
/// </summary>
public sealed class StorageActivityGate
{
    private readonly object sync = new();
    private int foreground;
    private int waiting;
    private TaskCompletionSource? fileClosed;

    /// <summary>The game process's gate.</summary>
    public static StorageActivityGate Shared { get; } = new();

    public int Foreground
    {
        get
        {
            lock (sync)
                return foreground;
        }
    }

    /// <summary>Foreground steps waiting for the worker's one file to close (each holds a reservation).</summary>
    public int Waiting
    {
        get
        {
            lock (sync)
                return waiting;
        }
    }

    /// <summary>True when foreground work is in the gate or waiting for it: the worker yields.</summary>
    public bool ForegroundActive
    {
        get
        {
            lock (sync)
                return foreground != 0 || waiting != 0;
        }
    }

    public bool WorkerHoldsFile
    {
        get
        {
            lock (sync)
                return fileClosed is not null;
        }
    }

    /// <summary>
    /// A foreground step, if the worker holds no file now; otherwise null
    /// (queue the step and try again). It reserves nothing: a step that must
    /// not wait behind more than one file uses <see cref="EnterAsync"/>.
    /// </summary>
    public IDisposable? TryEnter()
    {
        lock (sync)
        {
            if (fileClosed is not null)
                return null;
            foreground++;
            return new Entry(this);
        }
    }

    /// <summary>
    /// A foreground step, waiting (asynchronously) only for the one file the
    /// worker holds, if any. Never call it on the framework thread with a
    /// blocking wait; await it.
    /// </summary>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
    {
        Task closed;
        lock (sync)
        {
            if (fileClosed is null)
            {
                foreground++;
                return new Entry(this);
            }
            // The reservation: from now on the worker takes no new file until this step has entered or was cancelled.
            waiting++;
            closed = fileClosed.Task;
        }
        try
        {
            await closed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (sync)
                waiting--;
            throw;
        }
        lock (sync)
        {
            // The file is closed and no new one was taken while this step waited; the reservation becomes the entry.
            waiting--;
            foreground++;
            return new Entry(this);
        }
    }

    /// <summary>The worker's turn on one file, only while no foreground step is in the gate; null otherwise. Dispose it when the file is closed.</summary>
    public IDisposable? TryTakeFile()
    {
        lock (sync)
        {
            if (foreground != 0 || waiting != 0 || fileClosed is not null)
                return null;
            fileClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return new FileTurn(this);
        }
    }

    private void Leave()
    {
        lock (sync)
            foreground--;
    }

    private void Release()
    {
        TaskCompletionSource? closed;
        lock (sync)
        {
            closed = fileClosed;
            fileClosed = null;
        }
        closed?.TrySetResult();
    }

    private sealed class Entry(StorageActivityGate gate) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                gate.Leave();
        }
    }

    private sealed class FileTurn(StorageActivityGate gate) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                gate.Release();
        }
    }
}

/// <summary>
/// The stored files this game process holds or keeps,
/// by content hash: the saved-look store's holds, and the cache's leases and
/// held leases. The worker never touches a file named here. A hold detached
/// at unload with retained files is never removed, so it stays named until
/// the game exits.
/// </summary>
public static class StorageHeldFiles
{
    private static readonly ConcurrentDictionary<string, int> Counts = new(StringComparer.Ordinal);

    public static void Add(string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        Counts.AddOrUpdate(hash, 1, (_, count) => count + 1);
    }

    public static void Remove(string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        while (Counts.TryGetValue(hash, out var count))
        {
            if (count <= 1 ? Counts.TryRemove(new KeyValuePair<string, int>(hash, count)) : Counts.TryUpdate(hash, count - 1, count))
                return;
        }
    }

    public static bool Contains(string hash) => Counts.ContainsKey(hash);
}
