using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class E4AcceptanceTests
{
    [Fact]
    public void LayoutPlayerRequiresValidSameLocationCoordinates()
    {
        var location = new SceneLocation(100, null);
        var player = new Adapters.PlayerPose(new(2, 3, 4), 0, location);
        Assert.Equal(player.Position, SceneToolsPanel.LayoutPlayer(player, location));
        Assert.Null(SceneToolsPanel.LayoutPlayer(null, location));
        Assert.Null(SceneToolsPanel.LayoutPlayer(player, new(101, null)));
        Assert.Null(SceneToolsPanel.LayoutPlayer(player with { Scene = null }, location));
        Assert.Null(SceneToolsPanel.LayoutPlayer(player with { Position = new(float.NaN, 0, 0) }, location));
        Assert.Null(SceneToolsPanel.LayoutPlayer(player with { Position = new(0, 0, 100001) }, location));
    }

    [Theory]
    [InlineData(ServerConnectionState.SyncReady, 1, 1, true, "Ready")]
    [InlineData(ServerConnectionState.Syncing, 1, 1, true, "CatchingUp")]
    [InlineData(ServerConnectionState.Syncing, 0, 0, true, "Invalid")]
    [InlineData(ServerConnectionState.SyncReady, 1, 2, true, "Invalid")]
    [InlineData(ServerConnectionState.Syncing, 1, 1, false, "Invalid")]
    [InlineData(ServerConnectionState.SyncReady, 1, 1, false, "Invalid")]
    [InlineData(ServerConnectionState.Unreachable, 1, 1, true, "Invalid")]
    public void OnlyTheCurrentReadySceneAdmitsActions(ServerConnectionState state, int prior, int now,
        bool same, string expected)
    {
        var here = new SceneLocation(100, null);
        Assert.Equal(expected, SceneToolsPanel.CheckAccess(prior, now, here,
            same ? here : new SceneLocation(101, null), state).ToString());
    }

    [Fact]
    public void RelativePlacementRequiresExplicitSelectionAwayFromSource()
    {
        var source = new SceneLocation(100, null);
        var destination = new SceneLocation(101, null);
        Assert.True(SceneToolsPanel.CanPreview(source, source, false));
        Assert.False(SceneToolsPanel.CanPreview(source, destination, false));
        Assert.True(SceneToolsPanel.CanPreview(source, destination, true));
    }

    [Fact]
    public void HiddenStatusIncludingReconciliationCannotArmRestoreButKeepsMutationReceipts()
    {
        Assert.False(SceneToolsPanel.ShowReply(true, default(RestoreStatusCompleted)));
        Assert.False(SceneToolsPanel.ShowReply(true, default(PreviewClearCompleted)));
        Assert.True(SceneToolsPanel.ShowReply(false, default(RestoreStatusCompleted)));
        Assert.True(SceneToolsPanel.ShowReply(false, default(PreviewClearCompleted)));
        Assert.True(SceneToolsPanel.ShowReply(true, default(SceneOperationCompleted)));
    }
}
