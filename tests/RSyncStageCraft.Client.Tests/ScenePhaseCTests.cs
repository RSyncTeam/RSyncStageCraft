using RSyncStageCraft.Core.Receiver.Ports;
using System.Net.WebSockets;
using RSyncStageCraft.Core;
using RSyncStageCraft.Core.Authentication;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;

namespace RSyncStageCraft.Tests;

public sealed class ScenePhaseCTests
{
    private sealed class FrameDispatcher(ReceiverLocalObjectRuntimeTests.RuntimePorts ports) : IGameThreadDispatcher
    {
        public int Frames;
        public bool Delayed;

        public async Task<T> InvokeAsync<T>(Func<T> operation, CancellationToken cancellationToken)
        {
            if (Delayed)
            {
                Frames++;
                await Task.Delay(17, cancellationToken);
            }
            return await ports.InvokeAsync(operation, cancellationToken);
        }
    }

    [Fact]
    public async Task FullOwnedClearDrainsInBoundedFrameworkBatchesBeforeReplyDeadline()
    {
        var scene = FullScene();
        var ports = new ReceiverLocalObjectRuntimeTests.RuntimePorts();
        var frames = new FrameDispatcher(ports);
        var runtime = new ReceiverActorRuntime(frames, ports, localObjectRuntime: ports);
        var key = new ReceiverSessionKey(1, 1, 1);
        Assert.True(runtime.TryActivate(key));
        Assert.True(runtime.StageSnapshot(key, new(new(100), scene, [])).Accepted);
        for (var i = 0; i < 4096 && ports.SpawnCalls != scene.Length; i++)
            await runtime.PumpAsync(key, DateTimeOffset.UtcNow);
        Assert.Equal(scene.Length, ports.SpawnCalls);
        var deletions = scene.Select(x => new ObjectTombstone(x.ObjectId, x.Kind, new(2))).ToArray();
        Assert.True(runtime.Events.AcceptTransaction(key, new(new(101), Guid.NewGuid(), [], deletions)).Accepted);
        var store = runtime.LocalObjectStore!;
        Assert.True(store.NeedsRemovalCapacity(4096));
        Assert.False(store.NeedsRemovalCapacity(4097));
        frames.Delayed = true;
        runtime.DrainingForAdmission = true;
        using var timeout = new CancellationTokenSource(ServerConnectionOptions.Default.ReplyTimeout);
        while (store.Count > 0)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var result = await runtime.PumpAsync(key, DateTimeOffset.UtcNow, timeout.Token);
            Assert.InRange(result.LocalProcessed, 0, 16);
        }
        Assert.Equal(256, frames.Frames);
        Assert.Equal(4096, ports.ReleaseCalls);
        Assert.Equal(0, runtime.State.OwnedLocalObjects);
        Assert.Equal(0, runtime.State.TrackedLocalWork);
        Assert.Equal(0, runtime.State.DelayedLocalRetries);
        Assert.False(store.NeedsRemovalCapacity(4096));
    }

    [Fact]
    public async Task RetrySaturationDefersRemovalUntilCapacityReturns()
    {
        var ports = new ReceiverLocalObjectRuntimeTests.RuntimePorts();
        var runtime = new ReceiverActorRuntime(ports, ports,
            ReceiverActorRuntimeLimits.Default with { MaximumRetryActors = 1, MaximumRetryPromotionsPerPump = 1 }, localObjectRuntime: ports);
        var key = new ReceiverSessionKey(1, 1, 1);
        var items = FullScene()[..2];
        var now = DateTimeOffset.UtcNow;
        Assert.True(runtime.TryActivate(key));
        Assert.True(runtime.StageSnapshot(key, new(new(100), items, [])).Accepted);
        await runtime.PumpAsync(key, now);
        ports.ReleaseStatus = ApplyPortStatus.TransientFailure;
        var deleted = items.Select(x => new ObjectTombstone(x.ObjectId, x.Kind, new(2))).ToArray();
        Assert.True(runtime.Events.AcceptTransaction(key, new(new(101), Guid.NewGuid(), [], deleted)).Accepted);
        runtime.DrainingForAdmission = true;
        await runtime.PumpAsync(key, now);
        await runtime.PumpAsync(key, now);
        Assert.Equal(1, runtime.State.DelayedLocalRetries);
        Assert.Equal(2, ports.ReleaseCalls);
        ports.ReleaseStatus = ApplyPortStatus.Succeeded;
        for (var i = 0; i < 4; i++)
            await runtime.PumpAsync(key, now.AddMinutes(1));
        Assert.Equal(4, ports.ReleaseCalls);
        Assert.Equal(0, runtime.LocalObjectStore!.Count);
        Assert.Equal(0, runtime.State.OwnedLocalObjects);
        Assert.Equal(0, runtime.State.DelayedLocalRetries);
    }

    [Fact]
    public async Task IndividualEventsRespectCombinedCapacityAndHumanIdentity()
    {
        var ports = new ReceiverLocalObjectRuntimeTests.RuntimePorts();
        var runtime = new ReceiverActorRuntime(ports, ports, localObjectRuntime: ports,
            humanActors: new HumanActorDesiredSet());
        var key = new ReceiverSessionKey(1, 1, 1);
        var scene = FullScene();
        var human = (HumanActorState)Row<ObjectSnapshotMessage>(0).Objects[4];
        var other = human with { ObjectId = scene[^1].ObjectId };
        Assert.True(runtime.TryActivate(key));
        Assert.True(runtime.StageSnapshot(key, new(new(100), [.. scene[..^1], human], [])).Accepted);
        while (runtime.Snapshots.HasPendingFor(key)) await runtime.PumpAsync(key, DateTimeOffset.UtcNow);
        Assert.False(runtime.AcceptCreated(key, new(new(101), scene[^1])).Accepted);
        Assert.False(runtime.AcceptCreated(key, new(new(101), other)).Accepted);
        Assert.False(runtime.AcceptDeleted(key, new(new(101), new(other.ObjectId, scene[0].Kind, new(2)))).Accepted);
        Assert.False(runtime.AcceptCreated(key, new(new(101), scene[0] with { ObjectId = human.ObjectId })).Accepted);
        Assert.True(runtime.AcceptDeleted(key, new(new(101), new(human.ObjectId, human.Kind, new(2)))).Accepted);
        Assert.False(runtime.AcceptUpdated(key, new(new(102), human with { Revision = new(3) })).Accepted);
        Assert.True(runtime.AcceptCreated(key, new(new(102), scene[^1])).Accepted);
        Assert.Equal(4096, runtime.LocalObjectStore!.Count);
        Assert.Empty(runtime.HumanActors!.Read().Humans);
    }

    [Fact]
    public async Task RetiredDeletionRejectsLateEventsAndNeverReissuesTokens()
    {
        var ports = new ReceiverLocalObjectRuntimeTests.RuntimePorts();
        var runtime = new ReceiverActorRuntime(ports, ports, localObjectRuntime: ports);
        var key = new ReceiverSessionKey(1, 1, 1);
        var item = FullScene()[0];
        Assert.True(runtime.TryActivate(key));
        var store = runtime.LocalObjectStore!;
        Assert.True(runtime.StageSnapshot(key, new(new(100), [item], [])).Accepted);
        await runtime.PumpAsync(key, DateTimeOffset.UtcNow);
        for (var i = 0; i < 10; i++)
        {
            var seq = 101 + i * 2;
            Assert.True(store.TryGetCurrent(key, item.ObjectId, out var current));
            Assert.True(runtime.AcceptDeleted(key, new(new(seq), new(item.ObjectId, item.Kind, new(2)))).Accepted);
            Assert.True(store.TryGetRemoval(key, item.ObjectId, out var deleted));
            await runtime.PumpAsync(key, DateTimeOffset.UtcNow);
            await runtime.PumpAsync(key, DateTimeOffset.UtcNow);
            Assert.Equal(0, store.Count);
            Assert.False(runtime.AcceptCreated(key, new(new(seq), item)).Accepted);
            Assert.False(runtime.AcceptCreated(key, new(new(seq + 2), item)).Accepted);
            Assert.False(runtime.AcceptUpdated(key, new(new(seq + 1), item with { Revision = new(3) })).Accepted);
            Assert.Equal(seq, runtime.Events.CurrentSequence.Value);
            Assert.True(runtime.AcceptCreated(key, new(new(seq + 1), item)).Accepted);
            Assert.False(store.IsCurrent(current.Token));
            Assert.False(store.TryMarkRemovalCompleted(deleted.Token));
            Assert.False(store.TryExecuteCurrent(deleted.Token, () => throw new InvalidOperationException(), out bool _));
            await runtime.PumpAsync(key, DateTimeOffset.UtcNow);
        }
        Assert.Equal(10, ports.ReleaseCalls);
    }

    [Fact]
    public async Task FailedCleanupRetainsRecordUntilRetryReleasesOwnership()
    {
        var ports = new ReceiverLocalObjectRuntimeTests.RuntimePorts();
        var runtime = new ReceiverActorRuntime(ports, ports, localObjectRuntime: ports);
        var key = new ReceiverSessionKey(1, 1, 1);
        var item = FullScene()[0];
        var now = DateTimeOffset.UtcNow;
        Assert.True(runtime.TryActivate(key));
        Assert.True(runtime.StageSnapshot(key, new(new(100), [item], [])).Accepted);
        await runtime.PumpAsync(key, now);
        ports.ReleaseStatus = ApplyPortStatus.TransientFailure;
        Assert.True(runtime.Events.AcceptTransaction(key,
            new(new(101), Guid.NewGuid(), [], [new(item.ObjectId, item.Kind, new(2))])).Accepted);
        await runtime.PumpAsync(key, now);
        await runtime.PumpAsync(key, now);
        Assert.True(runtime.LocalObjectStore!.TryGetRemoval(key, item.ObjectId, out var pending));
        Assert.False(pending.Completed);
        Assert.Equal(1, runtime.State.DelayedLocalRetries);
        Assert.False(runtime.Events.AcceptTransaction(key, new(new(102), Guid.NewGuid(), [item], [])).Accepted);
        Assert.Equal(101, runtime.Events.CurrentSequence.Value);
        ports.ReleaseStatus = ApplyPortStatus.Succeeded;
        await runtime.PumpAsync(key, now.AddMinutes(1));
        await runtime.PumpAsync(key, now.AddMinutes(1));
        Assert.Equal(0, runtime.LocalObjectStore.Count);
        Assert.Equal(0, runtime.State.DelayedLocalRetries);
        Assert.Equal(0, runtime.State.OwnedLocalObjects);
        Assert.Equal(2, ports.ReleaseCalls);
    }

    private static T Row<T>(int index) => (T)ScenePhaseBTests.Rows[index];
    private static FurnitureState[] FullScene()
    {
        var template = (FurnitureState)Row<SceneTransaction>(10).AddedObjects[0];
        return Enumerable.Range(1, 4096).Select(i => template with
            { ObjectId = new(new Guid(i, 0, 0, new byte[8])) }).ToArray();
    }

    [Fact]
    public async Task FullSnapshotRecoversWithinProductionBoundAndDrainsEveryIdentity()
    {
        var ports = new ReceiverLocalObjectRuntimeTests.RuntimePorts();
        var receiver = new ReceiverActorRuntime(ports, ports, localObjectRuntime: ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(receiver.TryActivate(session));
        var scene = FullScene();
        Assert.True(receiver.StageSnapshot(session, new(new(103), scene, [])).Accepted);
        for (var i = 0; i < ServerConnectionOptions.Default.MaximumSnapshotPumps - 1 &&
            receiver.Snapshots.HasPendingFor(session); i++)
        {
            await receiver.PumpAsync(session, DateTimeOffset.UtcNow);
            Assert.InRange(receiver.LocalObjectCoordinator!.QueuedCount, 0, 128);
        }
        Assert.Equal(0, receiver.Snapshots.PendingCount);
        Assert.Equal(103, receiver.Events.CurrentSequence.Value);
        for (var i = 0; i < scene.Length && ports.SpawnCalls < scene.Length; i++)
            await receiver.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(scene.Length, ports.SpawnCalls);
    }

    // Exercise the production connection, codec, correlation, receiver and ACK loop.
    // The only socket is a scripted in-memory peer. No server binary is loaded.
    private sealed class Peer : IAsyncDisposable
    {
        private readonly ObjectControlMessageCodec codec = new();
        private readonly System.Threading.Channels.Channel<(int Attempt, long Sequence)> acknowledgements =
            System.Threading.Channels.Channel.CreateUnbounded<(int, long)>();
        internal readonly RSyncStageCraftRuntime Runtime;
        internal readonly ServerConnectionService Service;
        internal SceneOperations Scenes => Service.Scenes;
        internal Func<int, ObjectSnapshotMessage> Snapshot = _ => new(new(100), [], []);
        internal Func<int, string> Account = _ => "synthetic-a";
        internal Func<int, object, Guid, object?> OnCommand = (_, _, _) => throw new InvalidOperationException();
        internal SceneTransaction? Next;
        internal bool JournalGap;
        internal int Attempts;
        internal readonly System.Collections.Concurrent.ConcurrentQueue<object> Commands = new();
        internal readonly TaskCompletionSource<Exception> Fault = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Peer()
        {
            var ports = new TestGamePorts();
            Runtime = new(ports, ports);
            Service = new(Runtime, () => new(ServerConnectionServiceTests.Endpoint, ServerConnectionServiceTests.Key, true),
                _ => Task.FromResult(new ReceiverDependencySnapshot(true, true, true, true, false)), Connect,
                options: new ServerConnectionOptions
                {
                    PollInterval = TimeSpan.FromMilliseconds(20),
                    MinimumBackoff = TimeSpan.FromMilliseconds(50),
                    MaximumBackoff = TimeSpan.FromMilliseconds(100),
                });
        }

        private Task<WebSocket> Connect(Uri _, CancellationToken cancellation)
        {
            var attempt = Interlocked.Increment(ref Attempts);
            var socket = new ClientAuthenticationCoordinatorTests.ScriptedSocket();
            socket.Add(AuthenticationMessageCodec.EncodeAuthorization(new(attempt, 1, attempt, Account(attempt))));
            socket.SendStep = (bytes, token) =>
            {
                try
                {
                    if (!codec.TryDecode(bytes, out var message, out var error))
                    {
                        if (socket.SendCalls == 1) return ValueTask.CompletedTask;
                        throw new InvalidOperationException(error.ToString());
                    }
                    var id = message!.Envelope.MessageId;
                    void Reply(ObjectProtocolMessageType kind, object value)
                    {
                        Assert.True(codec.TryEncode(message.Envelope with { MessageType = kind }, value,
                            out var data, out var failed), failed.ToString());
                        socket.AddFragments(data, 8192);
                    }
                    switch (message.Payload)
                    {
                        case ObjectSnapshotRequest:
                            Reply(ObjectProtocolMessageType.ObjectSnapshotCompleted, new ObjectSnapshotCompletion(id, Snapshot(attempt)));
                            break;
                        case ObjectStreamAcknowledgement ack:
                            acknowledgements.Writer.TryWrite((attempt, ack.AppliedThrough.Value));
                            break;
                        case ObjectEventBatchRequest batch:
                            var after = batch.After;
                            if (JournalGap && attempt == 1)
                                Reply(ObjectProtocolMessageType.ObjectEventBatchCompleted, new ObjectEventBatchCompletion(
                                    id, ObjectEventBatchCompletionStatus.SnapshotRequired, after, new(103), after, 0, false));
                            else if (Next is { } tx)
                            {
                                Next = null;
                                Reply(ObjectProtocolMessageType.SceneTransaction, tx);
                                Reply(ObjectProtocolMessageType.ObjectEventBatchCompleted, new ObjectEventBatchCompletion(
                                    id, ObjectEventBatchCompletionStatus.Advanced, after, tx.Sequence, tx.Sequence, 1, false));
                            }
                            else
                                Reply(ObjectProtocolMessageType.ObjectEventBatchCompleted, new ObjectEventBatchCompletion(
                                    id, ObjectEventBatchCompletionStatus.UpToDate, after, after, after, 0, false));
                            break;
                        default:
                            Commands.Enqueue(message.Payload);
                            var response = OnCommand(attempt, message.Payload, id);
                            if (response is null)
                                socket.ReceiveSteps.Enqueue((_, _) => ValueTask.FromException<ValueWebSocketReceiveResult>(
                                    new WebSocketException()));
                            else
                                Reply(response switch
                                {
                                    PreviewClearCompleted => ObjectProtocolMessageType.PreviewClearCompleted,
                                    RestoreStatusCompleted => ObjectProtocolMessageType.RestoreStatusCompleted,
                                    SceneOperationCompleted => ObjectProtocolMessageType.SceneOperationCompleted,
                                    ObjectRequestRejected => ObjectProtocolMessageType.Rejected,
                                    _ => throw new InvalidOperationException(),
                                }, response);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Fault.TrySetResult(ex);
                    throw;
                }
                return ValueTask.CompletedTask;
            };
            return Task.FromResult<WebSocket>(socket);
        }

        internal async Task Ack(int attempt, long watermark)
        {
            var ack = acknowledgements.Reader.ReadAsync().AsTask();
            if (await Task.WhenAny(ack, Fault.Task).WaitAsync(TimeSpan.FromSeconds(25)) == Fault.Task)
                throw await Fault.Task;
            Assert.Equal((attempt, watermark), await ack);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            if (Fault.Task.IsCompleted) throw await Fault.Task;
        }
    }

    private static SceneLocation Indoor => Row<CommitRestoreRequest>(8).Location;

    [Fact]
    public async Task FreshSnapshotAfterJournalGapAcknowledgesOnlyActualWatermarks()
    {
        await using var peer = new Peer
        {
            JournalGap = true,
            Snapshot = n => n == 1 ? Row<ObjectSnapshotMessage>(0) : new(new(103), Row<SceneTransaction>(15).AddedObjects, []),
        };
        peer.Service.Start();
        await peer.Ack(1, 100);
        await peer.Ack(2, 103);
        Assert.Equal(2, peer.Runtime.Receiver.GetDesiredLocalObjects().Count);
        foreach (var item in Row<SceneTransaction>(15).AddedObjects)
            Assert.Equal(item, peer.Runtime.Receiver.GetDesiredLocalObject(item.ObjectId));
        Assert.Empty(peer.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostRestoreRequiresExplicitSameAccountRetry(bool switched)
    {
        await using var peer = new Peer
        {
            Account = n => switched && n > 1 ? "synthetic-b" : "synthetic-a",
            Snapshot = n => n == 1 ? new(new(101), [], []) : new(new(102), Row<SceneTransaction>(10).AddedObjects, []),
            OnCommand = (n, request, id) => request switch
            {
                GetRestoreStatusRequest when n == 1 => Row<RestoreStatusCompleted>(7) with { RequestId = id },
                GetRestoreStatusRequest => Row<RestoreStatusCompleted>(17) with { RequestId = id, NextOperationSequence = 3 },
                CommitRestoreRequest when n == 1 => null,
                CommitRestoreRequest restore => Row<SceneOperationCompleted>(12) with { RequestId = id, Operation = restore.Operation },
                _ => throw new InvalidOperationException(),
            },
        };
        peer.Service.Start();
        await peer.Ack(1, 101);
        Assert.True((await peer.Scenes.RestoreAsync(Indoor, Row<RestoreStatusCompleted>(7), true)).OutcomeUnknown);
        await peer.Ack(2, 102);
        var first = Assert.Single(peer.Commands.OfType<CommitRestoreRequest>());
        var reply = await peer.Scenes.RetryAsync(Indoor);
        if (switched)
        {
            Assert.True(reply.OutcomeUnknown);
            Assert.Single(peer.Commands.OfType<CommitRestoreRequest>());
            return;
        }
        var replay = Assert.IsType<SceneOperationCompleted>(reply.SceneReply);
        Assert.True(replay.Replayed);
        Assert.Equal(102, replay.Watermark.Value);
        Assert.Equal(first.Operation, replay.Operation);
        Assert.NotEqual(first.RequestId, replay.RequestId);
        Assert.False(peer.Scenes.HasUncertainOperation);
        Assert.Equal(102, peer.Runtime.Receiver.Events.CurrentSequence.Value);
    }

    [Fact]
    public async Task RestartFencesLostImportUntilReview()
    {
        var import = Row<ImportLayoutRequest>(13);
        var restarted = Guid.NewGuid();
        await using var peer = new Peer
        {
            OnCommand = (n, request, id) => request switch
            {
                GetRestoreStatusRequest => Row<RestoreStatusCompleted>(17) with
                {
                    RequestId = id, ServerIncarnation = n == 1 ? import.Operation.ServerIncarnation : restarted,
                    NextOperationSequence = n == 1 ? 3 : 1,
                },
                ImportLayoutRequest => null,
                _ => throw new InvalidOperationException(),
            },
        };
        peer.Service.Start();
        await peer.Ack(1, 100);
        Assert.True((await peer.Scenes.ImportAsync(import.Location, import.Objects, true)).OutcomeUnknown);
        await peer.Ack(2, 100);
        var result = await peer.Scenes.RetryAsync(import.Location);
        Assert.Equal(ProtocolRejectReason.ServerIncarnationChanged, result.RejectReason);
        Assert.True(peer.Scenes.RequiresReview);
        Assert.True((await peer.Scenes.ReconcileAfterReviewAsync(import.Location)).Completed);
        Assert.Single(peer.Commands.OfType<ImportLayoutRequest>());
    }

    [Theory]
    [InlineData(ProtocolRejectReason.PreviewStale, false)]
    [InlineData(ProtocolRejectReason.RequestConflict, true)]
    public async Task ClearRejectionsDoNotAdvanceState(ProtocolRejectReason reason, bool review)
    {
        await using var peer = new Peer
        {
            Snapshot = _ => Row<ObjectSnapshotMessage>(0),
            OnCommand = (_, request, id) => request switch
            {
                PreviewClearRequest => Row<PreviewClearCompleted>(2) with { RequestId = id },
                GetRestoreStatusRequest => Row<RestoreStatusCompleted>(17) with { RequestId = id, NextOperationSequence = 1 },
                CommitClearRequest => new ObjectRequestRejected(id, reason, null),
                _ => throw new InvalidOperationException(),
            },
        };
        peer.Service.Start();
        await peer.Ack(1, 100);
        var preview = Assert.IsType<PreviewClearCompleted>((await peer.Scenes.PreviewAsync(Indoor, true, true)).SceneReply);
        var reply = await peer.Scenes.ClearAsync(Indoor, preview, true);
        Assert.Equal(reason, reply.RejectReason);
        Assert.Equal(review, peer.Scenes.RequiresReview);
        Assert.Equal(100, peer.Runtime.Receiver.Events.CurrentSequence.Value);
        Assert.Equal(4, peer.Runtime.Receiver.GetDesiredLocalObjects().Count);
    }

    [Fact]
    public async Task FullImportClearReclaimAndRestoreStaysOnOriginalSession()
    {
        var original = FullScene();
        var restored = original.Select((item, index) => item with
            { ObjectId = new(new Guid(5000 + index, 0, 0, new byte[8])) }).ToArray();
        var creates = original.Select(item => new FurnitureCreatePayload(item.SceneId, item.FurnitureIdentity,
            item.Position, item.Rotation, item.Location) { Stain = item.Stain }).ToArray();
        var tombstones = original.Select(item => new ObjectTombstone(item.ObjectId, item.Kind, new(2))).ToArray();
        var incarnation = Row<RestoreStatusCompleted>(7).ServerIncarnation;
        var recovery = Row<RestoreStatusCompleted>(7).RecoveryId;
        long sequence = 1;
        var capacity = 0;
        await using var peer = new Peer
        {
            Snapshot = n => n == 1 ? new(new(100), [], []) : new(new(103), restored, []),
        };
        peer.OnCommand = (_, request, id) =>
        {
            SceneOperationCompleted Complete(SceneOperationIdentity op, SceneOperationKind kind,
                int mark, FurnitureState[] additions, ObjectTombstone[] removals)
            {
                Assert.Equal(sequence++, op.Sequence);
                peer.Next = new(new(mark), op.OperationId, additions, removals);
                return new(id, op, kind, new(mark), 4096, 0, kind == SceneOperationKind.Clear ? recovery : null, false);
            }
            switch (request)
            {
                case GetRestoreStatusRequest:
                    return new RestoreStatusCompleted(id, incarnation, sequence, sequence >= 3 ? recovery : null,
                        sequence >= 3 ? 4096 : 0, 0, sequence == 1 ? 4096 : Volatile.Read(ref capacity));
                case ImportLayoutRequest import:
                    Assert.Equal(creates.Length, import.Objects.Count);
                    return Complete(import.Operation, SceneOperationKind.ImportLayout, 101, original, []);
                case PreviewClearRequest:
                    return Row<PreviewClearCompleted>(2) with { RequestId = id, FurnitureCount = 4096, LightCount = 0 };
                case CommitClearRequest clear:
                    return Complete(clear.Operation, SceneOperationKind.Clear, 102, [], tombstones);
                case CommitRestoreRequest restore when sequence == 3:
                    Assert.Equal(sequence++, restore.Operation.Sequence);
                    Volatile.Write(ref capacity, 512);
                    return new ObjectRequestRejected(id, ProtocolRejectReason.ReclamationPending, null);
                case CommitRestoreRequest restore:
                    Assert.Equal(4096, Volatile.Read(ref capacity));
                    return Complete(restore.Operation, SceneOperationKind.Restore, 103, restored, []);
                default:
                    throw new InvalidOperationException();
            }
        };
        peer.Service.Start();
        await peer.Ack(1, 100);
        Assert.True((await peer.Scenes.ImportAsync(Indoor, creates, true)).Completed);
        await peer.Ack(1, 101);
        Assert.Equal(4096, peer.Runtime.Receiver.GetDesiredLocalObjects().Count);
        var preview = Assert.IsType<PreviewClearCompleted>((await peer.Scenes.PreviewAsync(Indoor, true, false)).SceneReply);
        Assert.True((await peer.Scenes.ClearAsync(Indoor, preview, true)).Completed);
        await peer.Ack(1, 102);
        Assert.Empty(peer.Runtime.Receiver.GetDesiredLocalObjects());

        var status = Assert.IsType<RestoreStatusCompleted>((await peer.Scenes.StatusAsync(Indoor)).SceneReply);
        Assert.Equal(0, status.AvailableSlots);
        var result = await peer.Scenes.RestoreAsync(Indoor, status, true);
        Assert.Equal(ProtocolRejectReason.ReclamationPending, result.RejectReason);
        Assert.False(result.Completed);
        Assert.Equal(512, result.RefreshedStatus?.AvailableSlots);
        Assert.Equal(recovery, result.RefreshedStatus?.RecoveryId);
        Assert.False(peer.Scenes.HasUncertainOperation);
        Assert.Equal(ServerCommandStatus.Invalid, (await peer.Scenes.RetryAsync(Indoor)).Status);
        Volatile.Write(ref capacity, 4096);
        var fresh = Assert.IsType<RestoreStatusCompleted>((await peer.Scenes.StatusAsync(Indoor)).SceneReply);
        Assert.Equal(4096, fresh.AvailableSlots);
        Assert.Equal(ServerCommandStatus.Invalid, (await peer.Scenes.RestoreAsync(Indoor, fresh, false)).Status);
        Assert.Single(peer.Commands.OfType<CommitRestoreRequest>());
        Assert.True((await peer.Scenes.RestoreAsync(Indoor, fresh, true)).Completed);
        var mutations = peer.Commands.OfType<CommitRestoreRequest>().ToArray();
        Assert.Equal(2, mutations.Length);
        Assert.NotEqual(mutations[0].Operation.OperationId, mutations[1].Operation.OperationId);
        Assert.Equal(mutations[0].RecoveryId, mutations[1].RecoveryId);
        // A valid restore must be admitted without replacing the session.
        await peer.Ack(1, 103);
        Assert.Equal(4096, peer.Runtime.Receiver.GetDesiredLocalObjects().Count);
        foreach (var item in restored)
            Assert.Equal(item, peer.Runtime.Receiver.GetDesiredLocalObject(item.ObjectId));
        Assert.Equal(1, peer.Attempts);
    }

    [Fact]
    public async Task DeferredSnapshotWorkUsesLatestGenerationAndNeverSpawnsDeletedItem()
    {
        var ports = new TestGamePorts();
        var receiver = new ReceiverActorRuntime(ports, new ReceiverLocalObjectRuntimeTests.RuntimePorts(),
            localObjectRuntime: ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(receiver.TryActivate(session));
        var scene = FullScene()[..256];
        Assert.True(receiver.StageSnapshot(session, new(new(100), scene, [])).Accepted);
        for (var i = 0; i < 10 && receiver.Snapshots.HasPendingFor(session); i++)
            await receiver.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(100, receiver.Events.CurrentSequence.Value);
        // The previous pump ran two workers. Fill their slots before injecting edits.
        receiver.AdmitDeferred(session, 2);
        Assert.Equal(128, receiver.LocalObjectCoordinator!.QueuedCount);
        var latest = scene[^1] with { Revision = new(2), Position = new(101, 5, 202) };
        Assert.True(receiver.AcceptUpdated(session, new(new(101), latest)).Accepted);
        Assert.True(receiver.AcceptDeleted(session, new(new(102),
            new(scene[^2].ObjectId, RscObjectKind.Furniture, new(2)))).Accepted);
        for (var i = 0; i < 160; i++)
            await receiver.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.Equal(255, ports.LocalObjects.Count);
        Assert.Equal(latest, ports.LocalObjects[latest.ObjectId]);
        Assert.False(ports.LocalObjects.ContainsKey(scene[^2].ObjectId));
    }

    [Fact]
    public async Task DisconnectDiscardsStagedOverflowBeforeNextSession()
    {
        var ports = new ReceiverLocalObjectRuntimeTests.RuntimePorts();
        var receiver = new ReceiverActorRuntime(ports, ports, localObjectRuntime: ports);
        var session = new ReceiverSessionKey(1, 1, 1);
        Assert.True(receiver.TryActivate(session));
        Assert.True(receiver.StageSnapshot(session, new(new(100), FullScene()[..256], [])).Accepted);
        for (var i = 0; i < 6; i++)
            await receiver.PumpAsync(session, DateTimeOffset.UtcNow);
        Assert.True(receiver.Snapshots.HasPendingFor(session));
        var cleanup = await receiver.DisconnectAsync(session);
        for (var i = 0; i < 32 && cleanup.HasRemainingOwnership; i++)
            cleanup = await receiver.RetryCleanupAsync(session);
        var next = new ReceiverSessionKey(2, 1, 2);
        Assert.True(receiver.TryActivate(next));
        Assert.True(receiver.StageSnapshot(next, new(new(103), [], [])).Accepted);
        var count = ports.SpawnCalls;
        for (var i = 0; i < 10; i++) await receiver.PumpAsync(next, DateTimeOffset.UtcNow);
        Assert.Equal(count, ports.SpawnCalls);
        Assert.Empty(receiver.GetDesiredLocalObjects());
        Assert.Equal(103, receiver.Events.CurrentSequence.Value);
    }

    [Fact]
    public async Task LostStatusRefreshDoesNotConvertReclamationIntoAnUncertainMutation()
    {
        var reads = 0;
        var writes = 0;
        var client = new SceneOperations(() => new SceneSession(1, "synthetic", new("synthetic-a")),
            (_, request, id, _) =>
            {
                if (request is GetRestoreStatusRequest)
                    return Task.FromResult(++reads == 1
                        ? new ServerCommandResult(ServerCommandStatus.Completed)
                            { SceneReply = Row<RestoreStatusCompleted>(7) with { RequestId = id, AvailableSlots = 0 } }
                        : new ServerCommandResult(ServerCommandStatus.NotConnected) { OutcomeUnknown = true });
                writes++;
                return Task.FromResult(new ServerCommandResult(ServerCommandStatus.Rejected,
                    RejectReason: ProtocolRejectReason.ReclamationPending));
            });
        var rejected = await client.RestoreAsync(Indoor, Row<RestoreStatusCompleted>(7), true);
        Assert.Equal(2, reads);
        Assert.Equal(1, writes);
        Assert.Equal(ProtocolRejectReason.ReclamationPending, rejected.RejectReason);
        Assert.Null(rejected.RefreshedStatus);
        Assert.False(rejected.OutcomeUnknown);
        Assert.False(client.HasUncertainOperation);
    }
}
