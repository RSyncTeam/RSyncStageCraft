using RSyncStageCraft.Core.Authentication;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class SceneProtocol9CorrelationTests
{
    [Theory]
    [InlineData(ClientControlRequestKind.CommitClear, SceneOperationKind.Clear)]
    [InlineData(ClientControlRequestKind.CommitRestore, SceneOperationKind.Restore)]
    [InlineData(ClientControlRequestKind.ImportLayout, SceneOperationKind.ImportLayout)]
    public void OnlyTheRetainedOperationCanComplete(ClientControlRequestKind kind, SceneOperationKind expected)
    {
        var f = new ClientControlResponseCorrelationTests.Fixture();
        var op = new SceneOperationIdentity(Guid.NewGuid(), Guid.NewGuid(), 1);
        var receipt = f.Registry.Register(Guid.NewGuid(), kind, null, sceneOperation: op).Receipt!;
        var result = new SceneOperationCompleted(receipt.RequestId, op, expected, new(101), 1, 1,
            expected == SceneOperationKind.Clear ? Guid.NewGuid() : null, false);
        ClientControlResponseResult Receive(SceneOperationCompleted value) => f.Receive(receipt,
            f.Message(receipt, ObjectProtocolMessageType.SceneOperationCompleted, value));
        Assert.False(Receive(result with { Operation = op with { Sequence = 2 } }).Completed);
        Assert.False(Receive(result with { Operation = op with { ServerIncarnation = Guid.NewGuid() } }).Completed);
        Assert.False(Receive(result with { Operation = op with { OperationId = Guid.NewGuid() } }).Completed);
        Assert.False(Receive(result with { RequestId = Guid.NewGuid() }).Completed);
        Assert.False(Receive(result with { OperationKind = expected == SceneOperationKind.ImportLayout
            ? SceneOperationKind.Restore : SceneOperationKind.ImportLayout, RecoveryId = null }).Completed);
        Assert.True(Receive(result).Completed);
        Assert.False(Receive(result).Completed);
    }

    [Fact]
    public void PreviewAndStatusAreNotInterchangeable()
    {
        var f = new ClientControlResponseCorrelationTests.Fixture();
        foreach (var kind in new[] { ClientControlRequestKind.PreviewClear, ClientControlRequestKind.GetRestoreStatus })
        {
            var r = f.Register(kind);
            var preview = f.Message(r, ObjectProtocolMessageType.PreviewClearCompleted,
                new PreviewClearCompleted(r.RequestId, Guid.NewGuid(), Guid.NewGuid(), 1, 0, false, 60));
            var status = f.Message(r, ObjectProtocolMessageType.RestoreStatusCompleted,
                new RestoreStatusCompleted(r.RequestId, Guid.NewGuid(), 1, null, 0, 0, 4096));
            var isPreview = kind == ClientControlRequestKind.PreviewClear;
            Assert.False(f.Receive(r, isPreview ? status : preview).Completed);
            Assert.True(f.Receive(r, isPreview ? preview : status).Completed);
        }
    }

    [Fact]
    public void TransactionCountsAsOneOrderedEventWithTheBatchRequestId()
    {
        var f = new ClientControlResponseCorrelationTests.Fixture();
        var batch = f.Register(ClientControlRequestKind.Events, 100, 1);
        var tx = new SceneTransaction(new(101), Guid.NewGuid(), [],
            [new(new(Guid.NewGuid()), RscObjectKind.Furniture, new(4)), new(new(Guid.NewGuid()), RscObjectKind.Light, new(3))]);
        var message = f.Message(batch, ObjectProtocolMessageType.SceneTransaction, tx);
        Assert.Equal(ClientControlResponseStatus.EnvelopeMismatch,
            f.Receive(batch, message with { Envelope = message.Envelope with { MessageId = tx.TransactionId } }).Status);
        Assert.Equal(ClientControlResponseStatus.EventObserved, f.Receive(batch, message).Status);
        Assert.True(f.Receive(batch, f.Completion(batch, 101, 101, 1, false)).Completed);
    }

    [Theory]
    [InlineData(100, 1, 1, "9241008c-d4d4-8af6-901d-c6632842bd51")]
    [InlineData(100, 31, 2, "4b4d6a41-6d72-80f8-a4ad-b24673a9f6b0")]
    [InlineData(101, 0, 1, "793fdd5b-b6f5-8cea-9d6b-e145255f91f4")]
    public void SceneIdsMatchServerFixtures(int territory, int plot, int division, string expected)
    {
        var place = new SceneLocation((uint)territory, new HousingLocation(1, 1, (ushort)plot, 0, (byte)division));
        Assert.Equal(new RscSceneId(Guid.Parse(expected)), LocationScenes.SceneFor(place));
    }
}
