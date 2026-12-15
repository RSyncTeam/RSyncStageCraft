using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Deferred startup during a root switch
/// A deferred worker start is never dropped. It runs once its task has ended
/// and no switch runs, or it is superseded by a later switch or the unload.
/// </summary>
public sealed class StorageWorkerStartsTests
{
    [Fact]
    public void AStartWhoseTaskEndsWhileASwitchRunsRunsWhenThatSwitchEnds()
    {
        // The switch's own handoff leaves the start pending, and the old worker ends before the
        // switch has cleared its flag. The start is kept, not skipped.
        var starts = new StorageWorkerStarts();
        Assert.True(starts.TryBeginSwitch(out var tookPending));
        Assert.False(tookPending);
        var oldWorker = new TaskCompletionSource();
        var started = 0;
        var entry = new Entry();
        starts.StartWhenEnded(oldWorker.Task, () => started++, entry);

        oldWorker.SetResult();
        Assert.True(entry.Disposed);
        Assert.Equal(0, started);
        Assert.True(starts.HasPending);

        starts.EndSwitch(committed: true, tookPending, running: null, start: () => Assert.Fail("not armed again"));
        Assert.Equal(1, started);
        Assert.False(starts.HasPending);
    }

    [Fact]
    public void ARefusedLaterSwitchArmsTheStartItTookAgain()
    {
        // A to B: B's start waits for A's worker. C begins (and takes it), then is refused: B's worker still starts once
        // A's worker has ended.
        var starts = new StorageWorkerStarts();
        var aWorker = new TaskCompletionSource();
        var bStarted = 0;
        starts.StartWhenEnded(aWorker.Task, () => bStarted++, entry: null);
        Assert.True(starts.TryBeginSwitch(out var tookPending));
        Assert.True(tookPending);
        Assert.False(starts.HasPending);

        var current = 0;
        starts.EndSwitch(committed: false, tookPending, aWorker.Task, () => current++);
        Assert.Equal(0, current);
        aWorker.SetResult();
        Assert.Equal(1, current);
        // The superseded original never runs.
        Assert.Equal(0, bStarted);
    }

    [Fact]
    public void ACommittedLaterSwitchSupersedesTheStartItTook()
    {
        var starts = new StorageWorkerStarts();
        var aWorker = new TaskCompletionSource();
        var bStarted = 0;
        starts.StartWhenEnded(aWorker.Task, () => bStarted++, entry: null);
        Assert.True(starts.TryBeginSwitch(out var tookPending));
        starts.EndSwitch(committed: true, tookPending, aWorker.Task, () => Assert.Fail("not armed again"));
        aWorker.SetResult();
        Assert.Equal(0, bStarted);
    }

    [Fact]
    public void OnlyOneSwitchRunsAndTheUnloadSupersedesAPendingStart()
    {
        var starts = new StorageWorkerStarts();
        Assert.True(starts.TryBeginSwitch(out var first));
        Assert.False(starts.TryBeginSwitch(out _));
        starts.EndSwitch(committed: false, first, null, () => { });
        Assert.False(starts.Switching);

        var worker = new TaskCompletionSource();
        var started = 0;
        var entry = new Entry();
        starts.StartWhenEnded(worker.Task, () => started++, entry);
        starts.Close();
        worker.SetResult();
        // The gate entry is still released; the start is not run.
        Assert.True(entry.Disposed);
        Assert.Equal(0, started);
        Assert.False(starts.TryBeginSwitch(out _));
    }

    [Fact]
    public void AStartWhoseTaskEndedRunsAtOnceWhenNoSwitchRuns()
    {
        var starts = new StorageWorkerStarts();
        var started = 0;
        starts.StartWhenEnded(Task.CompletedTask, () => started++, entry: null);
        Assert.Equal(1, started);
        Assert.False(starts.HasPending);
    }

    [Fact]
    public async Task RacingEndsAndSwitchesNeverDropTheStart()
    {
        // The task ends on another thread while a switch begins and ends: the start runs exactly once in every round.
        for (var round = 0; round < 200; round++)
        {
            var starts = new StorageWorkerStarts();
            Assert.True(starts.TryBeginSwitch(out _));
            var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = 0;
            starts.StartWhenEnded(worker.Task, () => Interlocked.Increment(ref started), entry: null);
            var ending = Task.Run(worker.SetResult);
            starts.EndSwitch(committed: true, tookPending: false, running: null, start: () => { });
            await ending;
            await worker.Task;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (Volatile.Read(ref started) == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(1);
            Assert.Equal(1, Volatile.Read(ref started));
        }
    }

    [Fact]
    public async Task AStartDelayedPastALaterPublicationIsRefusedAndTheCurrentWorkerIsNotDisplaced()
    {
        // B's deferred start reads B as current, then pauses before the run's gate. C is
        // published (its switch commits) and its handoff starts C's worker. B's start then reaches the gate: it is refused, so
        // no obsolete worker takes the lease, and C's worker stays the running one.
        var run = new Run();
        object a = "A", b = "B", c = "C";
        run.Publish(a);
        run.StartWorker(a);
        run.EndWorker();
        run.Publish(b);
        var observed = new SemaphoreSlim(0);
        var resume = new SemaphoreSlim(0);
        var delayed = Task.Run(async () =>
        {
            var current = b;
            observed.Release();
            await resume.WaitAsync();
            run.StartWorker(current);
        });
        Assert.True(await observed.WaitAsync(TimeSpan.FromSeconds(30)));

        run.Publish(c);
        run.HandOff(c);
        resume.Release();
        await delayed.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(new[] { a, c }, run.Admitted);
        Assert.Same(c, run.Running);
        Assert.Equal(0, run.Cancelled);
    }

    [Fact]
    public void AWorkerAdmittedBeforeAPublicationIsTheOneTheHandoffCancels()
    {
        // The other order: B's delayed start reaches the gate before C's publication, so B's worker is admitted. C's handoff,
        // which reads the running worker under the same gate after publishing, finds and cancels it; C's worker waits for it.
        var run = new Run();
        object b = "B", c = "C";
        run.Publish(b);
        run.StartWorker(b);
        run.Publish(c);
        run.StartWorker(c);
        Assert.Same(b, run.Running);

        run.HandOff(c);
        Assert.Equal(1, run.Cancelled);
        Assert.Same(b, run.Running);
        run.EndWorker();
        run.StartWorker(c);
        Assert.Same(c, run.Running);
    }

    [Fact]
    public void AStartAdmittedAfterThePublicationIsKeptByTheHandoff()
    {
        // A refused switch re-armed the current session's start; that start runs late, after the
        // next switch published Y but before Y's handoff (the earlier worker had ended). Y's worker is admitted; the handoff
        // then leaves it running instead of cancelling it for good.
        var run = new Run();
        object x = "X", y = "Y";
        run.Publish(x);
        run.StartWorker(x);
        run.EndWorker();
        run.Publish(y);
        run.StartWorker(y);
        Assert.Same(y, run.Running);

        run.HandOff(y);

        Assert.Equal(0, run.Cancelled);
        Assert.Same(y, run.Running);
        Assert.False(run.Ended);
    }

    [Fact]
    public void ADeferredStartOfThePublishedSessionStillRunsAndNoneIsAdmittedAfterTheUnload()
    {
        // Admission never drops the current session's pending start: it runs when its task ends and is admitted.
        var starts = new StorageWorkerStarts();
        object a = "A", b = "B";
        starts.Publish(b);
        var old = new TaskCompletionSource();
        var admitted = 0;
        starts.StartWhenEnded(old.Task, () =>
        {
            if (starts.MayStart(b, a, old.Task.IsCompleted))
                admitted++;
        }, entry: null);
        Assert.False(starts.MayStart(b, a, runningEnded: false));
        old.SetResult();
        Assert.Equal(1, admitted);

        starts.Close();
        Assert.False(starts.MayStart(b, null, runningEnded: true));
        starts.Publish(b);
        Assert.False(starts.MayStart(b, null, runningEnded: true));
    }

    /// <summary>
    /// StorageLocationRun's admission and handoff, reduced to their decisions:
    /// publication, admission and the handoff's read of the running worker
    /// under one gate, deciding through <see cref="StorageWorkerStarts"/>.
    /// </summary>
    private sealed class Run
    {
        private readonly object gate = new();
        private readonly StorageWorkerStarts starts = new();

        public List<object> Admitted { get; } = [];

        public object? Running { get; private set; }

        public bool Ended { get; private set; } = true;

        public int Cancelled { get; private set; }

        public void Publish(object session)
        {
            lock (gate)
                starts.Publish(session);
        }

        public void StartWorker(object session)
        {
            lock (gate)
            {
                if (!starts.MayStart(session, Running, Ended))
                    return;
                Running = session;
                Ended = false;
                Admitted.Add(session);
            }
        }

        public void EndWorker()
        {
            lock (gate)
                Ended = true;
        }

        /// <summary>The handoff: the running worker is cancelled unless it is the current session's; then a start.</summary>
        public void HandOff(object current)
        {
            lock (gate)
            {
                if (!StorageWorkerStarts.NeedsHandOff(current, Running))
                    return;
                if (!Ended)
                    Cancelled++;
            }
            StartWorker(current);
        }
    }

    private sealed class Entry : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}
