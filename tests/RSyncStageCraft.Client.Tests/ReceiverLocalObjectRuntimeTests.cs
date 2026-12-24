using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;
using RSyncStageCraft.Core.Receiver.Ports;

namespace RSyncStageCraft.Tests;

public sealed class ReceiverLocalObjectRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameThreadCanFinishWhileControlAdmissionHoldsReadiness(bool update)
    {
        var ports = new RuntimePorts();
        var readiness = new ReceiverReadinessCoordinator();
        readiness.Update(new(true, true, true, true, true));
        var runtime = new ReceiverActorRuntime(ports, readiness, localObjectRuntime: ports,
            localObjectApplyReadiness: readiness.LocalObjects);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(session));
        var state = Furniture(ObjectId(), 1, "furniture:indoor:6000", 1);
        Assert.Equal(ReceiverActorSnapshotStatus.Staged, runtime.StageSnapshot(session,
            new ObjectSnapshotMessage(new ServerSequence(1), [state], [])).Status);
        if (update)
        {
            var first = await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
            Assert.True(Assert.Single(first.LocalWork!).Outcome.Succeeded);
            Assert.True(runtime.AcceptUpdated(session, new ObjectUpdatedMessage(
                new ServerSequence(2), state with
                {
                    Revision = new ObjectRevision(2),
                    Position = new Vector3State(9, 2, 3),
                })).Accepted);
        }

        // The real desired store holds authority during the host call. Model the
        // poller's wait for authority with a bounded wait for dispatcher exit,
        // so an inverted post-call readiness read fails without stranding a thread.
        var limit = TimeSpan.FromSeconds(5);
        using var admitted = new ManualResetEventSlim();
        using var dispatched = new ManualResetEventSlim();
        Task<bool>? poll = null;
        ports.DuringMutation = () =>
        {
            poll = Task.Factory.StartNew(() =>
                ((IReceiverReadinessAdmissionFence)readiness).TryExecuteIfReady(() =>
                {
                    admitted.Set();
                    return dispatched.Wait(limit);
                }, out var finished) && finished,
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(admitted.Wait(limit), "Control admission could not enter during the host call.");
        };
        ports.AfterDispatch = () => dispatched.Set();

        var result = await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.NotNull(poll);
        Assert.True(await poll.WaitAsync(limit), "The game thread waited for the poller's readiness lock.");
        Assert.True(Assert.Single(result.LocalWork!).Outcome.Succeeded);
        Assert.Equal(1, ports.SpawnCalls);
        Assert.Equal(update ? 1 : 0, ports.ApplyCalls);
    }

    [Fact]
    public async Task SnapshotUpdateReplacementRemovalAndDisconnectConvergeEndToEnd()
    {
        var ports = new RuntimePorts();
        var runtime = Runtime(ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(session));
        var furnitureId = ObjectId();
        var lightId = ObjectId();
        var furniture = Furniture(furnitureId, 1, "furniture:indoor:6000", 1);
        var light = Light(lightId, 1, "point", 1);
        Assert.Equal(
            ReceiverActorSnapshotStatus.Staged,
            runtime.StageSnapshot(
                session,
                new ObjectSnapshotMessage(
                    new ServerSequence(1),
                    new AuthoritativeObjectState[] { furniture, light },
                    Array.Empty<ObjectTombstone>())).Status);

        var initial = await runtime.PumpAsync(session, DateTimeOffset.UtcNow);

        Assert.Equal(2, initial.LocalProcessed);
        Assert.All(initial.LocalWork!, work => Assert.True(work.Outcome.Succeeded));
        Assert.Equal(2, runtime.State.OwnedLocalObjects);
        Assert.Equal(2, ports.SpawnCalls);
        Assert.Equal(0, ports.ApplyCalls);

        var moved = runtime.AcceptUpdated(
            session,
            new ObjectUpdatedMessage(
                new ServerSequence(2),
                furniture with
                {
                    Revision = new ObjectRevision(2),
                    Position = new Vector3State(9, 2, 3),
                }));
        Assert.True(moved.Accepted);
        Assert.Equal(
            1,
            (await runtime.PumpAsync(session, DateTimeOffset.UtcNow)).LocalProcessed);
        Assert.Equal(1, ports.ApplyCalls);
        Assert.Equal(2, ports.SpawnCalls);

        var replacement = runtime.AcceptUpdated(
            session,
            new ObjectUpdatedMessage(
                new ServerSequence(3),
                furniture with
                {
                    Revision = new ObjectRevision(3),
                    FurnitureIdentity = "furniture:indoor:6002",
                }));
        Assert.True(replacement.Accepted);
        var replaced = await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(1, replaced.LocalProcessed);
        Assert.Equal(3, ports.SpawnCalls);
        Assert.Equal(1, ports.ReleaseCalls);
        Assert.Contains("release:Furniture:1", ports.Events);
        Assert.Contains("spawn:Furniture:furniture:indoor:6002:2", ports.Events);

        var deleted = runtime.AcceptDeleted(
            session,
            new ObjectDeletedMessage(
                new ServerSequence(4),
                new ObjectTombstone(
                    furnitureId,
                    RscObjectKind.Furniture,
                    new ObjectRevision(4))));
        Assert.True(deleted.Accepted);
        var removed = await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(1, removed.LocalProcessed);
        Assert.Equal(2, ports.ReleaseCalls);
        Assert.Equal(1, runtime.State.OwnedLocalObjects);
        Assert.True(runtime.LocalObjectStore!.TryGetRemoval(
            session,
            furnitureId,
            out var tombstone));
        Assert.True(tombstone.Completed);

        var cleanup = await runtime.DisconnectAsync(session);

        Assert.False(cleanup.HasRemainingOwnership);
        Assert.Equal(3, ports.ReleaseCalls);
        Assert.Equal(0, runtime.State.OwnedLocalObjects);
        Assert.Equal(0, runtime.State.DesiredLocalObjects);
        Assert.Equal(0, runtime.State.TrackedLocalWork);
        Assert.Equal(0, runtime.State.DelayedLocalRetries);
        Assert.True(runtime.TryActivate(new ReceiverSessionKey(2, 1, 2)));
    }

    [Fact]
    public async Task TransientSpawnUsesBoundedSharedPumpRetry()
    {
        var ports = new RuntimePorts();
        ports.SpawnStatuses.Enqueue(ApplyPortStatus.TransientFailure);
        ports.SpawnStatuses.Enqueue(ApplyPortStatus.Succeeded);
        var runtime = Runtime(ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(session));
        var start = DateTimeOffset.UtcNow;
        Assert.Equal(
            ReceiverActorSnapshotStatus.Staged,
            runtime.StageSnapshot(
                session,
                new ObjectSnapshotMessage(
                    new ServerSequence(1),
                    new AuthoritativeObjectState[]
                    {
                        Furniture(ObjectId(), 1, "furniture:indoor:6000", 1),
                    },
                    Array.Empty<ObjectTombstone>())).Status);

        var failed = await runtime.PumpAsync(session, start);

        Assert.Equal(1, failed.LocalProcessed);
        Assert.Equal(LocalObjectReconcileStatus.TransientFailure, failed.LocalWork![0].Outcome.Status);
        Assert.Equal(1, runtime.State.DelayedLocalRetries);
        Assert.Equal(0, runtime.State.OwnedLocalObjects);

        var retried = await runtime.PumpAsync(session, start.AddMilliseconds(2));

        Assert.Equal(1, retried.PromotedLocalRetries);
        Assert.Equal(1, retried.LocalProcessed);
        Assert.True(retried.LocalWork![0].Outcome.Succeeded);
        Assert.Equal(0, runtime.State.DelayedLocalRetries);
        Assert.Equal(1, runtime.State.OwnedLocalObjects);
        Assert.Equal(2, ports.SpawnCalls);
    }

    [Fact]
    public async Task FailedLocalReleaseBlocksReconnectUntilExactRetrySucceeds()
    {
        var ports = new RuntimePorts();
        var runtime = Runtime(ports, maximumCleanupEntriesPerPass: 1);
        var oldSession = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(oldSession));
        runtime.StageSnapshot(
            oldSession,
            new ObjectSnapshotMessage(
                new ServerSequence(1),
                new AuthoritativeObjectState[]
                {
                    Furniture(ObjectId(), 1, "furniture:indoor:6000", 1),
                },
                Array.Empty<ObjectTombstone>()));
        Assert.Equal(
            1,
            (await runtime.PumpAsync(oldSession, DateTimeOffset.UtcNow)).LocalProcessed);
        ports.ReleaseStatus = ApplyPortStatus.TransientFailure;

        var failed = await runtime.DisconnectAsync(oldSession);
        var newSession = new ReceiverSessionKey(2, 1, 2);

        Assert.True(failed.HasRemainingOwnership);
        Assert.Equal(1, runtime.LocalObjectLedger!.Count);
        Assert.False(runtime.TryActivate(newSession));

        ports.ReleaseStatus = ApplyPortStatus.Succeeded;
        var retried = await runtime.RetryCleanupAsync(oldSession);

        Assert.False(retried.HasRemainingOwnership);
        Assert.Equal(0, runtime.LocalObjectLedger.Count);
        Assert.Equal(2, ports.ReleaseCalls);
        Assert.True(runtime.TryActivate(newSession));
    }

    [Fact]
    public async Task Protocol6ActorsTakeTheLocalPipeline()
    {
        // Actor states and events from the wire are local
        // objects (spawn identity: the BNpcBase row).
        var ports = new RuntimePorts();
        var runtime = Runtime(ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(session));
        var actor = new ActorState(ObjectId(), new ObjectRevision(1), new RscUserId("owner"), null, 4242,
            new Vector3State(1, 2, 3), 0, 1, ActorControlState.Default);
        Assert.Equal(
            ReceiverActorSnapshotStatus.Staged,
            runtime.StageSnapshot(session, new ObjectSnapshotMessage(
                new ServerSequence(1), new AuthoritativeObjectState[] { actor }, Array.Empty<ObjectTombstone>())).Status);
        var initial = await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(1, initial.LocalProcessed);
        Assert.Equal(1, runtime.State.OwnedLocalObjects);
        Assert.Equal(1, ports.SpawnCalls);

        // A transform change updates the same instance; the identity is unchanged.
        Assert.True(runtime.AcceptUpdated(session, new ObjectUpdatedMessage(new ServerSequence(2),
            actor with { Revision = new ObjectRevision(2), Scale = 2 })).Accepted);
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(1, ports.SpawnCalls);
        Assert.Equal(1, ports.ApplyCalls);

        // Its tombstone goes to the local pipeline and releases that receipt.
        Assert.True(runtime.AcceptDeleted(session, new ObjectDeletedMessage(new ServerSequence(3),
            new ObjectTombstone(actor.ObjectId, RscObjectKind.Actor, new ObjectRevision(3)))).Accepted);
        var removal = await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(1, removal.LocalProcessed);
        Assert.Equal(0, runtime.State.OwnedLocalObjects);
        Assert.Equal(1, ports.ReleaseCalls);
    }

    [Fact]
    public async Task AKindScopedResetReleasesOnlyThatKindAndKeepsTheOthersDrawn()
    {
        // GPose or a cutscene redraws actors only; furniture keeps its receipt.
        var ports = new RuntimePorts();
        var runtime = Runtime(ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(session));
        var actor = new ActorState(ObjectId(), new ObjectRevision(1), new RscUserId("owner"), null, 4242,
            new Vector3State(1, 2, 3), 0, 1, ActorControlState.Default);
        var furniture = Furniture(ObjectId(), 1, "furniture:indoor:6000", 1);
        runtime.StageSnapshot(session, new ObjectSnapshotMessage(
            new ServerSequence(1), new AuthoritativeObjectState[] { actor, furniture }, Array.Empty<ObjectTombstone>()));
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(2, ports.SpawnCalls);

        runtime.ResetLocalObjects(RscObjectKind.Actor);
        for (var pass = 0; pass < 4; pass++)
            await runtime.PumpAsync(session, DateTimeOffset.UtcNow);

        Assert.Equal(1, ports.ReleaseCalls);
        Assert.Equal(3, ports.SpawnCalls);
        Assert.Equal(2, runtime.State.OwnedLocalObjects);
        Assert.Equal(ApplyDomainPhase.Open, runtime.LocalObjectDomain.Phase);
    }

    [Fact]
    public async Task HideReleasesOnlyLocalReceiptAndRevealUsesLatestDesiredState()
    {
        var ports = new RuntimePorts();
        var runtime = Runtime(ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(session));
        var store = runtime.LocalObjectStore!;
        var furniture = Furniture(ObjectId(), 1, "furniture:indoor:6000", 1);
        var light = Light(ObjectId(), 1, "point", 1);
        runtime.StageSnapshot(session, new ObjectSnapshotMessage(new ServerSequence(1), [furniture, light], []));
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        var snapshot = runtime.GetDesiredLocalObjects();
        Assert.True(store.ToggleLocalVisibility(furniture));
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Same(snapshot, runtime.GetDesiredLocalObjects());
        Assert.Equal(1, runtime.State.OwnedLocalObjects);
        Assert.Equal(1, ports.ReleaseCalls);
        Assert.Contains("release:Furniture:1", ports.Events);
        var moved = furniture with { Revision = new ObjectRevision(2), Position = new Vector3State(8, 2, 3) };
        Assert.True(runtime.AcceptUpdated(session, new ObjectUpdatedMessage(new ServerSequence(2), moved)).Accepted);
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.False(store.ToggleLocalVisibility(furniture));
        Assert.Equal(2, ports.SpawnCalls);
        Assert.Equal(0, ports.ApplyCalls);
        Assert.True(store.ToggleLocalVisibility(moved));
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(moved, ports.LastSpawned);
        Assert.Equal(3, ports.SpawnCalls);
        Assert.Equal(2, runtime.State.OwnedLocalObjects);

        Assert.True(store.ToggleLocalVisibility(light));
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.True(runtime.AcceptDeleted(session, new ObjectDeletedMessage(new ServerSequence(3),
            new ObjectTombstone(light.ObjectId, RscObjectKind.Light, new ObjectRevision(2)))).Accepted);
        Assert.Equal((0, 0), store.VisibilityCounts);
        store.RevealAll();
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(3, ports.SpawnCalls);
        Assert.Equal(2, ports.ReleaseCalls);
        Assert.True(store.ToggleLocalVisibility(moved));
        await runtime.DisconnectAsync(session);
        Assert.Equal((0, 0), store.VisibilityCounts);
        Assert.False(store.ToggleLocalVisibility(moved));
    }

    [Fact]
    public async Task HideDuringLoadingCancelsPollAndRapidToggleRetainsLastIntent()
    {
        var ports = new RuntimePorts();
        ports.SpawnStatuses.Enqueue(ApplyPortStatus.AwaitingPayload);
        var runtime = Runtime(ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(session));
        var store = runtime.LocalObjectStore!;
        var item = Furniture(ObjectId(), 1, "furniture:indoor:6000", 1);
        runtime.StageSnapshot(session, new ObjectSnapshotMessage(new ServerSequence(1), [item], []));
        ports.AfterDispatch = () =>
        {
            ports.AfterDispatch = null;
            Assert.True(store.ToggleLocalVisibility(item));
        };
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(1, ports.ReleaseCalls);
        Assert.Equal(0, ports.ApplyCalls);
        Assert.Equal(0, runtime.State.OwnedLocalObjects);
        Assert.True(store.ToggleLocalVisibility(item));
        Assert.True(store.ToggleLocalVisibility(item));
        Assert.True(store.ToggleLocalVisibility(item));
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(2, ports.SpawnCalls);
        Assert.Equal(1, runtime.State.OwnedLocalObjects);
    }

    [Theory]
    [InlineData(ApplyPortStatus.Succeeded)]
    [InlineData(ApplyPortStatus.TransientFailure)]
    public async Task UncertainRetirementBlocksRevealWithoutDuplicateSpawn(ApplyPortStatus status)
    {
        var ports = new RuntimePorts { ReleaseStatus = status, ReleaseWarning = "unconfirmed" };
        var runtime = Runtime(ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(session));
        var store = runtime.LocalObjectStore!;
        var light = Light(ObjectId(), 1, "point", 1);
        runtime.StageSnapshot(session, new ObjectSnapshotMessage(new ServerSequence(1), [light], []));
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.True(store.ToggleLocalVisibility(light));
        var result = await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(LocalObjectReconcileStatus.PermanentFailure, Assert.Single(result.LocalWork!).Outcome.Status);
        Assert.False(store.ToggleLocalVisibility(light));
        store.RevealAll();
        Assert.Equal((1, 1), store.VisibilityCounts);
        await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(1, ports.SpawnCalls);
        Assert.Equal(1, ports.ReleaseCalls);
    }

    [Fact]
    public async Task ShowAllDrainsBeyondMailboxCapacityAndExcludesActors()
    {
        var ports = new RuntimePorts();
        var runtime = new ReceiverActorRuntime(ports, ports,
            new ReceiverActorRuntimeLimits(4, 1, 1, 1, 1, 1, 1), localObjectRuntime: ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(session));
        var store = runtime.LocalObjectStore!;
        var actor = new ActorState(ObjectId(), new ObjectRevision(1), new RscUserId("owner"), null, 4242,
            new Vector3State(1, 2, 3), 0, 1, ActorControlState.Default);
        var lights = Enumerable.Range(0, 3).Select(_ => Light(ObjectId(), 1, "point", 1)).ToArray();
        runtime.StageSnapshot(session, new ObjectSnapshotMessage(new ServerSequence(1), [actor, .. lights], []));
        for (var i = 0; i < 4; i++) await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(4, ports.SpawnCalls);
        Assert.False(store.ToggleLocalVisibility(actor));
        foreach (var light in lights) Assert.True(store.ToggleLocalVisibility(light));
        for (var i = 0; i < 3; i++) await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(3, ports.ReleaseCalls);
        Assert.Equal((3, 0), store.VisibilityCounts);
        store.RevealAll();
        for (var i = 0; i < 3; i++) await runtime.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal((0, 0), store.VisibilityCounts);
        Assert.Equal(7, ports.SpawnCalls);
        Assert.Equal(4, runtime.State.OwnedLocalObjects);
    }

    private static ReceiverActorRuntime Runtime(
        RuntimePorts ports,
        int maximumCleanupEntriesPerPass = 4,
        int maximumWorkers = 2)
    {
        var limits = new ReceiverActorRuntimeLimits(
            MaximumActors: 4,
            MaximumTrackedActors: 4,
            MaximumRetryActors: 4,
            MaximumConcurrentWorkers: maximumWorkers,
            MaximumSnapshotAdmissionsPerPump: 4,
            MaximumRetryPromotionsPerPump: 4,
            MaximumCleanupEntriesPerPass: maximumCleanupEntriesPerPass);
        return new ReceiverActorRuntime(
            ports,
            ports,
            limits,
            localObjectRuntime: ports,
            localObjectRetryPolicy: new(
                MaximumAttempts: 2,
                InitialDelay: TimeSpan.FromMilliseconds(1),
                MaximumDelay: TimeSpan.FromMilliseconds(2),
                JitterRatio: 0));
    }

    internal sealed class RuntimePorts :
        IGameThreadDispatcher,
        IReceiverReadinessPort,
        ILocalObjectRuntimePort
    {
        private readonly object dispatcherGate = new();
        private bool inDispatcher;
        private readonly Dictionary<Guid, LocalObjectInstanceHandle> localObjects = new();

        public Action? DuringMutation { get; set; }
        public Action? AfterDispatch { get; set; }
        public bool IsReady => true;
        public Queue<ApplyPortStatus> SpawnStatuses { get; } = new();
        public ApplyPortStatus ReleaseStatus { get; set; } = ApplyPortStatus.Succeeded;
        public string? ReleaseWarning { get; set; }
        public AuthoritativeObjectState? LastSpawned { get; private set; }
        public int SpawnCalls { get; private set; }
        public int ApplyCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public List<string> Events { get; } = new();

        public Task<T> InvokeAsync<T>(Func<T> operation, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (dispatcherGate)
            {
                Assert.False(inDispatcher);
                inDispatcher = true;
                try
                {
                    return Task.FromResult(operation());
                }
                finally
                {
                    inDispatcher = false;
                    AfterDispatch?.Invoke();
                }
            }
        }

        public ApplyPortResult<LocalObjectInstanceHandle> SpawnOwned(
            LocalObjectSpawnRequest request)
        {
            Assert.True(inDispatcher);
            SpawnCalls++;
            DuringMutation?.Invoke();
            var status = SpawnStatuses.TryDequeue(out var configured)
                ? configured
                : ApplyPortStatus.Succeeded;
            if (status is not (ApplyPortStatus.Succeeded or ApplyPortStatus.AwaitingPayload))
                return new(status, Error: "spawn failed");

            LastSpawned = request.DesiredState;
            var handle = new LocalObjectInstanceHandle(
                Guid.NewGuid(),
                request.Token.ObjectId,
                request.Identity.Kind,
                request.SpawnGeneration);
            localObjects.Add(handle.OwnershipId, handle);
            Events.Add($"spawn:{handle.Kind}:{request.Identity.Value}:{handle.SpawnGeneration}");
            return new(status, handle);
        }

        public ApplyPortResult ApplyOwned(
            LocalObjectInstanceHandle handle,
            AuthoritativeObjectState desiredState)
        {
            Assert.True(inDispatcher);
            ApplyCalls++;
            DuringMutation?.Invoke();
            Assert.True(localObjects.ContainsKey(handle.OwnershipId));
            Events.Add($"apply:{handle.Kind}:{handle.SpawnGeneration}");
            return new(ApplyPortStatus.Succeeded);
        }

        public ApplyPortResult ReleaseOwned(LocalObjectInstanceHandle handle)
        {
            Assert.True(inDispatcher);
            ReleaseCalls++;
            Events.Add($"release:{handle.Kind}:{handle.SpawnGeneration}");
            if (ReleaseStatus == ApplyPortStatus.Succeeded)
                localObjects.Remove(handle.OwnershipId);
            return new(
                ReleaseStatus,
                ReleaseStatus == ApplyPortStatus.Succeeded ? ReleaseWarning : "release failed");
        }
    }

    private static RscObjectId ObjectId() => new(Guid.NewGuid());

    private static FurnitureState Furniture(
        RscObjectId id,
        long revision,
        string identity,
        float x) => new(
            id,
            new ObjectRevision(revision),
            new RscUserId("creator"),
            null,
            identity,
            new Vector3State(x, 2, 3),
            new RotationState(0, 0, 0, 1));

    private static LightState Light(
        RscObjectId id,
        long revision,
        string identity,
        float scale) => new(
            id,
            new ObjectRevision(revision),
            new RscUserId("creator"),
            null,
            identity == "point" ? LightIdentity.Point : identity,
            new Vector3State(1, 2, 3),
            new Vector3State(scale, scale, scale));
}
