#nullable enable
#if RSC_DEVELOPMENT

namespace RSyncStageCraft.Tests;

/// <summary>
/// The weapon visibility probe's local saved-look gate and its all-or-nothing
/// startup, Debug only.
/// </summary>
public sealed class WeaponProbeAdmissionTests
{
    [Fact]
    public void ACatalogueStepQueuedFirstRefusesAProbeSpawnUntilItIsIdle()
    {
        var admission = new WeaponProbeAdmission();

        // Capture, rename or delete queued: the probe is refused, and a second catalogue step is not.
        Assert.Null(admission.TryEnter(LocalLookWork.Catalogue));
        Assert.Equal("a saved-look capture, rename or delete is queued or running", admission.TryEnter(LocalLookWork.Probe));
        Assert.Null(admission.TryEnter(LocalLookWork.Catalogue));

        // Still running: the probe's release does nothing, the catalogue's busy release does nothing.
        admission.ReleaseIfIdle(LocalLookWork.Probe, false);
        admission.ReleaseIfIdle(LocalLookWork.Catalogue, true);
        Assert.Equal(LocalLookWork.Catalogue, admission.Holder);
        Assert.True(admission.IsHeldBy(LocalLookWork.Catalogue));
        Assert.False(admission.IsHeldBy(LocalLookWork.Probe));
        Assert.NotNull(admission.TryEnter(LocalLookWork.Probe));

        // Idle: released, and the probe may now take it.
        admission.ReleaseIfIdle(LocalLookWork.Catalogue, false);
        Assert.Equal(LocalLookWork.None, admission.Holder);
        Assert.Null(admission.TryEnter(LocalLookWork.Probe));
        Assert.True(admission.IsHeldBy(LocalLookWork.Probe));
    }

    [Fact]
    public void AProbeSpawnQueuedFirstRefusesACatalogueStepUntilItIsIdle()
    {
        var admission = new WeaponProbeAdmission();

        Assert.Null(admission.TryEnter(LocalLookWork.Probe));
        Assert.Equal("a weapon visibility probe spawn is queued, being prepared or shown, or its files are held",
            admission.TryEnter(LocalLookWork.Catalogue));
        Assert.Null(admission.TryEnter(LocalLookWork.Probe));

        // Preparing, shown, checking or holding: the catalogue's release does nothing, the probe's busy release does nothing.
        admission.ReleaseIfIdle(LocalLookWork.Catalogue, false);
        admission.ReleaseIfIdle(LocalLookWork.Probe, true);
        Assert.Equal(LocalLookWork.Probe, admission.Holder);
        Assert.False(admission.IsHeldBy(LocalLookWork.Catalogue));
        Assert.NotNull(admission.TryEnter(LocalLookWork.Catalogue));

        admission.ReleaseIfIdle(LocalLookWork.Probe, false);
        Assert.Equal(LocalLookWork.None, admission.Holder);
        Assert.Null(admission.TryEnter(LocalLookWork.Catalogue));
        Assert.True(admission.IsHeldBy(LocalLookWork.Catalogue));
    }

    [Fact]
    public void TheFinalCheckFailsOnceTheHoldIsGone()
    {
        // A step that was queued and whose hold has since ended must not run (the final check before the spawn or the task).
        var admission = new WeaponProbeAdmission();
        Assert.Null(admission.TryEnter(LocalLookWork.Probe));
        admission.ReleaseIfIdle(LocalLookWork.Probe, false);
        Assert.False(admission.IsHeldBy(LocalLookWork.Probe));
        Assert.Null(admission.TryEnter(LocalLookWork.Catalogue));
        Assert.False(admission.IsHeldBy(LocalLookWork.Probe));
        Assert.False(admission.IsHeldBy(LocalLookWork.None));
    }

    [Fact]
    public void NoneIsNotASide()
    {
        var admission = new WeaponProbeAdmission();
        Assert.Throws<ArgumentOutOfRangeException>(() => admission.TryEnter(LocalLookWork.None));
        Assert.Equal(LocalLookWork.None, admission.Holder);
    }

    [Fact]
    public async Task OnlyOneSideEverHoldsTheGateUnderContention()
    {
        var admission = new WeaponProbeAdmission();
        var granted = new int[3];
        using var start = new ManualResetEventSlim();
        var workers = new[] { LocalLookWork.Catalogue, LocalLookWork.Probe, LocalLookWork.Catalogue, LocalLookWork.Probe }
            .Select(work => Task.Run(() =>
            {
                start.Wait();
                for (var i = 0; i < 1000; i++)
                {
                    if (admission.TryEnter(work) is null)
                    {
                        Interlocked.Increment(ref granted[(int)work]);
                        Assert.True(admission.IsHeldBy(work));
                        Assert.False(admission.IsHeldBy(work == LocalLookWork.Probe ? LocalLookWork.Catalogue : LocalLookWork.Probe));
                    }
                }
            }))
            .ToArray();
        start.Set();
        await Task.WhenAll(workers);

        // Nothing releases, so whichever side took it first is the only side ever granted.
        Assert.True(granted[(int)LocalLookWork.Catalogue] == 0 || granted[(int)LocalLookWork.Probe] == 0);
        Assert.Equal(2000, granted[(int)LocalLookWork.Catalogue] + granted[(int)LocalLookWork.Probe]);
    }

    /// <summary>A recorded startup: each delegate appends its name, and the named ones throw.</summary>
    private sealed class Recorder(bool added = true, params string[] throwing)
    {
        public List<string> Calls { get; } = [];
        public List<string> Reports { get; } = [];

        public WeaponProbeRegistration Registration() => new(
            () => Record("add", added),
            () => Record("remove"),
            () => Record("subscribe"),
            () => Record("unsubscribe"),
            Reports.Add);

        private bool Record(string name, bool result = true)
        {
            Calls.Add(name);
            if (throwing.Contains(name))
                throw new InvalidOperationException(name);
            return result;
        }
    }

    [Fact]
    public void AStartedRegistrationIsUndoneOnceSubscriptionFirst()
    {
        var recorder = new Recorder();
        var registration = recorder.Registration();

        Assert.True(registration.Start());
        Assert.True(registration.CommandAdded);
        Assert.True(registration.Subscribed);
        registration.Undo();
        registration.Undo();

        Assert.Equal(new[] { "add", "subscribe", "unsubscribe", "remove" }, recorder.Calls);
        Assert.False(registration.CommandAdded);
        Assert.False(registration.Subscribed);
        Assert.Empty(recorder.Reports);
    }

    [Fact]
    public void TheUnloadRemovesTheCommandFirstAndTheSubscriptionLast()
    {
        var recorder = new Recorder();
        var registration = recorder.Registration();
        Assert.True(registration.Start());

        registration.UndoCommand();
        Assert.False(registration.CommandAdded);
        Assert.True(registration.Subscribed);
        registration.Undo();

        Assert.Equal(new[] { "add", "subscribe", "remove", "unsubscribe" }, recorder.Calls);
    }

    [Fact]
    public void ARefusedCommandSubscribesNothing()
    {
        var recorder = new Recorder(added: false);
        var registration = recorder.Registration();

        Assert.False(registration.Start());
        registration.Undo();

        Assert.Equal(new[] { "add" }, recorder.Calls);
        Assert.False(registration.CommandAdded);
        Assert.False(registration.Subscribed);
    }

    [Fact]
    public void ACommandThatThrowsLeavesNothingAndTheExceptionContinues()
    {
        var recorder = new Recorder(true, "add");
        var registration = recorder.Registration();

        Assert.Equal("add", Assert.Throws<InvalidOperationException>(() => registration.Start()).Message);
        registration.Undo();

        Assert.Equal(new[] { "add" }, recorder.Calls);
        Assert.False(registration.CommandAdded);
        Assert.False(registration.Subscribed);
    }

    [Fact]
    public void ASubscriptionThatThrowsRemovesTheCommandAndTheExceptionContinues()
    {
        var recorder = new Recorder(true, "subscribe");
        var registration = recorder.Registration();

        Assert.Equal("subscribe", Assert.Throws<InvalidOperationException>(() => registration.Start()).Message);
        registration.Undo();

        Assert.Equal(new[] { "add", "subscribe", "remove" }, recorder.Calls);
        Assert.False(registration.CommandAdded);
        Assert.False(registration.Subscribed);
        Assert.Empty(recorder.Reports);
    }

    [Fact]
    public void AFailedRollbackIsReportedAndNeverHidesTheOriginalException()
    {
        var recorder = new Recorder(true, "subscribe", "remove");
        var registration = recorder.Registration();

        Assert.Equal("subscribe", Assert.Throws<InvalidOperationException>(() => registration.Start()).Message);

        Assert.Equal(new[] { "add", "subscribe", "remove" }, recorder.Calls);
        Assert.Equal(new[] { "the console command could not be removed (InvalidOperationException)" }, recorder.Reports);
        Assert.False(registration.CommandAdded);
    }

    [Fact]
    public void ALaterStepThatThrowsIsUndoneByUndoAndUndoNeverThrows()
    {
        // The composing constructor's last step (the shared run's subscription) throws after the probe started: AbandonStartup's Undo.
        var recorder = new Recorder(true, "unsubscribe", "remove");
        var registration = recorder.Registration();
        Assert.True(registration.Start());

        registration.Undo();
        registration.Undo();

        Assert.Equal(new[] { "add", "subscribe", "unsubscribe", "remove" }, recorder.Calls);
        Assert.Equal(new[]
        {
            "the plugin-list subscription could not be removed (InvalidOperationException)",
            "the console command could not be removed (InvalidOperationException)",
        }, recorder.Reports);
        Assert.False(registration.CommandAdded);
        Assert.False(registration.Subscribed);
    }
}
#endif
