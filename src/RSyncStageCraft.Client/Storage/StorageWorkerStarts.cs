namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// Transfer pending worker startup to a root switch under one lock. A task finishing during the switch marks
/// the request ready. Start it after the switch, or rearm it against the running worker if the switch failed.
/// Unload cancels pending starts.
/// <para>The caller serializes <see cref="Publish"/>, <see cref="MayStart"/> and the handoff read. This
/// rejects obsolete starts, prevents overlap and avoids cancelling the current worker. Invoke start actions
/// outside this lock and never acquire the caller lock inside it.</para>
/// </summary>
public sealed class StorageWorkerStarts
{
    private readonly object sync = new();
    private Pending? pending;
    private bool switching;
    private bool closed;
    private object? published;

    public bool Switching
    {
        get
        {
            lock (sync)
                return switching;
        }
    }

    /// <summary>True while a start waits (for its task to end, or for the running switch to end).</summary>
    public bool HasPending
    {
        get
        {
            lock (sync)
                return pending is not null;
        }
    }

    /// <summary>
    /// <paramref name="session"/> is the one whose worker may start from now
    /// on (at load, and at a switch's commit before its worker handoff). Call
    /// it under the lock that admits workers.
    /// </summary>
    public void Publish(object session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (sync)
        {
            if (!closed)
                published = session;
        }
    }

    /// <summary>
    /// True when <paramref name="session"/>'s worker may start: it is the
    /// published session, <see cref="Close"/> has not run, its worker is not
    /// already the running one (<paramref name="runningSession"/>), and no
    /// other session's worker still runs (<paramref name="runningEnded"/>: the
    /// worker task last started has ended). A start refused for that last
    /// reason is never the only one: the handoff that cancelled that worker
    /// arms the published session's start for when it ends. Call it under the
    /// lock that admits workers, and start the worker under that lock.
    /// </summary>
    public bool MayStart(object session, object? runningSession, bool runningEnded)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (sync)
        {
            if (closed || !ReferenceEquals(published, session) || ReferenceEquals(runningSession, session))
                return false;
            return runningSession is null || runningEnded;
        }
    }

    /// <summary>
    /// A switch's handoff to <paramref name="current"/>: false when the
    /// running worker is already <paramref name="current"/>'s (a deferred start
    /// admitted it after the publication, once the earlier worker had ended),
    /// so it is neither cancelled nor started again. Call it under the lock
    /// that admits workers.
    /// </summary>
    public static bool NeedsHandOff(object current, object? runningSession)
    {
        ArgumentNullException.ThrowIfNull(current);
        return !ReferenceEquals(runningSession, current);
    }

    /// <summary>
    /// A switch begins: false when another runs or after <see cref="Close"/>.
    /// The pending start, if any, is taken and superseded in the same step;
    /// <paramref name="tookPending"/> says so, for <see cref="EndSwitch"/>.
    /// </summary>
    public bool TryBeginSwitch(out bool tookPending)
    {
        lock (sync)
        {
            tookPending = false;
            if (switching || closed)
                return false;
            switching = true;
            if (pending is { } taken)
            {
                pending = null;
                taken.Superseded = true;
                tookPending = true;
            }
            return true;
        }
    }

    /// <summary>
    /// The switch ended. A start that became ready meanwhile runs now. If the
    /// switch took a pending start and did not commit, <paramref name="start"/>
    /// (the current session's) is armed again on <paramref name="running"/>.
    /// </summary>
    public void EndSwitch(bool committed, bool tookPending, Task? running, Action start)
    {
        ArgumentNullException.ThrowIfNull(start);
        Action? ready = null;
        lock (sync)
        {
            switching = false;
            if (pending is { Ready: true } done)
            {
                pending = null;
                ready = done.Start;
            }
        }
        ready?.Invoke();
        if (tookPending && !committed && ready is null)
            StartWhenEnded(running ?? Task.CompletedTask, start, entry: null);
    }

    /// <summary>
    /// Leaves <paramref name="start"/> pending until <paramref name="running"/>
    /// has ended (any earlier pending start is superseded). Then
    /// <paramref name="entry"/> is released, and the start runs at once, or,
    /// while a switch runs, when it ends.
    /// </summary>
    public void StartWhenEnded(Task running, Action start, IDisposable? entry)
    {
        ArgumentNullException.ThrowIfNull(running);
        ArgumentNullException.ThrowIfNull(start);
        var mine = new Pending(start);
        lock (sync)
        {
            if (closed)
                mine.Superseded = true;
            else
            {
                if (pending is { } earlier)
                    earlier.Superseded = true;
                pending = mine;
            }
        }
        _ = running.ContinueWith(_ =>
        {
            entry?.Dispose();
            lock (sync)
            {
                if (mine.Superseded || !ReferenceEquals(pending, mine))
                    return;
                if (switching)
                {
                    // Run when the switch ends (EndSwitch), unless that switch took it.
                    mine.Ready = true;
                    return;
                }
                pending = null;
            }
            mine.Start();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Unload: the pending start is superseded, and no switch begins and no worker is admitted from now on.</summary>
    public void Close()
    {
        lock (sync)
        {
            closed = true;
            published = null;
            if (pending is { } taken)
                taken.Superseded = true;
            pending = null;
        }
    }

    private sealed class Pending(Action start)
    {
        public Action Start { get; } = start;

        // Both under `sync`.
        public bool Superseded { get; set; }

        public bool Ready { get; set; }
    }
}
