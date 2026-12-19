#nullable enable
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;
using RSyncStageCraft.Core.Receiver.Ports;

namespace RSyncStageCraft.Tests;

/// <summary>Kind-scoped local-object resets (GPose/cutscene redraw actors only).</summary>
public sealed class ApplyDomainGateScopeTests
{
    [Fact]
    public async Task ResetCompletesBeforeWaitingWorkerCanEnterDomain()
    {
        var session = new ReceiverSessionKey(1, 1, 1);
        var authority = new ReceiverApplyAuthority();
        Assert.True(authority.TryActivate(session));
        var domain = new ApplyDomainGate();
        var readiness = new ReceiverReadinessCoordinator();
        readiness.Update(new(true, true, true, true, true));
        IReceiverReadinessAdmissionFence admission =
            new DomainGatedReadiness(readiness.LocalObjects, domain, authority);

        var limit = TimeSpan.FromSeconds(5);
        using var resetComplete = new ManualResetEventSlim();
        Thread? contender = null;
        var ran = false;
        Task<bool>? worker = null;
        Task reset = Task.CompletedTask;
        try
        {
            Assert.True(authority.TryExecute(session, () =>
            {
                worker = Task.Factory.StartNew(() =>
                {
                    // Only authority is contended after this handshake. With
                    // inverted admission the worker waits inside the domain.
                    Volatile.Write(ref contender, Thread.CurrentThread);
                    return admission.TryExecuteIfReady(() =>
                    {
                        ran = true;
                        return authority.IsCurrent(session);
                    }, out _);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref contender) is { } thread &&
                    (thread.ThreadState & ThreadState.WaitSleepJoin) != 0, limit),
                    "Worker did not reach the authority wait.");

                // Bound the reset wait so even the inverted order releases
                // authority and lets both participants finish.
                reset = Task.Factory.StartNew(() =>
                {
                    domain.RequestReset(RscObjectKind.Actor);
                    resetComplete.Set();
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                return resetComplete.Wait(limit);
            }, out var resetWhileHeld));
            Assert.True(resetWhileHeld, "Worker held the domain while waiting for authority.");
        }
        finally
        {
            if (worker is not null)
                await Task.WhenAll(worker, reset).WaitAsync(limit);
        }

        Assert.False(await worker!);
        Assert.False(ran);
        Assert.Equal(ApplyDomainPhase.Cleaning, domain.Phase);
    }

    [Fact]
    public void AScopedResetReleasesOnlyItsKindAndAWiderResetSupersedesIt()
    {
        var gate = new ApplyDomainGate();
        gate.RequestReset(RscObjectKind.Actor);
        var actorsOnly = gate.CleaningEpoch(out var releases);
        Assert.NotNull(releases);
        Assert.True(releases!(RscObjectKind.Actor));
        Assert.False(releases(RscObjectKind.Furniture));

        // A location change while cleaning widens the reset to every kind,
        // under a newer epoch: the actors-only pass cannot complete it.
        gate.RequestReset(null);
        var everything = gate.CleaningEpoch(out var wider);
        Assert.Null(wider);
        Assert.NotEqual(actorsOnly, everything);
        Assert.False(gate.TryCompleteCleaning(actorsOnly, []));
        Assert.True(gate.TryCompleteCleaning(everything, []));
        Assert.Equal(ApplyDomainPhase.Open, gate.Phase);
    }

    [Fact]
    public void ScopedResetsRequestedWhileCleaningAccumulateTheirKinds()
    {
        var gate = new ApplyDomainGate();
        gate.RequestReset(RscObjectKind.Actor);
        gate.RequestReset(RscObjectKind.Light);
        gate.CleaningEpoch(out var releases);
        Assert.True(releases!(RscObjectKind.Actor));
        Assert.True(releases(RscObjectKind.Light));
        Assert.False(releases(RscObjectKind.Furniture));

        // After it completes, a new scoped reset starts from its own kind only.
        Assert.True(gate.TryCompleteCleaning(gate.CleaningEpoch(), []));
        gate.RequestReset(RscObjectKind.Furniture);
        gate.CleaningEpoch(out releases);
        Assert.False(releases!(RscObjectKind.Actor));
        Assert.True(releases(RscObjectKind.Furniture));
    }
}
