using System.Numerics;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class ObjectRowActionTests
{
    private static readonly RscUserId Me = new("me");
    private static readonly RscUserId Other = new("other");
    private static readonly SceneLocation Here = TestLocations.Default;
    private static readonly SceneLocation Elsewhere = new(Here.TerritoryId + 1, null);
    private static readonly HistoryOffer Both = new(true, true);

    private static AuthoritativeObjectState Object(RscObjectKind kind, RscUserId owner)
    {
        RscObjectId id = new(Guid.NewGuid());
        var scene = LocationScenes.SceneFor(Here);
        Vector3State position = new(2, 3, 4);
        return kind switch
        {
            RscObjectKind.Light => new LightState(id, new(4), owner, scene, LightIdentity.Point,
                position, LightLimits.UnitScale) { Location = Here, Range = 5, Intensity = 3 },
            RscObjectKind.Furniture => new FurnitureState(id, new(4), owner, scene,
                "furniture:indoor:6000", position, new(0, 0, 0, 1)) { Location = Here, Stain = 12 },
            RscObjectKind.Actor => new ActorState(id, new(4), owner, scene, 1234,
                position, 1.5f, 1.2f, ActorControlState.Default) { Location = Here },
            RscObjectKind.Human => new HumanActorState(id, new(4), owner, scene, new string('a', 64),
                position, 1, HumanWeaponVisibility.Hidden),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static RowTarget Target(AuthoritativeObjectState state) => new(state, "Same name", Here, Me, 7, 2);

    [Theory]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData(" sNoW ", true)]
    [InlineData("w Whi", true)]
    [InlineData("12", true)]
    [InlineData("#12", true)]
    [InlineData("1", false)]
    [InlineData("#", false)]
    [InlineData("256", false)]
    [InlineData("-12", false)]
    [InlineData("blue", false)]
    public void DyeSearchMatchesNameOrExactId(string query, bool expected)
    {
        var entry = new FurnitureStainEntry(12, "Snow White", 0xf0f0f0, default);
        Assert.Equal(expected, FurnitureWindow.MatchesDye(entry, query));
    }

    [Fact]
    public void SearchDoesNotInventOrReorderStainsAndClearRestoresThePalette()
    {
        var palette = new FurnitureStainPalette([
            new(12, "Dye", 1, default, 2), new(18, "Dye", 2, default, 1), new(0, "Default", 0, default)]);
        var filter = new SceneSearch();
        IEnumerable<byte> Matches() => palette.Entries
            .Where(dye => FurnitureWindow.MatchesDye(dye, filter.Query)).Select(dye => dye.Id);
        filter.Set("DYE");
        Assert.Equal(new byte[] { 18, 12 }, Matches());
        filter.Set("#12");
        Assert.Equal((byte)12, Assert.Single(Matches()));
        filter.Set("0");
        Assert.Empty(Matches());
        filter.Clear();
        Assert.Equal(new byte[] { 18, 12 }, Matches());
    }

    [Theory]
    [InlineData(RscObjectKind.Furniture, true)]
    [InlineData(RscObjectKind.Light, true)]
    [InlineData(RscObjectKind.Human, false)]
    [InlineData(RscObjectKind.Actor, false)]
    public void OnlySharedObjectsAreEditableAcrossOwners(RscObjectKind kind, bool shared)
    {
        var row = Target(Object(kind, Other));
        var refusal = row.Refusal(true, false, true);
        foreach (var action in Enum.GetValues<RowAction>())
            Assert.Equal(shared, RowTarget.Allows(action, true, refusal, true, Both));
    }

    [Theory]
    [InlineData(RscObjectKind.Furniture)]
    [InlineData(RscObjectKind.Light)]
    [InlineData(RscObjectKind.Human)]
    [InlineData(RscObjectKind.Actor)]
    public void StaleAndSameNameRowsCannotInheritTheMenu(RscObjectKind kind)
    {
        var state = Object(kind, Me);
        var row = Target(state);
        Assert.True(row.Matches(state, Here, Me, 7, 2));
        Assert.False(row.Matches(null, Here, Me, 7, 2));
        Assert.False(row.Matches(Target(Object(kind, Me)).State, Here, Me, 7, 2));
        Assert.False(row.Matches(state with { Revision = new(5) }, Here, Me, 7, 2));
        Assert.False(row.Matches(state, Elsewhere, Me, 7, 2));
        Assert.False(row.Matches(state, Here, Other, 7, 2));
        Assert.False(row.Matches(state, Here, Me, 8, 2));
        Assert.False(row.Matches(state, Here, Me, 7, 3));
        Assert.NotNull((row with { Place = Elsewhere }).Refusal(true, false, true));
        Assert.Null(row.Refusal(true, false, true));
        Assert.NotNull(row.Refusal(false, false, true));
        Assert.NotNull(row.Refusal(true, true, true));
    }

    [Fact]
    public void HumanWithoutHostAndMissingIdentityAreRefused()
    {
        var row = Target(Object(RscObjectKind.Human, Me));
        Assert.NotNull(row.Refusal(true, false, false));
        Assert.NotNull((row with { Session = 0 }).Refusal(true, false, true));
        Assert.NotNull((row with { Account = null }).Refusal(true, false, true));
        Assert.NotNull((row with { Place = null }).Refusal(true, false, true));
    }

    [Fact]
    public void ConfirmationShowsHowToDistinguishSimilarLights()
    {
        var first = (LightState)Object(RscObjectKind.Light, Other);
        var second = first with { Intensity = 2, Position = new(9, 3, 8) };
        var detail = Target(first).Details(Vector3.Zero);
        Assert.Contains("Brightness 3", detail);
        Assert.Contains("RGB", detail);
        Assert.Contains("Position", detail);
        Assert.NotEqual(detail, Target(second).Details(Vector3.Zero));
        Assert.NotEqual(Target(first).Details(null), detail);
    }

    [Fact]
    public void DeleteRequiresExplicitConfirmationAndAnAllowedTarget()
    {
        Assert.False(RowTarget.Allows(RowAction.Delete, false, null, true, Both));
        Assert.False(RowTarget.Allows(RowAction.Delete, true, "Busy", true, Both));
        Assert.True(RowTarget.Allows(RowAction.Delete, true, null, false, default));
        Assert.False(RowTarget.Allows((RowAction)254, true, null, true, Both));
    }

    [Fact]
    public void DisablingOneActionDoesNotHideTheOthers()
    {
        Assert.False(RowTarget.Allows(RowAction.Move, false, null, false, Both));
        Assert.True(RowTarget.Allows(RowAction.Move, false, null, true, default));
        var undo = new HistoryOffer(true, false);
        var redo = new HistoryOffer(false, true);
        Assert.True(RowTarget.Allows(RowAction.Undo, false, null, false, undo));
        Assert.False(RowTarget.Allows(RowAction.Redo, false, null, true, undo));
        Assert.True(RowTarget.Allows(RowAction.Redo, false, null, false, redo));
        Assert.False(RowTarget.Allows(RowAction.Undo, false, null, true, redo));
    }

    [Theory]
    [InlineData(RscObjectKind.Furniture)]
    [InlineData(RscObjectKind.Light)]
    [InlineData(RscObjectKind.Human)]
    [InlineData(RscObjectKind.Actor)]
    public void MoveChangesOnlyPositionAndCallsTheEditorOnce(RscObjectKind kind)
    {
        var item = Object(kind, Me);
        var history = new TransformHistory();
        var here = new Vector3(4, 5, 6);
        Assert.True(ObjectTransform.TryOf(item, out var original));
        var calls = 0;
        bool Apply(ObjectTransform next, EditOrigin origin)
        {
            Assert.Equal(EditOrigin.Edit, origin);
            Assert.Equal(original with { Position = here }, next);
            calls++;
            return true;
        }
        Assert.False(EditControls.TryTransform(history, item, RowAction.Move, null, Apply));
        Assert.False(EditControls.TryTransform(history, item, RowAction.Delete, here, Apply));
        Assert.False(EditControls.TryTransform(history, item, RowAction.Redo, here, Apply));
        Assert.True(EditControls.TryTransform(history, item, RowAction.Move, here, Apply));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void UndoAndRedoStayBoundToTheirTargetAndConfirmedRevision()
    {
        var a = (LightState)Object(RscObjectKind.Light, Me);
        var b = a with { Revision = new(5), Position = new(7, 8, 9) };
        var c = a with { Revision = new(6) };
        var history = new TransformHistory();
        Assert.True(history.Record(new(EditOrigin.Edit, history.Generation, a, b)));
        Assert.False(EditControls.TryTransform(history, a, RowAction.Undo, null, (_, _) => throw new Exception()));
        Assert.False(EditControls.TryTransform(history, Object(RscObjectKind.Light, Me), RowAction.Undo, null,
            (_, _) => throw new Exception()));
        Assert.False(EditControls.TryTransform(history, b, RowAction.Undo, null, (_, _) => false));
        Assert.True(EditControls.TryTransform(history, b, RowAction.Undo, null, (target, origin) =>
            origin == EditOrigin.Undo && target.Position == new Vector3(2, 3, 4)));
        Assert.False(EditControls.TryTransform(history, b, RowAction.Undo, null, (_, _) => throw new Exception()));
        Assert.True(history.Record(new(EditOrigin.Undo, history.Generation, b, c)));
        Assert.Throws<InvalidOperationException>(() => EditControls.TryTransform(history, c, RowAction.Redo, null,
            (_, _) => throw new InvalidOperationException("simulated refusal")));
        Assert.True(EditControls.TryTransform(history, c, RowAction.Redo, null, (target, origin) =>
            origin == EditOrigin.Redo && target.Position == new Vector3(7, 8, 9)));
    }

    private sealed class LocalModel(bool present) : IFurnitureAssetReader
    {
        public bool FileExists(string gamePath) => present;
        public IReadOnlyList<FurnitureLayoutInstance> ReadLayout(string gamePath) =>
            [new(FurnitureLayoutInstanceKind.Model, FurnitureModelPaths.MainModel(FurnitureSource.Indoor, 1),
                default, default, new(1, 1, 1))];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DuplicateWaitsForTheExactRowWithoutSelectingIt(bool supported) =>
        // Keep polling on one owner thread and leave the pool available for the asset lookup.
        Task.Factory.StartNew(() => CheckDuplicate(supported), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void CheckDuplicate(bool supported)
    {
        var catalog = new FurnitureCatalog([new FurnitureCatalogRow(FurnitureSource.Indoor, 6000, 1, "Table")]);
        using var browser = new FurnitureCatalogBrowser(new FurnitureSupportResolver(catalog, new LocalModel(supported)));
        var item = (FurnitureState)Object(RscObjectKind.Furniture, Other);
        Assert.Contains("Checking", FurnitureWindow.DuplicateBlock(item, browser, catalog));
        Assert.Null(FurnitureWindow.DuplicateBlock(Object(RscObjectKind.Light, Other), browser, catalog));
        Assert.True(SpinWait.SpinUntil(() =>
        {
            browser.Poll(item.FurnitureIdentity, false);
            return browser.Inspected(item.FurnitureIdentity) != null;
        }, TimeSpan.FromSeconds(5)));
        Assert.Equal(supported, FurnitureWindow.DuplicateBlock(item, browser, catalog) == null);
        Assert.Null(browser.Selected);
        Assert.Empty(browser.Rows);
        Assert.Contains("cannot", FurnitureWindow.DuplicateBlock(
            item with { FurnitureIdentity = "furniture:indoor:6001" }, browser, catalog));
    }
}
