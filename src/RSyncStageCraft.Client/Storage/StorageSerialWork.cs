namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// A setting applied at once, off the framework
/// thread, one change at a time and always to the latest choice. A choice
/// made while another is being applied is applied next; an older choice never
/// finishes after a newer one. The apply step is told when it has been
/// superseded, so it can stop waiting (for a busy lock) and let the newer
/// choice run. <see cref="Running"/> is the task to wait for at unload.
/// </summary>
public sealed class StorageLatestChoice<T>
{
    private readonly object sync = new();
    private readonly Func<T, Func<bool>, CancellationToken, Task> apply;
    private readonly CancellationToken stopping;
    private readonly Action<Exception>? failed;
    private T latest = default!;
    private long version;
    private long applied;
    private Task? running;

    /// <param name="apply">Applies one choice; its second argument reports whether a newer choice was made since it began.</param>
    /// <param name="stopping">Unload: no new choice starts, and the apply step should end between its own steps.</param>
    /// <param name="failed">Called with an exception an apply step threw; the next choice is still applied.</param>
    public StorageLatestChoice(Func<T, Func<bool>, CancellationToken, Task> apply, CancellationToken stopping, Action<Exception>? failed = null)
    {
        this.apply = apply ?? throw new ArgumentNullException(nameof(apply));
        this.stopping = stopping;
        this.failed = failed;
    }

    /// <summary>The task applying choices now, or null when none is pending.</summary>
    public Task? Running
    {
        get
        {
            lock (sync)
                return running;
        }
    }

    /// <summary>Records <paramref name="value"/> as the latest choice and makes sure it is applied. False after unload began.</summary>
    public bool Set(T value)
    {
        lock (sync)
        {
            if (stopping.IsCancellationRequested)
                return false;
            latest = value;
            version++;
            running ??= Task.Run(LoopAsync);
            return true;
        }
    }

    private async Task LoopAsync()
    {
        while (true)
        {
            T value;
            long mine;
            lock (sync)
            {
                if (applied == version || stopping.IsCancellationRequested)
                {
                    // Ends inside the lock: a choice recorded after this point starts a new task.
                    running = null;
                    return;
                }
                value = latest;
                mine = version;
            }
            try
            {
                await apply(value, () =>
                {
                    lock (sync)
                        return version != mine;
                }, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failed?.Invoke(exception);
            }
            lock (sync)
                applied = Math.Max(applied, mine);
        }
    }
}

public enum StorageSettingOutcome
{
    Applied,

    /// <summary>A newer choice was made; it is applied next instead.</summary>
    Superseded,

    /// <summary>Unload: the choice was left unapplied.</summary>
    Stopped,
}

/// <summary>
/// A setting change
/// whose record lock is held by another game process is retried once a
/// second for up to 30 s, then left to the next idle moment: it stays
/// pending and is tried again every <see cref="IdleRetry"/>, only while no
/// foreground work is in or waiting for the gate, until it is applied, a
/// newer choice supersedes it, or the load unloads. It never gives up on its
/// own, so the latest choice is never lost. A newer choice or an unload is
/// noticed within one second.
/// </summary>
public static class StorageSettingRetry
{
    /// <summary>The first window, in which the change is retried once a second.</summary>
    public static readonly TimeSpan FirstWindow = TimeSpan.FromSeconds(30);

    /// <summary>The step between checks for a newer choice or an unload, and between retries in the first window.</summary>
    public static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    /// <summary>After the first window: the least time between two retries, each at an idle moment.</summary>
    public static readonly TimeSpan IdleRetry = TimeSpan.FromSeconds(10);

    /// <param name="tryApply">One attempt; true when the change is wholly applied, false when the record lock was busy (retry).</param>
    /// <param name="superseded">Whether a newer choice was made.</param>
    /// <param name="foregroundActive">Whether foreground work is in or waiting for the gate (not an idle moment).</param>
    /// <param name="waiting">Called each time the change is left waiting (the status line says so).</param>
    /// <param name="delay">The wait (tests pass a fake).</param>
    /// <param name="now">The clock (tests pass a fake).</param>
    /// <param name="cancellationToken">Unload.</param>
    public static async Task<StorageSettingOutcome> RunAsync(Func<bool> tryApply, Func<bool> superseded, Func<bool> foregroundActive, Action waiting,
        Func<TimeSpan, CancellationToken, Task> delay, Func<DateTime> now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tryApply);
        ArgumentNullException.ThrowIfNull(superseded);
        ArgumentNullException.ThrowIfNull(foregroundActive);
        ArgumentNullException.ThrowIfNull(waiting);
        ArgumentNullException.ThrowIfNull(delay);
        ArgumentNullException.ThrowIfNull(now);
        var windowEnds = now() + FirstWindow;
        var nextTry = DateTime.MinValue;
        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
                return StorageSettingOutcome.Stopped;
            if (superseded())
                return StorageSettingOutcome.Superseded;
            var at = now();
            var due = at < windowEnds || at >= nextTry && !foregroundActive();
            if (due)
            {
                if (tryApply())
                    return StorageSettingOutcome.Applied;
                if (now() >= windowEnds)
                    nextTry = now() + IdleRetry;
            }
            waiting();
            try
            {
                await delay(Step, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return StorageSettingOutcome.Stopped;
            }
        }
    }
}

/// <summary>
/// Releases a load's storage holds (its slot, root hold and in-use hold)
/// only after every task that may still touch stored files has wholly
/// exited, also when such a task outlived the unload wait.
/// </summary>
public static class StorageDeferredRelease
{
    /// <summary>
    /// Runs <paramref name="release"/> now when every keeper has ended,
    /// otherwise once all have (whether they ran to completion, failed or were
    /// cancelled). True when the release was deferred.
    /// </summary>
    public static bool After(IEnumerable<Task?> keepers, Action release)
    {
        ArgumentNullException.ThrowIfNull(keepers);
        ArgumentNullException.ThrowIfNull(release);
        var running = keepers.Where(task => task is { IsCompleted: false }).Select(task => task!).ToArray();
        if (running.Length == 0)
        {
            release();
            return false;
        }
        _ = Task.WhenAll(running).ContinueWith(_ => release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return true;
    }
}
