using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;

namespace RSyncStageCraft.Tests;

public sealed class ScenePerformanceTests
{
    private readonly ReceiverSessionKey session = new(1, 1, 1);
    private readonly ReceiverApplyAuthority authority = new();
    private readonly DesiredLocalObjectStore store;
    private readonly FurnitureState item = new(new(Guid.NewGuid()), new(1), new("a"), TestLocations.SharedScene,
        "furniture:indoor:6000", new(1, 2, 3), new(0, 0, 0, 1)) { Location = TestLocations.Default };

    public ScenePerformanceTests()
    {
        Assert.True(authority.TryActivate(session));
        store = new DesiredLocalObjectStore(authority);
        store.Advance(session, item, "one");
    }

    [Fact]
    public void StableSceneReusesReadOnlyViewAndRejectsStaleUpdates()
    {
        var view = store.GetSessionStates(session);
        Assert.Same(item, Assert.Single(view));
        Assert.Throws<NotSupportedException>(() => ((IList<AuthoritativeObjectState>)view).Clear());
        store.Advance(session, item with { Stain = 2 }, "conflict");
        Assert.Same(view, store.GetSessionStates(session));
        Assert.Same(item, store.GetDisplayState(session, item.ObjectId));
        Assert.Null(store.GetDisplayState(session, new(Guid.NewGuid())));
    }

    [Theory]
    [InlineData("one")]
    [InlineData("two")]
    public void RevisionAndValueChangesReplaceViewWithoutMutatingEarlierReads(string fingerprint)
    {
        var view = store.GetSessionStates(session);
        var next = item with { Revision = new(2), Stain = (byte)(fingerprint == "one" ? 0 : 4) };
        store.Advance(session, next, fingerprint);
        Assert.Equal(item, Assert.Single(view));
        Assert.Equal(next, Assert.Single(store.GetSessionStates(session)));
        Assert.Equal(next, store.GetDisplayState(session, item.ObjectId));
    }

    [Fact]
    public void AddDeleteAndSessionCleanupRefreshTheView()
    {
        var first = store.GetSessionStates(session);
        var second = item with { ObjectId = new(Guid.NewGuid()) };
        store.Advance(session, second, "two");
        Assert.Equal(2, store.GetSessionStates(session).Count);
        store.AdvanceRemoval(session, new(item.ObjectId, item.Kind, new(2)));
        Assert.Null(store.GetDisplayState(session, item.ObjectId));
        Assert.Equal(second, Assert.Single(store.GetSessionStates(session)));
        store.RemoveSession(session, 10);
        Assert.Empty(store.GetSessionStates(session));
        Assert.Equal(item, Assert.Single(first));
    }

    [Fact]
    public void ReplacementSessionCannotSeeEarlierObjectsEvenWithReusedId()
    {
        var first = store.GetSessionStates(session);
        Assert.True(authority.Invalidate(session));
        var next = new ReceiverSessionKey(2, 2, 2);
        Assert.True(authority.TryActivate(next));
        Assert.Empty(store.GetSessionStates(next));
        Assert.Null(store.GetDisplayState(next, item.ObjectId));
        var replacement = item with { Stain = 3 };
        store.Advance(next, replacement, "two");
        Assert.Equal(replacement, Assert.Single(store.GetSessionStates(next)));
        Assert.Empty(store.GetSessionStates(session));
        Assert.Null(store.GetDisplayState(session, item.ObjectId));
        Assert.Equal(item, Assert.Single(first));
    }

    [Fact]
    public void SnapshotCommitRefreshesListsAndLookupTogether()
    {
        var first = store.GetSessionStates(session);
        var next = item with { Revision = new(2), Stain = 3 };
        store.ApplySnapshot(session, [new(next, "two")], []);
        Assert.Equal(item, Assert.Single(first));
        Assert.Equal(next, Assert.Single(store.GetSessionStates(session)));
        Assert.Equal(next, store.GetDisplayState(session, item.ObjectId));
        store.ApplySnapshot(session, [], [new(item.ObjectId, item.Kind, new(3))]);
        Assert.Empty(store.GetSessionStates(session));
        Assert.Null(store.GetDisplayState(session, item.ObjectId));
    }
}
