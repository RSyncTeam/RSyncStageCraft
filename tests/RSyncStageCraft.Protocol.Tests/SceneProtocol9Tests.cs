using System.Text;
using System.Text.Json.Nodes;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class SceneProtocol9Tests
{
    [Fact]
    public void OnlyVersionElevenAcceptsSceneRequests()
    {
        Assert.Equal(11, ProtocolConstants.CurrentVersion);
        var codec = new ObjectControlMessageCodec();
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectControlMessageCodec(protocolVersion: 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectControlMessageCodec(protocolVersion: 9));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectControlMessageCodec(protocolVersion: 10));
        Assert.Equal(5, Core.Scenes.SceneFormat.CurrentVersion);
    }

    private static Guid G(int n) => Guid.Parse($"00000000-0000-4000-8000-{n:D12}");
    private static readonly SceneLocation A = new(100, new HousingLocation(1, 1, 1, 0, 1));
    private static readonly SceneLocation B = new(100, new HousingLocation(1, 1, 31, 0, 2));
    private static readonly SceneLocation C = new(101, new HousingLocation(1, 1, 0, 0, 1));
    private static readonly RscSceneId Indoor = new(Guid.Parse("9241008c-d4d4-8af6-901d-c6632842bd51"));
    private static readonly RscSceneId Destination = new(Guid.Parse("4b4d6a41-6d72-80f8-a4ad-b24673a9f6b0"));
    private static readonly RscUserId Alice = new("synthetic-a");
    private static readonly RscUserId Bob = new("synthetic-b");
    private static readonly FurnitureState Chair = new(new(G(101)), new(3), Alice, Indoor,
        "furniture:indoor:1001", new(10, 2, 20), new(0, 0, 0, 1)) { Location = A, Stain = 42 };
    private static readonly LightState Lamp = new(new(G(102)), new(2), Alice, Indoor, LightIdentity.Point,
        new(12, 5, 20), LightLimits.UnitScale) { Location = A, Color = new(.25f, .5f, 1), Intensity = 4, Range = 12 };

    internal static IEnumerable<ObjectControlMessage> Frames()
    {
        static ObjectControlMessage Frame(int n, ObjectProtocolMessageType type, object payload) =>
            new(new(11, type, G(n), 1, 1, 1), payload);
        var clear = new SceneOperationIdentity(G(1), G(20), 1);
        var restore = new SceneOperationIdentity(G(1), G(21), 2);
        var import = new SceneOperationIdentity(G(1), G(22), 3);
        var moved = Chair with { ObjectId = new(G(109)), Revision = new(1), SceneId = Destination, Location = B,
            Position = new(100, 10, 200), Rotation = new(0, .70710677f, 0, .70710677f) };
        var movedLight = Lamp with { ObjectId = new(G(110)), Revision = new(1), SceneId = Destination, Location = B,
            Position = new(100, 13, 198) };
        yield return Frame(300, ObjectProtocolMessageType.ObjectSnapshot, new ObjectSnapshotMessage(new(100),
            [Chair, Lamp, Chair with { ObjectId = new(G(103)), Revision = new(1), CreatorId = Bob,
                FurnitureIdentity = "furniture:indoor:1002", Position = new(15, 2, 20), Stain = 0 },
             new ActorState(new(G(104)), new(1), Bob, Indoor, 1, new(18, 2, 20), 0, 1, ActorControlState.Default) { Location = A },
             new HumanActorState(new(G(105)), new(1), Bob, Indoor, new string('a', 64), new(20, 2, 20), 0,
                HumanWeaponVisibility.AsSavedLook) { Location = A }],
            [new(new(G(106)), RscObjectKind.Furniture, new(2))]));
        yield return Frame(201, ObjectProtocolMessageType.PreviewClear, new PreviewClearRequest(G(201), A, true, true));
        yield return Frame(201, ObjectProtocolMessageType.PreviewClearCompleted,
            new PreviewClearCompleted(G(201), G(1), G(10), 1, 1, false, 60));
        yield return Frame(202, ObjectProtocolMessageType.CommitClear, new CommitClearRequest(G(202), clear, A, G(10), true));
        yield return Frame(202, ObjectProtocolMessageType.SceneOperationCompleted,
            new SceneOperationCompleted(G(202), clear, SceneOperationKind.Clear, new(101), 1, 1, G(11), false));
        yield return Frame(301, ObjectProtocolMessageType.SceneTransaction, new SceneTransaction(new(101), G(20), [],
            [new(Chair.ObjectId, Chair.Kind, new(4)), new(Lamp.ObjectId, Lamp.Kind, new(3))]));
        yield return Frame(203, ObjectProtocolMessageType.GetRestoreStatus, new GetRestoreStatusRequest(G(203), A));
        yield return Frame(203, ObjectProtocolMessageType.RestoreStatusCompleted,
            new RestoreStatusCompleted(G(203), G(1), 2, G(11), 1, 1, 4090));
        foreach (var n in new[] { 204, 205 })
        {
            yield return Frame(n, ObjectProtocolMessageType.CommitRestore, new CommitRestoreRequest(G(n), restore, A, G(11), true));
            yield return Frame(n, ObjectProtocolMessageType.SceneOperationCompleted,
                new SceneOperationCompleted(G(n), restore, SceneOperationKind.Restore, new(102), 1, 1, null, n == 205));
            if (n == 204)
                yield return Frame(302, ObjectProtocolMessageType.SceneTransaction, new SceneTransaction(new(102), G(21),
                    [Chair with { ObjectId = new(G(107)), Revision = new(1) },
                     Lamp with { ObjectId = new(G(108)), Revision = new(1) }], []));
        }
        yield return Frame(206, ObjectProtocolMessageType.ImportLayout, new ImportLayoutRequest(G(206), import, B, true,
            [new FurnitureCreatePayload(Destination, moved.FurnitureIdentity, moved.Position, moved.Rotation, B) { Stain = 42 },
             new LightCreatePayload(Destination, LightIdentity.Point, movedLight.Position, LightLimits.UnitScale, B)
                { Color = Lamp.Color, Intensity = 4, Range = 12 }]));
        yield return Frame(206, ObjectProtocolMessageType.SceneOperationCompleted,
            new SceneOperationCompleted(G(206), import, SceneOperationKind.ImportLayout, new(103), 1, 1, null, false));
        yield return Frame(303, ObjectProtocolMessageType.SceneTransaction,
            new SceneTransaction(new(103), G(22), [moved, movedLight], []));
        yield return Frame(207, ObjectProtocolMessageType.RestoreStatusCompleted,
            new RestoreStatusCompleted(G(207), G(2), 1, null, 0, 0, 4086));
        yield return Frame(208, ObjectProtocolMessageType.PreviewClear, new PreviewClearRequest(G(208), B, true, false));
        yield return Frame(208, ObjectProtocolMessageType.PreviewClearCompleted,
            new PreviewClearCompleted(G(208), G(1), G(13), 1, 0, true, 60));
        var id = 400;
        foreach (var reason in Enum.GetValues<ProtocolRejectReason>().Where(reason => reason >= ProtocolRejectReason.PreviewExpired))
        {
            id++;
            yield return Frame(id, ObjectProtocolMessageType.Rejected, new ObjectRequestRejected(G(id), reason, null));
        }
    }

    [Fact]
    public void EverySceneFrameMatchesPinnedWireAndRoundTrips()
    {
        var codec = new ObjectControlMessageCodec();
        var rows = new List<string>();
        foreach (var frame in Frames())
        {
            Assert.True(codec.TryEncode(frame.Envelope, frame.Payload, out var bytes, out var error), $"{frame.Envelope.MessageType} {error}");
            Assert.True(codec.TryDecode(bytes, out var decoded, out error), $"{frame.Envelope.MessageType} {error}");
            Assert.Equal(frame.Envelope, decoded.Envelope);
            Assert.Equal(frame.Payload.GetType(), decoded.Payload.GetType());
            Assert.True(codec.TryEncode(decoded.Envelope, decoded.Payload, out var second, out _));
            Assert.Equal(bytes, second);
            rows.Add(Encoding.UTF8.GetString(bytes));
        }
        Assert.Equal(34, rows.Count);
        var data = Encoding.UTF8.GetBytes(string.Join('\n', rows));
        var folder = Protocol8GoldenFixtures.Folder();
        if (Environment.GetEnvironmentVariable(Protocol8GoldenFixtures.EmitVariable) is { Length: > 0 } target)
        {
            folder = target;
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "scene-operations.jsonl"), data);
        }
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(folder, "scene-operations.jsonl")));
    }

    [Fact]
    public void EveryRequestAndReplyRequiresTransportCorrelationAndExplicitFields()
    {
        var codec = new ObjectControlMessageCodec();
        foreach (var frame in Frames().Where(f => f.Payload is not (SceneTransaction or ObjectSnapshotMessage)))
        {
            Assert.False(codec.TryEncode(frame.Envelope with { MessageId = G(999) }, frame.Payload, out _, out _));
            Assert.True(codec.TryEncode(frame.Envelope, frame.Payload, out var data, out _));
            var root = JsonNode.Parse(data)!;
            var payload = root["payload"]!.AsObject();
            foreach (var key in payload.Select(pair => pair.Key).ToArray())
            {
                var copy = root.DeepClone();
                Assert.True(copy["payload"]!.AsObject().Remove(key));
                Assert.False(codec.TryDecode(Encoding.UTF8.GetBytes(copy.ToJsonString()), out _, out _), key);
            }
            payload["requestId"] = G(999);
            Assert.False(codec.TryDecode(Encoding.UTF8.GetBytes(root.ToJsonString()), out _, out _));
        }
    }

    [Theory]
    [InlineData(9, "operationKind", "Restore")]
    [InlineData(9, "operationKind", "restore, restore")]
    [InlineData(9, "operationKind", "unknown")]
    [InlineData(9, "operationKind", "1")]
    [InlineData(1, "Location", "bad")]
    [InlineData(3, "confirmed", "false")]
    public void RejectMalformedScenePayloads(int index, string key, string value)
    {
        var codec = new ObjectControlMessageCodec();
        var frame = Frames().ElementAt(index);
        Assert.True(codec.TryEncode(frame.Envelope, frame.Payload, out var bytes, out _));
        var json = JsonNode.Parse(bytes)!;
        json["payload"]![key] = value;
        Assert.False(codec.TryDecode(Encoding.UTF8.GetBytes(json.ToJsonString()), out _, out _));
    }

    [Fact]
    public void NoZeroIdentityOrImplicitConfirmation()
    {
        var valid = (CommitClearRequest)Frames().ElementAt(3).Payload;
        Assert.False((valid with { Confirmed = false }).IsValid);
        Assert.False((valid with { PreviewId = Guid.Empty }).IsValid);
        Assert.False((valid with { Operation = valid.Operation with { Sequence = 0 } }).IsValid);
        Assert.False((valid with { Operation = valid.Operation with { OperationId = Guid.Empty } }).IsValid);
        Assert.False((valid with { Operation = valid.Operation with { ServerIncarnation = Guid.Empty } }).IsValid);
        Assert.False(new PreviewClearRequest(G(1), A, false, false).IsValid);
        Assert.False(new CommitRestoreRequest(G(2), valid.Operation, A, G(11), false).IsValid);
        Assert.False(new GetRestoreStatusRequest(G(4), default).IsValid);
    }

    [Fact]
    public void CountsAndRecoveryAreConsistent()
    {
        var status = (RestoreStatusCompleted)Frames().ElementAt(7).Payload;
        Assert.False((status with { RecoveryId = null }).IsValid);
        Assert.False((status with { RecoveryId = Guid.Empty }).IsValid);
        Assert.False((status with { NextOperationSequence = 0 }).IsValid);
        Assert.False((status with { AvailableSlots = 4097 }).IsValid);
        Assert.False((status with { FurnitureCount = int.MaxValue }).IsValid);
        Assert.False((status with { LightCount = -1 }).IsValid);
        Assert.True((status with { AvailableSlots = 0 }).IsValid);
        var clear = (SceneOperationCompleted)Frames().ElementAt(4).Payload;
        Assert.False((clear with { RecoveryId = null }).IsValid);
        Assert.False((clear with { OperationKind = SceneOperationKind.ImportLayout }).IsValid);
        Assert.False((clear with { Watermark = default }).IsValid);
        Assert.False((clear with { OperationKind = (SceneOperationKind)99 }).IsValid);
        var preview = (PreviewClearCompleted)Frames().ElementAt(2).Payload;
        Assert.False((preview with { ExpiresInSeconds = 61 }).IsValid);
        Assert.False((preview with { FurnitureCount = 0, LightCount = 0 }).IsValid);
    }

    [Fact]
    public void ImportIsBoundedAndOwnsItsCopy()
    {
        var import = (ImportLayoutRequest)Frames().ElementAt(13).Payload;
        var items = import.Objects.ToArray();
        Assert.True((import with { Objects = items }).TryNormalize(out var frozen));
        items[0] = new ActorCreatePayload(Destination, 1, new(1, 2, 3), 0, 1, B);
        Assert.False((import with { Objects = items }).IsValid);
        Assert.IsType<FurnitureCreatePayload>(frozen.Objects[0]);
        Assert.False((import with { Confirmed = false }).IsValid);
        Assert.False((import with { Objects = [] }).IsValid);
        Assert.False((import with { Location = C }).IsValid);
        var item = (FurnitureCreatePayload)import.Objects[0];
        Assert.False((import with { Objects = [item, item with { SceneId = Indoor }] }).IsValid);
        Assert.False((import with { Objects = [item with { Position = new(float.NaN, 0, 0) }] }).IsValid);
        Assert.False((import with { Objects = [item with { Rotation = default }] }).IsValid);
        Assert.True((import with { Objects = Enumerable.Repeat(item, 4096).ToArray() }).IsValid);
        Assert.False((import with { Objects = Enumerable.Repeat(item, 4097).ToArray() }).IsValid);
        var outdoor = new RscSceneId(Guid.Parse("793fdd5b-b6f5-8cea-9d6b-e145255f91f4"));
        Assert.True((import with { Location = C, Objects = [item with { Location = C, SceneId = outdoor }] }).IsValid);
    }

    [Fact]
    public void RejectMixedDuplicateInvalidAndUnrelatedTransactions()
    {
        var clear = (SceneTransaction)Frames().ElementAt(5).Payload;
        var restore = (SceneTransaction)Frames().ElementAt(10).Payload;
        var first = (FurnitureState)restore.AddedObjects[0];
        var second = (LightState)restore.AddedObjects[1];
        Assert.False((clear with { Tombstones = [] }).IsValid);
        Assert.False((clear with { Tombstones = [clear.Tombstones[0], clear.Tombstones[0]] }).IsValid);
        Assert.False((clear with { Tombstones = [new(first.ObjectId, RscObjectKind.Human, new(2))] }).IsValid);
        Assert.False((clear with { AddedObjects = restore.AddedObjects }).IsValid);
        Assert.False((restore with { AddedObjects = [first, first] }).IsValid);
        Assert.False((restore with { AddedObjects = [first, second with { CreatorId = Bob }] }).IsValid);
        Assert.False((restore with { AddedObjects = [first, second with { Location = B }] }).IsValid);
        Assert.False((restore with { AddedObjects = [Chair] }).IsValid);
        Assert.False((restore with { AddedObjects = [null!] }).IsValid);
        Assert.False((restore with { TransactionId = Guid.Empty }).IsValid);
        Assert.False((restore with { Sequence = default }).IsValid);
    }

    [Fact]
    public void HistoricalVersionEightControlFramesAreRejected()
    {
        var folder = Path.Combine(Protocol8GoldenFixtures.Folder(), "..", "protocol-8", "valid");
        var files = Directory.GetFiles(folder, "*.json").Where(f => !Path.GetFileName(f).StartsWith("manifest-")).ToArray();
        Assert.Equal(21, files.Length);
        foreach (var file in files)
        {
            Assert.False(new ObjectControlMessageCodec().TryDecode(File.ReadAllBytes(file), out _, out var error));
            Assert.Equal(ObjectControlCodecError.InvalidEnvelope, error);
        }
    }
}
