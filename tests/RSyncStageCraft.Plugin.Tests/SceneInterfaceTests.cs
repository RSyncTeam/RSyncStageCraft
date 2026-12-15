using System.Numerics;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class SceneInterfaceTests
{
    private static readonly RscObjectId Actor = new(Guid.NewGuid());
    private static readonly FurnitureCatalogRow Chair = new(FurnitureSource.Outdoor, 15157, 136, "Strandstuhl");
    private static readonly FurnitureCatalogRow Table = new(FurnitureSource.Indoor, 27, 4, "Tea table");
    private static readonly ScreenRect Screen = ScreenRect.Of(new(50, 100), new(1024, 768));

    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public void PanelFollowsScaleAndFitsSmallerViewports(float scale)
    {
        foreach (var (kind, height) in new[]
        {
            (RscObjectKind.Furniture, 312), (RscObjectKind.Light, 396),
            (RscObjectKind.Human, 372), (RscObjectKind.Actor, 468),
        })
        {
            Assert.Equal(new Vector2(408, height) * scale, ObjectPanel.Size(kind, scale, new(2560, 1440)));
            Assert.Equal(new Vector2(400, 300), ObjectPanel.Size(kind, scale, new(400, 300)));
        }
    }

    [Fact]
    public void EachListHasItsOwnPartialCaseInsensitiveQuery()
    {
        var actors = new SceneSearch();
        var furnishings = new SceneSearch();
        actors.Set("  RaPt  ");
        Assert.True(actors.Matches("grass raptor"));
        Assert.False(actors.Matches("Bob"));
        Assert.False(furnishings.Active);
        furnishings.Set("lig");
        Assert.True(furnishings.Matches("Sun", "Light"));
        Assert.False(furnishings.Matches("Wooden stool"));
        Assert.True(actors.Changed);
        actors.Set("rapt");
        Assert.False(actors.Changed);
        actors.Clear();
        Assert.True(actors.Changed);
        Assert.False(actors.Active);
        Assert.True(actors.Matches("Bob"));
        Assert.True(furnishings.Active);
    }

    [Fact]
    public void AnEmptySceneAndNoMatchesAreDifferent()
    {
        var search = new SceneSearch();
        search.Set("  ");
        Assert.False(search.Active);
        Assert.Equal("No actors here.", SceneSearch.Empty(0, "No actors here."));
        Assert.StartsWith("No matches", SceneSearch.Empty(3, "No actors here."));
    }

    [Fact]
    public void DefaultPreviewUsesGameIdentityEvenOnAnotherLanguage()
    {
        var indoors = Chair with { Source = FurnitureSource.Indoor };
        Assert.Equal(Chair, FurnitureWindow.DefaultPreview(new([indoors, Chair])));
        Assert.Null(FurnitureWindow.DefaultPreview(new([indoors, Table])));
        Assert.Null(FurnitureWindow.DefaultPreview(new([Chair, Chair with { ModelKey = 6 }])));
    }

    [Fact]
    public void FilteringAndDismissingThePickerCannotReplaceThePreview()
    {
        var catalog = new FurnitureCatalog([Chair, Table]);
        var browser = new FurnitureCatalogBrowser(catalog);
        Assert.True(browser.Select(FurnitureWindow.DefaultPreview(catalog)));
        browser.SetFilter("Tea", FurnitureSourceFilter.Indoor);
        Assert.Equal(Table, Assert.Single(browser.Rows));
        Assert.Equal(Chair, browser.Selected);
        browser.SetFilter("", FurnitureSourceFilter.All);
        Assert.Equal(Chair, browser.Selected);
        Assert.True(browser.Select(Table));
        Assert.False(browser.Select(Table with { ModelKey = 400 }));
        Assert.Equal(Table, browser.Selected);
    }

    [Theory]
    [InlineData(HumanHostStatusKind.Waiting, "Queued")]
    [InlineData(HumanHostStatusKind.Preparing, "Preparing...")]
    [InlineData(HumanHostStatusKind.Confirming, "Applying look...")]
    [InlineData(HumanHostStatusKind.Visible, null)]
    [InlineData(HumanHostStatusKind.Removed, null)]
    [InlineData(HumanHostStatusKind.Stopped, null)]
    public void LabelsEndWhenTheActorIsVisibleOrHasStopped(HumanHostStatusKind kind, string? expected)
    {
        var label = ActorLoadLabel.For(new(Actor, kind, "private detail"));
        Assert.Equal(expected, label?.Text);
        Assert.Null(label?.Fraction);
    }

    [Fact]
    public void MissingOrRefusedActorsNeverShowLoadProgress()
    {
        Assert.Null(ActorLoadLabel.For(null));
        Assert.Null(ActorLoadLabel.For(new(Actor, HumanHostStatusKind.Waiting, "unsupported", Refused: true)));
        var queued = new HumanQueuePosition(HumanQueueKind.Slot, 2, 5);
        Assert.Equal("Queued 2/5", ActorLoadLabel.For(new(Actor, HumanHostStatusKind.Waiting, null, Queue: queued))?.Text);
    }

    [Fact]
    public void TransferProgressDoesNotImplyThatTheActorIsReady()
    {
        var download = new HumanDownloadStatus(AppearanceDownloadStage.Downloading, 2, 4, 1, 1, 50, 0);
        var status = new HumanHostObjectStatus(Actor, HumanHostStatusKind.Preparing, null, download);
        Assert.Equal(0.375f, ActorLoadLabel.For(status)?.Fraction);
        Assert.Null(ActorLoadLabel.For(status with { Download = download with { FileCount = 0 } })?.Fraction);
        var done = status with { Download = download with { Stage = AppearanceDownloadStage.Done, Finished = 4 } };
        Assert.Equal("Preparing...", ActorLoadLabel.For(done)?.Text);
        Assert.Null(ActorLoadLabel.For(done)?.Fraction);
    }

    [Fact]
    public void LabelsRespectViewportOffsetsEdgesAndOtherActors()
    {
        var size = new Vector2(150, 28);
        var anchor = Screen.Center;
        var first = ActorLoadLabel.Place(anchor, Screen, size, 8, [])!.Value;
        var other = ActorLoadLabel.Place(anchor, Screen, size, 8, [first])!.Value;
        Assert.True(first.Max.Y < anchor.Y);
        Assert.True(other.Min.Y > anchor.Y);
        var topLeft = ActorLoadLabel.Place(Screen.Min, Screen, size, 8, [])!.Value;
        Assert.True(Screen.Contains(topLeft.Min) && Screen.Contains(topLeft.Max));
        Assert.Null(ActorLoadLabel.Place(Screen.Min - Vector2.One, Screen, size, 8, []));
        Assert.Null(ActorLoadLabel.Place(anchor, Screen, Screen.Size * 2, 8, []));
        Assert.Null(ActorLoadLabel.Place(new(float.NaN, 0), Screen, size, 8, []));
    }

    private static int Bit(PlayerEvent kind) => 1 << (int)kind;

    [Fact]
    public void ConnectionStateChangesNotifyOnceEvenAcrossLongDrawIntervals()
    {
        var notices = new PlayerNotices();
        notices.Observe(ServerConnectionState.SyncReady, 0, 0, false);
        Assert.Equal(Bit(PlayerEvent.Ready), notices.Take(0));
        notices.Observe(ServerConnectionState.SyncReady, 0, 0, false);
        Assert.Equal(0, notices.Take(8000));
        notices.Observe(ServerConnectionState.Syncing, 0, 0, false);
        notices.Observe(ServerConnectionState.SyncReady, 0, 0, false);
        Assert.Equal(0, notices.Take(8500));
        notices.Observe(ServerConnectionState.SignInRefused, 0, 0, true);
        Assert.Equal(Bit(PlayerEvent.SignIn) | Bit(PlayerEvent.Storage), notices.Take(9000));
        notices.Observe(ServerConnectionState.SignInRefused, 0, 0, true);
        Assert.Equal(0, notices.Take(20000));
    }

    [Fact]
    public void WorkerEventsAreCoalescedAndRearmAfterTheDisplayInterval()
    {
        var notices = new PlayerNotices();
        Parallel.For(0, 100, _ => notices.Post(PlayerEvent.Scene));
        Assert.Equal(Bit(PlayerEvent.Scene), notices.Take(10));
        notices.Post(PlayerEvent.Scene);
        notices.Post(PlayerEvent.Appearance);
        Assert.Equal(Bit(PlayerEvent.Appearance), notices.Take(6009));
        notices.Post(PlayerEvent.Scene);
        Assert.Equal(Bit(PlayerEvent.Scene), notices.Take(6010));
    }

    [Fact]
    public void RefusalsHavePriorityAndNeverExposeDiagnosticText()
    {
        var state = new AppearanceDebugState();
        var notices = new PlayerNotices();
        state.Record("RSC upload refused: test-secret");
        notices.Observe(ServerConnectionState.Disabled, state.ProblemVersion, 1, false);
        Assert.Equal(Bit(PlayerEvent.Appearance), notices.Take(0));
        state.Record("routine progress");
        state.Record("place (Actors) refused: already handled by the editor");
        notices.Observe(ServerConnectionState.Disabled, state.ProblemVersion, 1, false);
        Assert.Equal(0, notices.Take(8000));
        notices.Observe(ServerConnectionState.Disabled, state.ProblemVersion, 2, false);
        Assert.Equal(Bit(PlayerEvent.Upload), notices.Take(9000));
        foreach (var kind in Enum.GetValues<PlayerEvent>())
        {
            Assert.DoesNotContain("test-secret", PlayerNotices.Text(kind));
            Assert.DoesNotContain("\\", PlayerNotices.Text(kind));
        }
    }

    [Fact]
    public void TemporaryRetriesAreQuietAndResolvedFailuresRearm()
    {
        var notices = new PlayerNotices();
        var item = new FurnitureUnsupportedReport(Actor, "model", null, "private detail", 1, LocalObjectReportKind.Retrying);
        notices.ObserveObjects([item], null);
        Assert.Equal(0, notices.Take(0));
        notices.ObserveObjects([item with { Kind = LocalObjectReportKind.Failed }], null);
        Assert.Equal(Bit(PlayerEvent.Hidden), notices.Take(1));
        notices.ObserveObjects([item with { Kind = LocalObjectReportKind.Failed }], null);
        Assert.Equal(0, notices.Take(7000));
        notices.ObserveObjects([], null);
        notices.ObserveObjects([], new([new(Actor, HumanHostStatusKind.Stopped, null)]));
        Assert.Equal(Bit(PlayerEvent.Hidden), notices.Take(8000));
    }

    [Fact]
    public void UnconfirmedCommandsKeepTheirObjectContextWithoutAssumingFailure()
    {
        var result = new ServerCommandResult(ServerCommandStatus.NotConnected) { OutcomeUnknown = true };
        var issue = SceneCommandIssue.For(result, Actor)!;
        Assert.Equal(Actor, issue.Target);
        Assert.Equal(PlayerEvent.Unconfirmed, issue.Event);
        Assert.Contains("before trying again", issue.Text);
        Assert.Equal(PlayerEvent.Unconfirmed, SceneCommandIssue.For(null, Actor)!.Event);
        Assert.Null(SceneCommandIssue.For(new(ServerCommandStatus.Cancelled), Actor));
        Assert.Equal(UiText.NotConnected, SceneCommandIssue.For(result with { OutcomeUnknown = false }, Actor)!.Text);
    }

    [Theory]
    [InlineData(AppearanceTransferStatus.ConnectionInterrupted)]
    [InlineData(AppearanceTransferStatus.TimedOut)]
    [InlineData(AppearanceTransferStatus.InvalidResponse)]
    [InlineData(AppearanceTransferStatus.ServerError)]
    [InlineData(AppearanceTransferStatus.Cancelled)]
    public void UnconfirmedAppearanceEditsAskForARefreshFirst(AppearanceTransferStatus status)
    {
        var text = AppearanceWindow.TransferFeedback(new(status), "Try again.");
        Assert.Contains("Refresh Shared looks", text);
        Assert.DoesNotContain("Try again.", text);
        Assert.Equal("Uploaded.", AppearanceWindow.TransferFeedback(AppearanceTransferResult.Success, "Uploaded."));
    }
}
