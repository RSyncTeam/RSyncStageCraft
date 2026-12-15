using System.Numerics;
using System.Text;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class PanelInteractionTests
{
    private static readonly RscUserId Me = new("alice");
    private static readonly RscUserId Other = new("bob");
    private static ContentHash Hash(string value) => ContentHash.Of(Encoding.UTF8.GetBytes(value));

    private static HumanLookRow Look(string seed, bool published = true, string owner = "alice") =>
        new(new AppearanceBundleSummary(Hash(seed), owner, 50, 50, DateTimeOffset.UnixEpoch, published,
            "Same name", "", ""), AppearanceLimits.HumanPackageFormatVersion, owner == Me.Value);

    private static HumanLookChoice Load(params HumanLookRow[] rows)
    {
        var choice = new HumanLookChoice();
        choice.Observe(Me, 7);
        Assert.True(choice.CompleteLoad(choice.BeginLoad(), Me, rows));
        return choice;
    }

    [Fact]
    public void TheEditorGrowsDownwardAndStaysAtTheSameAnchor()
    {
        var viewport = ScreenRect.Of(new(0, 0), new(1600, 900));
        var placement = new ObjectControlsPlacement();
        var anchor = new Vector2(80, 130);
        placement.BeginDrag(Vector2.Zero);
        placement.EndDrag(anchor);
        foreach (var kind in new[] { RscObjectKind.Furniture, RscObjectKind.Light, RscObjectKind.Human, RscObjectKind.Actor })
        {
            placement.Select(new(Guid.NewGuid()));
            var size = ObjectPanel.Size(kind, 1, viewport.Size);
            Assert.Equal(anchor, placement.Place(new(950, 220), true, viewport, size, false));
            Assert.Equal(anchor, placement.Place(null, true, viewport, size, false));
        }
    }

    [Fact]
    public void GrowingNearTheEdgeKeepsAllControlsOnScreen()
    {
        var viewport = ScreenRect.Of(new(100, 100), new(800, 600));
        var panel = new ObjectControlsPlacement();
        panel.BeginDrag(new(150, 180));
        panel.EndDrag(new(260, 365));
        var pos = panel.Place(null, false, viewport, ObjectPanel.Size(RscObjectKind.Actor, 1, viewport.Size), false);
        Assert.Equal(260, pos.X);
        Assert.Equal(viewport.Max.Y - 468, pos.Y);
    }

    [Theory]
    [InlineData("alice", true)]
    [InlineData("bob", false)]
    public void PlacementFilterUsesIdsEvenForSharedObjects(string owner, bool mine)
    {
        var row = new SceneHereRow(new(Guid.NewGuid()), "Yours", "Furniture", "Shared",
            MainTab.FurnitureAndLights, new(owner));
        var filter = new SceneFilter { Choice = PlacedBy.Me };
        Assert.Equal(mine, filter.Accepts(row, Me));
        filter.Choice = PlacedBy.Others;
        Assert.Equal(!mine, filter.Accepts(row, Me));
        Assert.True(filter.Accepts(row, null));
        Assert.True(filter.Accepts(row with { PlacedBy = default }, Me));
    }

    [Theory]
    [InlineData("raPt", true, true)]
    [InlineData("CREATURE", false, true)]
    [InlineData("wrong", true, false)]
    [InlineData("wrong", false, false)]
    public void RevealClearsOnlyObstructingFilters(string query, bool mine, bool matches)
    {
        var filter = new SceneFilter { Choice = PlacedBy.Me };
        var search = new SceneSearch();
        var otherSearch = new SceneSearch();
        search.Set(query);
        otherSearch.Set("chair");
        var row = new SceneHereRow(new(Guid.NewGuid()), "Grass raptor", SceneHere.ActorKind, "",
            MainTab.Actors, mine ? Me : Other);
        filter.Reveal(row, Me, search);
        Assert.Equal(mine ? PlacedBy.Me : PlacedBy.Everyone, filter.Choice);
        Assert.Equal(matches ? query : "", search.Query);
        Assert.True(filter.Accepts(row, Me) && SceneFilter.Matches(row, search));
        Assert.Equal("chair", otherSearch.Query);
    }

    [Fact]
    public void LightDetailsRemainDistinctWithoutTheColourSwatch()
    {
        var light = new LightState(new(Guid.NewGuid()), new(1), Me, null, LightIdentity.Point,
            new(0, 0, 0), LightLimits.UnitScale) { Range = 4, Intensity = 2 };
        Assert.Contains("4 y range", PanelWidgets.LightDetail(light, null));
        Assert.Contains("6", PanelWidgets.LightDetail(light, 6));
        Assert.Contains("Brightness 2", PanelWidgets.LightTooltip(light));
        Assert.NotEqual(PanelWidgets.LightDetail(light, null), PanelWidgets.LightDetail(light with { Range = 6 }, null));
    }

    [Fact]
    public void LiteralNamesAndSurrogatesSurviveTruncation()
    {
        Assert.Equal("##name", PanelWidgets.Shorten("##name", 10));
        Assert.Equal("A…", PanelWidgets.Shorten("A\U0001F600B", 2));
        Assert.Equal("A\U0001F600…", PanelWidgets.Shorten("A\U0001F600B", 3));
    }

    [Fact]
    public void ExpiryOnlyAppliesToRoutineFeedback()
    {
        var saved = ActionFeedback.Create("Placed", true, 400)!;
        Assert.True(saved.Visible(5399));
        Assert.False(saved.Visible(5400));
        Assert.True(ActionFeedback.Create("Unconfirmed", false, 0)!.Visible(long.MaxValue));
        Assert.Null(ActionFeedback.Create(null, true, 0));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 500)]
    [InlineData(1, -1)]
    public void UnavailableUsageIsNotShownAsEmpty(long used, long cap) =>
        Assert.Null(PanelWidgets.Fraction(used, cap));

    [Fact]
    public void UsageFractionsDoNotMixBudgets()
    {
        const long gib = 1L << 30;
        Assert.Equal(.5f, PanelWidgets.Fraction(10 * gib, 20 * gib));
        Assert.Equal(1f, PanelWidgets.Fraction(10 * gib, 10 * gib));
        Assert.Equal(1f, PanelWidgets.Fraction(21 * gib, 20 * gib));
        Assert.Equal(0f, PanelWidgets.Fraction(0, 20 * gib));
    }

    [Theory]
    [InlineData(ServerConnectionState.NotConfigured, false, true)]
    [InlineData(ServerConnectionState.SignInRefused, false, true)]
    [InlineData(ServerConnectionState.SyncReady, false, false)]
    [InlineData(ServerConnectionState.Disabled, true, true)]
    public void CredentialEditorAppearsWhenSetupIsRequired(ServerConnectionState state, bool mismatch, bool expected) =>
        Assert.Equal(expected, PluginNavigation.NeedsConnectionEditor(state, mismatch));

    [Fact]
    public void EmptyPublishedListIsDistinctFromLoadingFailureAndSignIn()
    {
        Assert.Equal(HumanLookSelection.NotSignedIn, HumanActorsSection.PickerPrompt(null, false, null, false, 0));
        Assert.Contains("Loading", HumanActorsSection.PickerPrompt(Me, true, null, false, 0));
        Assert.Contains("Refresh", HumanActorsSection.PickerPrompt(Me, false, null, false, 0));
        Assert.Contains("No published", HumanActorsSection.PickerPrompt(Me, false, null, true, 0));
        Assert.Equal("Failed", HumanActorsSection.PickerPrompt(Me, false, "Failed", true, 3));
        Assert.Null(HumanActorsSection.PickerPrompt(Me, false, null, true, 3));
    }

    [Fact]
    public void FailedRefreshBlocksPlacementUntilEitherTabSuppliesANewerSnapshot()
    {
        var row = Look("reload");
        var choice = Load(row);
        choice.Choose(row.Bundle.BundleId);
        var stale = choice.BeginLoad();
        Assert.True(choice.RefuseLoad(choice.BeginLoad(), "Read failed"));
        Assert.Equal("Read failed", choice.LoadError(Me));
        Assert.Null(choice.Chosen(Me));
        Assert.False(choice.CompleteLoad(stale, Me, [row]));
        var delayedFailure = choice.BeginLoad();
        Assert.True(choice.CompleteLoad(choice.BeginLoad(), Me, [row]));
        Assert.False(choice.RefuseLoad(delayedFailure, "Too late"));
        Assert.Null(choice.LoadError(Me));
        Assert.Equal(row, choice.Chosen(Me));
    }

    [Fact]
    public void UploadShortcutRequiresOnePublishedMatchInTheDisplayedCatalogue()
    {
        var row = Look("sent").Bundle;
        var receipt = new LookHandoff(row.BundleId, Me, 7);
        Assert.True(AppearanceWindow.PublishedHere(receipt, [Look("another").Bundle, row]));
        Assert.False(AppearanceWindow.PublishedHere(receipt, [Look("another").Bundle]));
        Assert.False(AppearanceWindow.PublishedHere(receipt, [row, row]));
        Assert.False(AppearanceWindow.PublishedHere(receipt, [Look("sent", false).Bundle]));
        Assert.False(AppearanceWindow.PublishedHere(receipt, [Look("sent", owner: "bob").Bundle]));
    }

    [Fact]
    public void TwoIdenticallyNamedLooksNavigateByTheExactConfirmedIdentity()
    {
        var a = Look("first");
        var b = Look("second");
        var choice = Load(a, b);
        choice.Choose(a.Bundle.BundleId);
        var nav = new MainWindowNavigation(_ => throw new InvalidOperationException("Unexpected selection"))
            { HumanPlacement = false };
        var receipt = LookHandoff.FromUpload(new(HumanLookUploadPublishStatus.Ready, b.Bundle.BundleId, false, "same"), Me, 7)!;
        Assert.True(receipt.Open(choice, Me, 7, nav));
        Assert.Equal(MainTab.Actors, nav.Requested);
        Assert.True(nav.HumanPlacement);
        Assert.Equal(b.Bundle.BundleId, choice.Chosen(Me)!.Bundle.BundleId);
    }

    [Theory]
    [InlineData(HumanLookUploadPublishStatus.NotUploaded)]
    [InlineData(HumanLookUploadPublishStatus.UploadUncertain)]
    [InlineData(HumanLookUploadPublishStatus.NotPublished)]
    [InlineData(HumanLookUploadPublishStatus.PublishRejected)]
    [InlineData(HumanLookUploadPublishStatus.PublishUnknown)]
    [InlineData(HumanLookUploadPublishStatus.PublishedNotChosen)]
    [InlineData(HumanLookUploadPublishStatus.Obsolete)]
    public void AResultLineCannotAuthorizeAHandoff(HumanLookUploadPublishStatus status) =>
        Assert.Null(LookHandoff.FromUpload(new(status, Hash("x"), true, "Ready in Actors"), Me, 7));

    [Fact]
    public void InvalidAndAmbiguousRowsNeverSelectASubstitute()
    {
        var chosen = Look("expected");
        var another = Look("other");
        var receipt = new LookHandoff(chosen.Bundle.BundleId, Me, 7);
        var nav = new MainWindowNavigation(_ => { }) { HumanPlacement = false };
        foreach (var invalid in new[]
                 {
                     Load(chosen, chosen, another), Load(another), Load(Look("expected", false), another),
                     Load(Look("expected", owner: "bob"), another), Load(chosen with { FormatVersion = null }, another),
                 })
        {
            invalid.Choose(another.Bundle.BundleId);
            Assert.False(receipt.Open(invalid, Me, 7, nav));
            Assert.Equal(another, invalid.Chosen(Me));
        }
        Assert.Null(nav.Requested);
        Assert.False(nav.HumanPlacement);
    }

    [Fact]
    public void SwitchingAccountOrSessionInvalidatesBothTheHandoffAndLateReads()
    {
        var row = Look("published");
        var choice = Load(row);
        var ticket = choice.BeginLoad();
        choice.Choose(row.Bundle.BundleId);
        var receipt = new LookHandoff(row.Bundle.BundleId, Me, 7);
        Assert.Null(receipt.Resolve(choice, Other, 7));
        Assert.Null(receipt.Resolve(choice, Me, 8));
        Assert.Null(receipt.Resolve(choice, null, 0));
        Assert.False(choice.Observe(Me, 7));
        Assert.True(choice.Observe(Other, 8));
        Assert.False(choice.CompleteLoad(ticket, Me, [row]));
        Assert.Empty(choice.Rows);
        Assert.Null(choice.Chosen(Me));
        Assert.Null(receipt.Resolve(choice, Me, 7));
    }

    [Fact]
    public void HiddenCopiesCannotBeManagedAndClearingSearchDoesNotRearmDelete()
    {
        var saved = new AppearanceDebugEntry("Requiem", 2, true, "abc123");
        var server = Look("server").Bundle;
        var deletion = new LookDeletion();
        deletion.Arm(saved.ShortId);
        Assert.True(deletion.ArmedFor(saved.ShortId));
        deletion.Observe(HumanLookControls.VisibleChoice([], saved.ShortId)?.ShortId);
        deletion.Observe(HumanLookControls.VisibleChoice([saved], saved.ShortId)?.ShortId);
        Assert.False(deletion.ArmedFor(saved.ShortId));
        deletion.Arm(server.BundleId.Value);
        deletion.Observe(AppearanceWindow.VisibleBundle([], server.BundleId)?.BundleId.Value);
        deletion.Observe(AppearanceWindow.VisibleBundle([server], server.BundleId)?.BundleId.Value);
        Assert.False(deletion.ArmedFor(server.BundleId.Value));
        Assert.Null(HumanLookControls.VisibleChoice([saved, saved], saved.ShortId));
        Assert.Null(AppearanceWindow.VisibleBundle([server, server], server.BundleId));
        deletion.Arm("");
        Assert.False(deletion.ArmedFor(""));
    }
}
