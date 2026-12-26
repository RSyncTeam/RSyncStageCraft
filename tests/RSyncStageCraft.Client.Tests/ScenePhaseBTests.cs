using RSyncStageCraft.Core.Location;
using System.Text;
using RSyncStageCraft.Core.Authentication;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;

namespace RSyncStageCraft.Tests;

public sealed class ScenePhaseBTests
{
    [Fact]
    public async Task AllSceneConfirmationsRefuseReplacedSessionBeforeProbe()
    {
        var h = new Harness();
        var preview = (PreviewClearCompleted)Rows[2];
        var layout = LayoutPreview.Original(Indoor, [Chair, Lamp]);
        Assert.NotNull(layout);
        h.Session = h.Session with { Serial = 2 };
        Assert.False((await h.Client.ClearFromPreviewAsync(Indoor, preview, true, 1)).Completed);
        Assert.False((await h.Client.RestoreFromPreviewAsync(Indoor, h.Status, true, 1)).Completed);
        Assert.False((await h.Client.ImportFromPreviewAsync(Indoor, layout, true, 1)).Completed);
        Assert.Empty(h.Mutations);
        Assert.Equal(0, h.Probes);
    }

    [Fact]
    public async Task PendingReviewIsTiedToAccountLocationAndReviewedSession()
    {
        var h = new Harness();
        await h.Client.RestoreAsync(Indoor, h.Status, true);
        Assert.Equal("restore", h.Client.PendingAction(Indoor, 1));
        Assert.Null(h.Client.PendingAction(Destination, 1));
        h.Session = h.Session with { Serial = 2 };
        Assert.False((await h.Client.ResolveFromSessionAsync(Indoor, 1, false)).Completed);
        h.Status = h.Status with { ServerIncarnation = G(2), NextOperationSequence = 1 };
        await h.Client.ResolveFromSessionAsync(Indoor, 2, false);
        Assert.True(h.Client.RequiresReview);
        Assert.Equal("restore", h.Client.PendingAction(Indoor, 2));
        h.Session = h.Session with { Serial = 3 };
        Assert.False((await h.Client.ResolveFromSessionAsync(Indoor, 2, true)).Completed);
        Assert.True(h.Client.RequiresReview);
        Assert.True((await h.Client.ResolveFromSessionAsync(Indoor, 3, true)).Completed);
        Assert.Single(h.Mutations);
    }
    private static readonly ReceiverSessionKey Session = new(1, 1, 1);
    private static Guid G(int n) => Guid.Parse($"00000000-0000-4000-8000-{n:D12}");
    internal static readonly object[] Rows = Load();

    private static object[] Load()
    {
        var path = Path.Combine(Protocol8GoldenFixtures.Folder(), "..", "..", "..",
            "RSyncStageCraft.Client.Tests", "Fixtures", "ServerDev-Protocol10.jsonl");
        var codec = new ObjectControlMessageCodec();
        var rows = File.ReadLines(path).Select(line =>
        {
            Assert.True(codec.TryDecode(Encoding.UTF8.GetBytes(line), out var frame, out var error), error.ToString());
            return frame!.Payload;
        }).ToArray();
        Assert.Equal(34, rows.Length);
        return rows;
    }

    private static SceneTransaction Tx(int i) => (SceneTransaction)Rows[i];
    private static async Task<ReceiverActorRuntime> Start(bool empty = false,
        ILocalObjectStateFingerprint? fingerprint = null)
    {
        var ports = new ReceiverLocalObjectRuntimeTests.RuntimePorts();
        var runtime = new ReceiverActorRuntime(ports, ports, localObjectRuntime: ports,
            humanActors: new HumanActorDesiredSet(), localObjectFingerprint: fingerprint);
        Assert.True(runtime.TryActivate(Session));
        var snapshot = empty ? new ObjectSnapshotMessage(new(100), [], []) : (ObjectSnapshotMessage)Rows[0];
        Assert.True(runtime.StageSnapshot(Session, snapshot).Accepted);
        for (var i = 0; i < 10 && runtime.Snapshots.HasPendingFor(Session); i++)
            await runtime.PumpAsync(Session, DateTimeOffset.UtcNow);
        Assert.True(runtime.Events.IsInitializedFor(Session, new(100)));
        return runtime;
    }

    [Fact]
    public async Task SharedBatchUsesThreeTransactionsAndNeverAcknowledgesACompletionAsAnEvent()
    {
        var runtime = await Start();
        var f = new ClientControlResponseCorrelationTests.Fixture();
        var batch = f.Register(ClientControlRequestKind.Events, 100, 3);
        var snapshot = (ObjectSnapshotMessage)Rows[0];
        foreach (var index in new[] { 5, 10, 15 })
        {
            var tx = Tx(index);
            var frame = f.Message(batch, ObjectProtocolMessageType.SceneTransaction, tx);
            bool Permitted(ServerSequence seq) => f.Registry.CanObserveTransaction(f.BindingCapability, frame.Envelope, seq);
            Assert.False(Permitted(new(tx.Sequence.Value + 1)));
            Assert.True(Permitted(tx.Sequence));
            Assert.Equal(tx.Sequence.Value - 1, runtime.Events.CurrentSequence.Value);
            Assert.True(runtime.Events.AcceptTransaction(Session, tx).Accepted);
            Assert.Equal(ClientControlResponseStatus.EventObserved, f.Receive(batch, frame).Status);
            Assert.False(Permitted(tx.Sequence));
            Assert.False(runtime.Events.AcceptTransaction(Session, tx).Accepted);
            Assert.Equal(tx.Sequence, runtime.Events.CurrentSequence);
            if (index == 5)
                foreach (var tomb in tx.Tombstones)
                    Assert.Null(runtime.GetDesiredLocalObject(tomb.ObjectId));
            foreach (var item in tx.AddedObjects)
                Assert.Equal(item, runtime.GetDesiredLocalObject(item.ObjectId));
            if (index == 10)
            {
                var retry = (SceneOperationCompleted)Rows[12];
                Assert.True(retry.Replayed);
                Assert.Equal(runtime.Events.CurrentSequence, retry.Watermark);
            }
        }
        Assert.True(f.Receive(batch, f.Completion(batch, 103, 103, 3, false)).Completed);
        foreach (var item in snapshot.Objects.Skip(2).Take(2))
            Assert.Equal(item, runtime.GetDesiredLocalObject(item.ObjectId));
        Assert.Equal(snapshot.Objects[4], Assert.Single(runtime.HumanActors!.Read().Humans));
        Assert.Equal(6, runtime.GetDesiredLocalObjects().Count);
    }

    [Fact]
    public async Task BadFinalDeletionDoesNotRemoveFirstItemOrAdvanceSequence()
    {
        var runtime = await Start();
        var tx = Tx(5);
        var before = runtime.GetDesiredLocalObjects();
        Assert.False(runtime.Events.AcceptTransaction(Session, tx with
        {
            Tombstones = [tx.Tombstones[0], tx.Tombstones[1] with { DeletionRevision = new(7) }],
        }).Accepted);
        Assert.Same(before, runtime.GetDesiredLocalObjects());
        Assert.False(runtime.Events.AcceptTransaction(Session, Tx(10)).Accepted);
        Assert.True(runtime.Events.AcceptTransaction(Session, tx).Accepted);
    }

    [Theory]
    [InlineData(103)]
    [InlineData(104)]
    [InlineData(105)]
    [InlineData(106)]
    public async Task ExistingIdentitiesRejectEntireAddition(int collision)
    {
        var runtime = await Start();
        var tx = Tx(10);
        var light = (LightState)tx.AddedObjects[1];
        var invalid = tx with { Sequence = new(101),
            AddedObjects = [tx.AddedObjects[0], light with { ObjectId = new(G(collision)) }] };
        Assert.True(invalid.IsValid);
        Assert.False(runtime.Events.AcceptTransaction(Session, invalid).Accepted);
        Assert.Null(runtime.GetDesiredLocalObject(tx.AddedObjects[0].ObjectId));
        Assert.Equal(100, runtime.Events.CurrentSequence.Value);
    }

    private sealed class FailLight : ILocalObjectStateFingerprint
    {
        public string Compute(AuthoritativeObjectState state) =>
            state is LightState ? throw new InvalidOperationException() : "fixture";
    }

    [Fact]
    public async Task FingerprintFailureCannotPublishPartialState()
    {
        var runtime = await Start(true, new FailLight());
        Assert.False(runtime.Events.AcceptTransaction(Session, Tx(10) with { Sequence = new(101) }).Accepted);
        Assert.Empty(runtime.GetDesiredLocalObjects());
        Assert.Equal(100, runtime.Events.CurrentSequence.Value);
    }

    [Fact]
    public async Task FullCapacityAcceptedAsOneEventAndOverflowRejected()
    {
        var runtime = await Start(true);
        var template = (FurnitureState)Tx(10).AddedObjects[0];
        var states = Enumerable.Range(1000, 4096).Select(i => template with { ObjectId = new(G(i)) }).ToArray();
        var tx = new SceneTransaction(new(101), G(500), states, []);
        Assert.True(runtime.Events.AcceptTransaction(Session, tx).Accepted);
        Assert.Equal(4096, runtime.GetDesiredLocalObjects().Count);
        Assert.False(runtime.Events.AcceptTransaction(Session, Tx(10)).Accepted);
        Assert.Equal(101, runtime.Events.CurrentSequence.Value);
    }

    [Fact]
    public async Task RenderingDrainsAcrossMailboxLimit()
    {
        var ports = new ReceiverLocalObjectRuntimeTests.RuntimePorts();
        var runtime = new ReceiverActorRuntime(ports, ports, localObjectRuntime: ports);
        Assert.True(runtime.TryActivate(Session));
        Assert.True(runtime.StageSnapshot(Session, new(new(100), [], [])).Accepted);
        await runtime.PumpAsync(Session, DateTimeOffset.UtcNow);
        var template = (FurnitureState)Tx(10).AddedObjects[0];
        var states = Enumerable.Range(1000, 257).Select(i => template with { ObjectId = new(G(i)) }).ToArray();
        Assert.True(runtime.Events.AcceptTransaction(Session, new(new(101), G(500), states, [])).Accepted);
        Assert.Equal(0, ports.SpawnCalls);
        for (var i = 0; i < 300 && ports.SpawnCalls < states.Length; i++)
            await runtime.PumpAsync(Session, DateTimeOffset.UtcNow);
        Assert.Equal(states.Length, ports.SpawnCalls);
    }

    private sealed class Harness
    {
        internal SceneSession Session = new(1, "synthetic", new("synthetic-a"));
        internal RestoreStatusCompleted Status = (RestoreStatusCompleted)Rows[7];
        internal readonly List<object> Mutations = [];
        internal readonly SceneOperations Client;
        internal Func<object, Guid, Task<ServerCommandResult>> Respond = (_, _) =>
            Task.FromResult(new ServerCommandResult(ServerCommandStatus.NotConnected) { OutcomeUnknown = true });

        internal int Probes;
        internal Harness()
        {
            Client = new(() => Session, (_, request, id, _) =>
            {
                if (request is GetRestoreStatusRequest)
                {
                    Probes++;
                    return Task.FromResult(Success(Status with { RequestId = id }));
                }
                Mutations.Add(request);
                return Respond(request, id);
            });
        }

        internal static ServerCommandResult Success(object reply) =>
            new(ServerCommandStatus.Completed) { SceneReply = reply };
    }

    private static SceneLocation Indoor => ((CommitRestoreRequest)Rows[8]).Location;

    [Fact]
    public async Task RestoreRetryUsesOriginalGenerationEvenWhenAlreadyConsumed()
    {
        var h = new Harness();
        Assert.True((await h.Client.RestoreAsync(Indoor, h.Status, true)).OutcomeUnknown);
        var first = Assert.IsType<CommitRestoreRequest>(Assert.Single(h.Mutations));
        h.Session = h.Session with { Serial = 2 };
        h.Status = ((RestoreStatusCompleted)Rows[17]) with { NextOperationSequence = 3 };
        h.Respond = (_, id) => Task.FromResult(Harness.Success(((SceneOperationCompleted)Rows[12]) with
            { RequestId = id, Operation = first.Operation }));
        var result = await h.Client.RetryAsync(Indoor);
        var second = Assert.IsType<CommitRestoreRequest>(h.Mutations[1]);
        Assert.NotEqual(first.RequestId, second.RequestId);
        Assert.Equal(first with { RequestId = second.RequestId }, second);
        var reply = Assert.IsType<SceneOperationCompleted>(result.SceneReply);
        Assert.True(reply.Replayed);
        Assert.Equal(102, reply.Watermark.Value);
        Assert.False(h.Client.HasUncertainOperation);
    }

    [Fact]
    public async Task RestartRequiresNewSnapshotAndExplicitReviewWithoutReplay()
    {
        var h = new Harness();
        await h.Client.RestoreAsync(Indoor, h.Status, true);
        h.Status = h.Status with { ServerIncarnation = G(2), NextOperationSequence = 1 };
        Assert.True((await h.Client.RetryAsync(Indoor)).OutcomeUnknown);
        Assert.True(h.Client.RequiresReview);
        Assert.False((await h.Client.ReconcileAfterReviewAsync(Indoor)).Completed);
        h.Session = h.Session with { Serial = 2 };
        Assert.True((await h.Client.ReconcileAfterReviewAsync(Indoor)).Completed);
        Assert.False(h.Client.HasUncertainOperation);
        Assert.Single(h.Mutations);
    }

    [Fact]
    public async Task UncertainMutationIsFencedByAccountEndpointLocationAndIntent()
    {
        var h = new Harness();
        var original = h.Session;
        await h.Client.RestoreAsync(Indoor, h.Status, true);
        await h.Client.RestoreAsync(Indoor, h.Status, true);
        await h.Client.RetryAsync(((ImportLayoutRequest)Rows[13]).Location);
        h.Session = original with { Account = new("synthetic-b") };
        await h.Client.RetryAsync(Indoor);
        h.Session = original with { Endpoint = "different" };
        await h.Client.RetryAsync(Indoor);
        Assert.Single(h.Mutations);
        Assert.True(h.Client.HasUncertainOperation);
    }

    [Fact]
    public async Task ImportFreezesInputAndExcludesConcurrentWriters()
    {
        var h = new Harness();
        var import = (ImportLayoutRequest)Rows[13];
        var list = import.Objects.ToList();
        var wait = new TaskCompletionSource<ServerCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Respond = (_, _) => wait.Task;
        var first = h.Client.ImportAsync(import.Location, list, true);
        list.Clear();
        Assert.Equal(ServerCommandStatus.Busy, (await h.Client.RestoreAsync(Indoor, h.Status, true)).Status);
        wait.SetResult(new(ServerCommandStatus.NotConnected) { OutcomeUnknown = true });
        await first;
        await h.Client.RetryAsync(import.Location);
        var retry = Assert.IsType<ImportLayoutRequest>(h.Mutations[1]);
        Assert.Equal(import.Objects, retry.Objects);
        Assert.Equal(((ImportLayoutRequest)h.Mutations[0]).Operation, retry.Operation);
    }

    [Theory]
    [InlineData(ProtocolRejectReason.OperationExpired, true, true)]
    [InlineData(ProtocolRejectReason.OperationInProgress, true, false)]
    [InlineData(ProtocolRejectReason.OperationSequenceMismatch, true, true)]
    [InlineData(ProtocolRejectReason.RequestConflict, true, true)]
    [InlineData(ProtocolRejectReason.PersistenceFailed, false, false)]
    [InlineData(ProtocolRejectReason.ReclamationPending, false, false)]
    [InlineData(ProtocolRejectReason.CapacityExceeded, false, false)]
    public async Task RejectionsDistinguishTerminalAndUncertain(ProtocolRejectReason reason, bool uncertain, bool review)
    {
        var h = new Harness();
        h.Respond = (_, _) => Task.FromResult(new ServerCommandResult(ServerCommandStatus.Rejected, RejectReason: reason));
        var reply = await h.Client.RestoreAsync(Indoor, h.Status, true);
        Assert.Equal(reason, reply.RejectReason);
        Assert.Equal(uncertain, h.Client.HasUncertainOperation);
        Assert.Equal(review, h.Client.RequiresReview);
    }

    [Fact]
    public async Task RefusedRetryDoesNotResolveLostOutcomeOrEnableAnotherMutation()
    {
        var h = new Harness();
        await h.Client.RestoreAsync(Indoor, h.Status, true);
        h.Session = h.Session with { Serial = 2 };
        h.Respond = (_, _) => Task.FromResult(new ServerCommandResult(ServerCommandStatus.Rejected,
            RejectReason: ProtocolRejectReason.NotReady));
        Assert.True((await h.Client.RetryAsync(Indoor)).OutcomeUnknown);
        Assert.True((await h.Client.ReconcileAfterReviewAsync(Indoor)).OutcomeUnknown);
        Assert.True(h.Client.HasUncertainOperation);
    }

    [Fact]
    public async Task StaleRecoveryAndMissingConfirmationSendNoMutation()
    {
        var h = new Harness();
        var preview = (PreviewClearCompleted)Rows[2];
        var import = (ImportLayoutRequest)Rows[13];
        await h.Client.RestoreAsync(Indoor, h.Status with { RecoveryId = G(12) }, true);
        await h.Client.RestoreAsync(Indoor, h.Status, false);
        await h.Client.ClearAsync(Indoor, preview, false);
        await h.Client.ImportAsync(import.Location, import.Objects, false);
        Assert.Empty(h.Mutations);
    }

    private static readonly SceneLocation Destination = new(100, new HousingLocation(1, 1, 31, 0, 2));
    private static readonly FurnitureCreatePayload Chair = new(
        LocationScenes.SceneFor(Indoor), "furniture:indoor:1001", new(10, 2, 20), new(0, 0, 0, 1), Indoor) { Stain = 42 };
    private static readonly LightCreatePayload Lamp = new(
        Chair.SceneId, "light:point", new(12, 5, 20), new(1, 1, 1), Indoor)
        { Color = new(.25f, .5f, 1), Intensity = 4, Range = 12 };

    [Fact]
    public async Task OriginalPreviewRequiresEntireAddressBeforeProbe()
    {
        var h = new Harness();
        var address = Indoor.Housing!.Value;
        var preview = LayoutPreview.Original(Indoor, [Chair, Lamp]);
        Assert.NotNull(preview);
        foreach (var location in new SceneLocation[] {
            Indoor with { TerritoryId = 101 }, Destination, new(101, null),
            new(100, address with { WorldId = 2 }), new(100, address with { Ward = 2 }),
            new(100, address with { Room = 1 }), new(100, address with { Workshop = true }),
            new(100, address with { Plot = 2 }), new(101, address with { Plot = 0 }) })
            Assert.Equal(ServerCommandStatus.Invalid, (await h.Client.ImportAsync(location, preview, true)).Status);
        Assert.Equal(ServerCommandStatus.Invalid, (await h.Client.ImportAsync(Indoor, preview, false)).Status);
        Assert.Equal(0, h.Probes);
        await h.Client.ImportAsync(Indoor, preview, true);
        var sent = Assert.IsType<ImportLayoutRequest>(Assert.Single(h.Mutations));
        Assert.Equal(new ObjectCreatePayload[] { Chair, Lamp }, sent.Objects);
    }

    [Fact]
    public async Task RelativePreviewMatchesSharedFixtureAndFreezesRetry()
    {
        var h = new Harness();
        ObjectCreatePayload[] source = [Chair, Lamp];
        var preview = LayoutPreview.Relative(Indoor, source, Destination, new(10, 2, 20), new(100, 10, 200), MathF.PI / 2);
        Assert.NotNull(preview);
        source[0] = Lamp;
        Assert.Equal(ServerCommandStatus.Invalid, (await h.Client.ImportAsync(Indoor, preview, true)).Status);
        Assert.Equal(0, h.Probes);
        Assert.True((await h.Client.ImportAsync(Destination, preview, true)).OutcomeUnknown);
        var sent = Assert.IsType<ImportLayoutRequest>(Assert.Single(h.Mutations));
        var expected = (ImportLayoutRequest)Rows[13];
        Assert.Equal(expected.Location, sent.Location);
        var f = Assert.IsType<FurnitureCreatePayload>(sent.Objects[0]);
        var target = Assert.IsType<FurnitureCreatePayload>(expected.Objects[0]);
        Assert.Equal(target, f with { Rotation = target.Rotation });
        Assert.Equal(target.Rotation.X, f.Rotation.X, 4);
        Assert.Equal(target.Rotation.Y, f.Rotation.Y, 4);
        Assert.Equal(target.Rotation.Z, f.Rotation.Z, 4);
        Assert.Equal(target.Rotation.W, f.Rotation.W, 4);
        Assert.Equal(expected.Objects[1], sent.Objects[1]);
        await h.Client.RetryAsync(Destination);
        var retry = Assert.IsType<ImportLayoutRequest>(h.Mutations[1]);
        Assert.NotEqual(sent.RequestId, retry.RequestId);
        Assert.Equal(sent.Operation, retry.Operation);
        Assert.Equal(sent.Objects, retry.Objects);
    }

    [Fact]
    public void InvalidLayoutFailsAsAWhole()
    {
        var retagged = Chair with { Location = Destination, SceneId = LocationScenes.SceneFor(Destination) };
        Assert.Null(LayoutPreview.Original(Indoor, [retagged]));
        Assert.Null(LayoutPreview.Original(Indoor, [Chair, Lamp with { SceneId = retagged.SceneId }]));
        Assert.Null(LayoutPreview.Relative(Indoor, [Chair, retagged], Destination, default, default, 0));
        Assert.Null(LayoutPreview.Relative(Indoor, [Chair], Destination, default, default, float.NaN));
        Assert.Null(LayoutPreview.Relative(Indoor, [Chair], Destination, new(float.PositiveInfinity, 0, 0), default, 0));
        Assert.Null(LayoutPreview.Relative(Indoor, [Chair], Destination, default, new(100000, 0, 0), 0));
        Assert.Null(LayoutPreview.Original(Indoor, [Chair with { Rotation = default }]));
        Assert.Null(LayoutPreview.Original(Indoor, []));
        Assert.Null(LayoutPreview.Original(Indoor, Enumerable.Repeat(Chair, 4097).ToArray()));
    }

    [Fact]
    public void RelativeOutdoorPlacementRetainsTiltAndVerticalOffset()
    {
        var outdoor = new SceneLocation(101, new HousingLocation(1, 1, 0, 0, 1));
        var tilted = Chair with { Rotation = new(.6f, 0, 0, .8f) };
        var preview = LayoutPreview.Relative(Indoor, [tilted, Lamp], outdoor, new(10, 2, 20), new(0, 3, 0), -MathF.PI / 2);
        Assert.NotNull(preview);
        var f = Assert.IsType<FurnitureCreatePayload>(preview.Objects[0]);
        var l = Assert.IsType<LightCreatePayload>(preview.Objects[1]);
        Assert.Equal(outdoor, f.Location);
        Assert.Equal(LocationScenes.SceneFor(outdoor), l.SceneId);
        Assert.Equal(.424264f, f.Rotation.Z, 4);
        Assert.Equal(6, l.Position.Y);
        Assert.Equal(2f, l.Position.Z, 4);
    }
}
