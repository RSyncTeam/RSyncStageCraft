using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The multi-human host's admission in object-id order
/// against the one client ledger, the lasting blocks, and the per-pipeline
/// status. Plain values only.
/// </summary>
public sealed class HumanSharedAdmissionTests
{
    private static RscObjectId Id(int value) => new(new Guid($"00000000-0000-0000-0000-{value:D12}"));

    private static RscObjectId[] Ids(int count, int from = 1) => Enumerable.Range(from, count).Select(Id).ToArray();

    private static readonly HashSet<RscObjectId> None = [];

    [Fact]
    public void TwentyHumansAreAdmittedInObjectIdOrderAndTheTwentyFirstWaits()
    {
        var desired = Ids(21).OrderByDescending(id => id.Value).ToArray();
        var plan = HumanSharedAdmission.Decide(desired, None, None, null, creaturePlaces: 0, humanPlaces: 0);
        Assert.Equal(Ids(20), plan.Admit);
        Assert.Equal(new Dictionary<RscObjectId, string> { [Id(21)] = HumanCoexistence.SceneFull }, plan.Waiting);
        Assert.Empty(plan.Refuse);
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(10, 10)]
    [InlineData(19, 1)]
    [InlineData(20, 0)]
    public void AnyMixFillsTheTwentyPlacesAndNoMore(int creatures, int admitted)
    {
        var plan = HumanSharedAdmission.Decide(Ids(25), None, None, null, creatures, humanPlaces: 0);
        Assert.Equal(Ids(admitted), plan.Admit);
        Assert.Equal(25 - admitted, plan.Waiting.Count);
        Assert.All(plan.Waiting.Values, why => Assert.Equal(HumanCoexistence.SceneFull, why));
    }

    [Fact]
    public void FollowedAndRefusedHumansAreNotConsideredAndKeepTheirPlaces()
    {
        // Five already followed hold five places; one refused is skipped; the rest are admitted in order up to the limit.
        var followed = Ids(5).ToHashSet();
        var refused = new HashSet<RscObjectId> { Id(6) };
        var plan = HumanSharedAdmission.Decide(Ids(30), followed, refused, null, creaturePlaces: 0, humanPlaces: 5);
        Assert.Equal(Ids(15, from: 7), plan.Admit);
        Assert.Equal(Ids(9, from: 22), plan.Waiting.Keys.OrderBy(id => id.Value));
        Assert.DoesNotContain(Id(6), plan.Waiting.Keys);
    }

    [Fact]
    public void UnresolvedPlacesStayReservedAndNoLaterHumanJumpsAhead()
    {
        // 18 places taken (creatures and unresolved human objects): two more humans fit, in object-id order.
        var plan = HumanSharedAdmission.Decide([Id(3), Id(1), Id(2)], None, None, null, creaturePlaces: 15, humanPlaces: 3);
        Assert.Equal([Id(1), Id(2)], plan.Admit);
        Assert.Equal([Id(3)], plan.Waiting.Keys);
        // An unusable count waits.
        Assert.Empty(HumanSharedAdmission.Decide([Id(1)], None, None, null, creaturePlaces: -1, humanPlaces: 0).Admit);
    }

    [Fact]
    public void AHumanBeingRedrawnTakesItsPlaceBackBeforeAWaitingHumanWithALowerId()
    {
        // Protocol 8: 19 places held (creatures and followed humans); human 9 left for a new weapon setting and human 2,
        // shared later, waits. The one free place is 9's: it is taken back first, and 2 keeps waiting.
        var redrawing = new HashSet<RscObjectId> { Id(9) };
        var plan = HumanSharedAdmission.Decide([Id(9), Id(2)], None, None, null, creaturePlaces: 6, humanPlaces: 13, redrawing);
        Assert.Equal([Id(9)], plan.Admit);
        Assert.Equal([Id(2)], plan.Waiting.Keys);
        // Without a redraw, object-id order is unchanged.
        Assert.Equal([Id(2)], HumanSharedAdmission.Decide([Id(9), Id(2)], None, None, null, creaturePlaces: 6, humanPlaces: 13).Admit);
        // A redraw never exceeds the limit: with no free place it waits too.
        var full = HumanSharedAdmission.Decide([Id(9), Id(2)], None, None, null, creaturePlaces: 6, humanPlaces: 14, redrawing);
        Assert.Empty(full.Admit);
        Assert.Equal(2, full.Waiting.Count);
        // A block refuses a redraw like any new human.
        Assert.Equal([Id(9)], HumanSharedAdmission.Decide([Id(9)], None, None, "blocked", 0, 0, redrawing).Refuse.Keys);
    }

    [Fact]
    public void ALastingBlockRefusesEveryNewHumanAndLeavesTheFollowedOnesAlone()
    {
        const string held = "3 hold(s) are retained after an unconfirmed cleanup; no new shared human until unload";
        var followed = new HashSet<RscObjectId> { Id(1) };
        var plan = HumanSharedAdmission.Decide(Ids(4), followed, None, held, creaturePlaces: 0, humanPlaces: 1);
        Assert.Empty(plan.Admit);
        Assert.Empty(plan.Waiting);
        Assert.Equal(Ids(3, from: 2), plan.Refuse.Keys.OrderBy(id => id.Value));
        Assert.All(plan.Refuse.Values, why => Assert.Equal(held, why));
    }

    [Fact]
    public void EachPipelineReportsItsOwnStatusAndAStopOnlyForItsOwnHuman()
    {
        var pipelines = new Dictionary<RscObjectId, HumanPipelineStatus>
        {
            [Id(1)] = new(true, HumanActorPhase.Visible, null),
            [Id(2)] = new(true, HumanActorPhase.Settling, "phase 2: the skeleton differs"),
            [Id(3)] = new(false, HumanActorPhase.None, null),
            [Id(4)] = new(true, HumanActorPhase.Dressing, null),
        };
        var waiting = new Dictionary<RscObjectId, string> { [Id(6)] = HumanCoexistence.SceneFull };
        var refused = new Dictionary<RscObjectId, string> { [Id(5)] = HumanHostStatus.StoppedPrefix + "glamourer: the state did not read back" };
        var snapshot = HumanHostStatus.Build(new HumanHostStatusInputs(Ids(7), null, null, null, false, HumanActorPhase.None, refused,
            new Dictionary<RscObjectId, string>(), null, false, Pipelines: pipelines, Waiting: waiting));
        Assert.Equal(HumanHostStatusKind.Visible, snapshot.Find(Id(1))!.Kind);
        Assert.Equal(new HumanHostObjectStatus(Id(2), HumanHostStatusKind.Stopped, "phase 2: the skeleton differs"), snapshot.Find(Id(2)));
        Assert.Equal(HumanHostStatusKind.Preparing, snapshot.Find(Id(3))!.Kind);
        Assert.Equal(HumanHostStatusKind.Confirming, snapshot.Find(Id(4))!.Kind);
        Assert.Equal(new HumanHostObjectStatus(Id(5), HumanHostStatusKind.Stopped, "glamourer: the state did not read back"), snapshot.Find(Id(5)));
        Assert.Equal(new HumanHostObjectStatus(Id(6), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull), snapshot.Find(Id(6)));
        Assert.Equal(new HumanHostObjectStatus(Id(7), HumanHostStatusKind.Waiting, HumanHostStatus.AboutToPrepare), snapshot.Find(Id(7)));
        // No other human is described as waiting behind the first.
        Assert.DoesNotContain(snapshot.Objects, status => status.Reason == HumanHostStatus.AnotherFirst);
    }

    [Fact]
    public void AScenesExitReportsTheDrawnHumansRemovedAndTheRestWaiting()
    {
        var removed = new Dictionary<RscObjectId, string> { [Id(1)] = "GPose is active" };
        var snapshot = HumanHostStatus.Build(new HumanHostStatusInputs(Ids(2), "GPose is active", null, null, false, HumanActorPhase.None,
            new Dictionary<RscObjectId, string>(), removed, null, false, Pipelines: new Dictionary<RscObjectId, HumanPipelineStatus>()));
        Assert.Equal(HumanHostStatusKind.Removed, snapshot.Find(Id(1))!.Kind);
        Assert.Equal(new HumanHostObjectStatus(Id(2), HumanHostStatusKind.Waiting, "GPose is active"), snapshot.Find(Id(2)));
    }

    // ---------------- The host's queues, never its reason text ----------------

    [Fact]
    public void TheWaitingOrderListsTheRedrawnHumanFirstThenObjectIdOrder()
    {
        // Twenty places are held; humans 21 to 23 wait, and 23 is being redrawn, so it is considered first.
        var redrawing = new HashSet<RscObjectId> { Id(23) };
        var plan = HumanSharedAdmission.Decide(Ids(3, 21).OrderByDescending(id => id.Value).ToArray(), None, None, null, creaturePlaces: 0, humanPlaces: 20, redrawing);
        Assert.Empty(plan.Admit);
        Assert.Equal(new[] { Id(23), Id(21), Id(22) }, plan.WaitingOrder);
        Assert.Equal(plan.Waiting.Keys.OrderBy(id => id.Value), plan.WaitingOrder.OrderBy(id => id.Value));
    }

    [Fact]
    public void ARefusedOrBlockedHumanIsNeverInTheWaitingOrder()
    {
        var refused = new HashSet<RscObjectId> { Id(2) };
        var full = HumanSharedAdmission.Decide(Ids(3), None, refused, null, creaturePlaces: 20, humanPlaces: 0);
        Assert.Equal(new[] { Id(1), Id(3) }, full.WaitingOrder);
        var blocked = HumanSharedAdmission.Decide(Ids(3), None, None, "the scene is blocked", creaturePlaces: 20, humanPlaces: 0);
        Assert.Empty(blocked.WaitingOrder);
        Assert.Equal(3, blocked.Refuse.Count);
    }

    private static HumanHostStatusSnapshot Queued(IReadOnlyDictionary<RscObjectId, HumanPipelineStatus> pipelines,
        IReadOnlyDictionary<RscObjectId, string> refused, IReadOnlyDictionary<RscObjectId, string> waiting,
        IReadOnlyDictionary<RscObjectId, HumanQueuePosition> queues, int count) =>
        HumanHostStatus.Build(new HumanHostStatusInputs(Ids(count), null, null, null, false, HumanActorPhase.None, refused,
            new Dictionary<RscObjectId, string>(), null, false, Pipelines: pipelines, Waiting: waiting, Queues: queues));

    [Fact]
    public void AQueuePositionIsCarriedOnlyForAWaitingHumanThatIsNotRefused()
    {
        var pipelines = new Dictionary<RscObjectId, HumanPipelineStatus>
        {
            [Id(1)] = new(true, HumanActorPhase.Visible, null),
            [Id(2)] = new(false, HumanActorPhase.None, null, AwaitingPreparation: true),
        };
        var refused = new Dictionary<RscObjectId, string> { [Id(3)] = "the bundle could not be fetched (ServiceUnavailable)" };
        var waiting = new Dictionary<RscObjectId, string> { [Id(4)] = HumanCoexistence.SceneFull };
        // The host never queues a refused or a visible human; even if a map said so, the status would not carry it.
        var queues = new Dictionary<RscObjectId, HumanQueuePosition>
        {
            [Id(1)] = new(HumanQueueKind.Slot, 1, 9),
            [Id(2)] = new(HumanQueueKind.Slot, 1, 1),
            [Id(3)] = new(HumanQueueKind.Place, 1, 9),
            [Id(4)] = new(HumanQueueKind.Place, 1, 1),
        };
        var snapshot = Queued(pipelines, refused, waiting, queues, 5);
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Visible, null), snapshot.Find(Id(1)));
        Assert.Equal(new HumanHostObjectStatus(Id(2), HumanHostStatusKind.Waiting, HumanHostStatus.WaitingForPreparation,
            Queue: new HumanQueuePosition(HumanQueueKind.Slot, 1, 1)), snapshot.Find(Id(2)));
        Assert.Equal(new HumanHostObjectStatus(Id(3), HumanHostStatusKind.Waiting, "the bundle could not be fetched (ServiceUnavailable)", Refused: true),
            snapshot.Find(Id(3)));
        Assert.Equal(new HumanHostObjectStatus(Id(4), HumanHostStatusKind.Waiting, HumanCoexistence.SceneFull,
            Queue: new HumanQueuePosition(HumanQueueKind.Place, 1, 1)), snapshot.Find(Id(4)));
        // Not in a queue the host reported (for example an unreadable scene count): no position at all.
        Assert.Equal(new HumanHostObjectStatus(Id(5), HumanHostStatusKind.Waiting, HumanHostStatus.AboutToPrepare), snapshot.Find(Id(5)));

        Assert.Null(HumanHostStatus.Short(snapshot.Find(Id(1))));
        Assert.Equal("queued (download) 1/1", HumanHostStatus.Short(snapshot.Find(Id(2))));
        Assert.Equal("not drawn", HumanHostStatus.Short(snapshot.Find(Id(3))));
        Assert.Equal("queued (place) 1/1", HumanHostStatus.Short(snapshot.Find(Id(4))));
        Assert.Equal("waiting", HumanHostStatus.Short(snapshot.Find(Id(5))));
        Assert.Equal("waiting", HumanHostStatus.Short(null));

        Assert.Equal($"Waiting: {HumanHostStatus.WaitingForPreparation.TrimEnd('.')}. 1 of 1 admitted and waiting for a preparation slot.",
            HumanHostStatus.Notice(snapshot.Find(Id(2))));
        Assert.Equal("Not drawn: the bundle could not be fetched (ServiceUnavailable).", HumanHostStatus.Notice(snapshot.Find(Id(3))));
        Assert.Equal($"Waiting: {HumanCoexistence.SceneFull.TrimEnd('.')}. 1 of 1 waiting for an actor place.", HumanHostStatus.Notice(snapshot.Find(Id(4))));
    }

    [Fact]
    public void AStoppedRefusalIsReportedStoppedAndNeverQueued()
    {
        var refused = new Dictionary<RscObjectId, string> { [Id(1)] = HumanHostStatus.StoppedPrefix + "phase 2: the skeleton differs" };
        var queues = new Dictionary<RscObjectId, HumanQueuePosition> { [Id(1)] = new(HumanQueueKind.Place, 1, 1) };
        var snapshot = Queued(new Dictionary<RscObjectId, HumanPipelineStatus>(), refused, new Dictionary<RscObjectId, string>(), queues, 1);
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Stopped, "phase 2: the skeleton differs"), snapshot.Find(Id(1)));
        Assert.Equal("stopped", HumanHostStatus.Short(snapshot.Find(Id(1))));
    }

    [Fact]
    public void APreparingHumanCarriesItsRoundedDownloadAndASnapshotChangesOnlyWhenTheRoundedFiguresDo()
    {
        HumanHostStatusSnapshot Of(AppearanceDownloadProgress? progress) => Queued(new Dictionary<RscObjectId, HumanPipelineStatus>
        {
            [Id(1)] = new(false, HumanActorPhase.None, null, Download: progress is null ? null : HumanDownloadStatus.Of(progress)),
        }, new Dictionary<RscObjectId, string>(), new Dictionary<RscObjectId, string>(), new Dictionary<RscObjectId, HumanQueuePosition>(), 1);

        var none = Of(null);
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Preparing, null), none.Find(Id(1)));
        Assert.Equal("preparing", HumanHostStatus.Short(none.Find(Id(1))));
        Assert.Equal("Preparing: fetching and checking the look (nothing is drawn yet).", HumanHostStatus.Notice(none.Find(Id(1))));

        var half = Of(new AppearanceDownloadProgress(AppearanceDownloadStage.Downloading, 2, 4, 1, 1, ReceivedBytes: 500, TotalBytes: 1000));
        Assert.Equal(new HumanHostObjectStatus(Id(1), HumanHostStatusKind.Preparing, null,
            Download: new HumanDownloadStatus(AppearanceDownloadStage.Downloading, 2, 4, 1, 1, 50, 0)), half.Find(Id(1)));
        Assert.Equal("downloading 2/4", HumanHostStatus.Short(half.Find(Id(1))));
        Assert.Equal("Preparing: Downloading the look: file 2 of 4 (50 % of this file); 1 file(s) already cached.", HumanHostStatus.Notice(half.Find(Id(1))));
        // A chunk below a whole percent publishes nothing new; a whole percent does.
        Assert.True(half.Same(Of(new AppearanceDownloadProgress(AppearanceDownloadStage.Downloading, 2, 4, 1, 1, ReceivedBytes: 505, TotalBytes: 1000))));
        Assert.False(half.Same(Of(new AppearanceDownloadProgress(AppearanceDownloadStage.Downloading, 2, 4, 1, 1, ReceivedBytes: 510, TotalBytes: 1000))));
        Assert.False(half.Same(none));
    }

    [Fact]
    public void TheDownloadStatusRoundsAndDescribesEachStage()
    {
        const long MiB = 1024 * 1024;
        var manifest = HumanDownloadStatus.Of(new AppearanceDownloadProgress(AppearanceDownloadStage.ReadingManifest, 0, 0, 0, 0));
        Assert.Null(manifest.Fraction);
        Assert.Equal("preparing", manifest.Short);
        Assert.Equal("Fetching the look's file list (nothing is drawn yet).", manifest.Full);

        var checking = HumanDownloadStatus.Of(new AppearanceDownloadProgress(AppearanceDownloadStage.Checking, 3, 4, 2, 2));
        Assert.Equal(0.5, checking.Fraction);
        Assert.Equal("cached, checking 3/4", checking.Short);
        Assert.Equal("Checking file 3 of 4; 2 file(s) already cached.", checking.Full);
        Assert.Equal("Download: file 3 of 4, 2 cached", checking.BarLabel);

        var declared = HumanDownloadStatus.Of(new AppearanceDownloadProgress(AppearanceDownloadStage.Downloading, 2, 4, 1, 0, ReceivedBytes: 999, TotalBytes: 1000));
        Assert.Equal(99, declared.FilePercent);
        Assert.Equal((1 + 0.99) / 4, declared.Fraction!.Value, 10);
        Assert.Equal("Download: file 2 of 4", declared.BarLabel);

        // No declared length: no part of the file is counted, and the received size is shown in tenths of a MiB.
        var undeclared = HumanDownloadStatus.Of(new AppearanceDownloadProgress(AppearanceDownloadStage.Downloading, 2, 4, 1, 1, ReceivedBytes: 3 * MiB + MiB / 2));
        Assert.Null(undeclared.FilePercent);
        Assert.Equal(35, undeclared.ReceivedTenthsMiB);
        Assert.Equal(0.25, undeclared.Fraction);
        Assert.Equal("Download: file 2 of 4, 1 cached, 3.5 MiB received", undeclared.BarLabel);
        Assert.Equal("Downloading the look: file 2 of 4; 1 file(s) already cached.", undeclared.Full);

        // A received file being verified counts whole, so the bar never drops back when verification starts.
        var verifying = HumanDownloadStatus.Of(new AppearanceDownloadProgress(AppearanceDownloadStage.Verifying, 2, 4, 1, 0, ReceivedBytes: 1000, TotalBytes: 1000));
        Assert.Equal(0.5, verifying.Fraction);
        Assert.Equal("checking 2/4", verifying.Short);

        var done = HumanDownloadStatus.Of(new AppearanceDownloadProgress(AppearanceDownloadStage.Done, 4, 4, 4, 4));
        Assert.Equal(1, done.Fraction);
        Assert.Equal("Downloaded 4 of 4 files, 4 cached", done.BarLabel);
        Assert.Equal("All 4 files were already cached. Checking the look and preparing it (nothing is drawn yet).", done.Full);
        Assert.DoesNotContain("Ready", done.BarLabel, StringComparison.Ordinal);
        Assert.DoesNotContain("Ready", done.Full, StringComparison.Ordinal);
    }
}
