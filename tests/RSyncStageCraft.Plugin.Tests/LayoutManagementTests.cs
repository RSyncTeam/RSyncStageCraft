using System.Numerics;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class LayoutManagementTests
{
    private static readonly SceneLocation Here = TestLocations.Default;
    private static FurnitureState Chair(int id, float distance) =>
        new(new(new Guid(id, 0, 0, new byte[8])), new(1), new("me"), LocationScenes.SceneFor(Here),
            "furniture:indoor:6000", new(distance, 0, 0), new(0, 0, 0, 1)) { Location = Here };

    private static SharedLayout Example(float distance) => SharedLayout.Capture(Here, [Chair(1, distance)],
        LayoutScope.Location, new HashSet<RscObjectId>(), null)!;

    [Fact]
    public void LateSelectionRevealsOnlyOnce()
    {
        var follow = new ListFollow();
        Assert.Null(follow.Due(2, -1, 10, 0, 40, true));
        Assert.Equal(120f, follow.Due(2, 12, 10, 0, 40, true));
        Assert.Null(follow.Due(2, 18, 10, 0, 40, true));
    }

    [Fact]
    public void SortingKeepsGroupsAndTiesStableAndNeverReusesAnOldRevision()
    {
        var order = new DistanceOrder<AuthoritativeObjectState>(s => s);
        var light = new LightState(new(Guid.NewGuid()), new(1), new("me"), LocationScenes.SceneFor(Here),
            LightIdentity.Point, new(0, 0, 0), LightLimits.UnitScale) { Location = Here };
        var a = Chair(1, 2);
        var b = Chair(2, -2);
        AuthoritativeObjectState[] rows = [light, b, a];
        Assert.Equal(new AuthoritativeObjectState[] { a, b, light }, order.Apply(rows, Vector3.Zero, 0, false));
        var moved = a with { Position = new(5, 0, 0), Revision = new(2) };
        rows = [light, b, moved];
        Assert.Same(moved, order.Apply(rows, Vector3.Zero, 300, true)[0]);
        Assert.Same(b, order.Apply(rows, Vector3.Zero, 310, false)[0]);
        Assert.Same(moved, order.Apply(rows, new(6, 0, 0), 600, false)[0]);
        Assert.Same(rows, order.Apply(rows, null, 700, false));
        Assert.Equal(new AuthoritativeObjectState[] { moved,b,light },
            order.Apply(rows,null,701,false,item=>item==moved ? "alpha" : item==light ? "A" : "Bravo"));
        Assert.Same(rows,order.Apply(rows,null,702,false));
    }

    [Fact]
    public void LateMemberWaitsForSettledOrderBeforeRevealing()
    {
        var order = new DistanceOrder<FurnitureState>(s => s);
        var first = Chair(1, 3);
        var second = Chair(2, 5);
        var third = Chair(3, 1);
        order.Apply([first, second], Vector3.Zero, 0, false);
        FurnitureState[] rows = [first, second, third];
        Assert.Same(third, order.Apply(rows, Vector3.Zero, 100, true)[2]);
        Assert.True(order.PendingMembership);
        Assert.Same(third, order.Apply(rows, Vector3.Zero, 251, false)[0]);
        Assert.False(order.PendingMembership);
    }

    [Fact]
    public void DestinationMustStillMatchAtCommit()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("rsc-save-").FullName;
        var path = Path.Combine(folder, "Scene.json");
        var one = Example(1);
        var two = Example(2);
        var create = new LayoutWriteTicket(path, false);
        one.Write(path, create);
        Assert.ThrowsAny<IOException>(() => two.Write(path, create));
        Assert.Equal("Scene (1).json", StorageFolderSource.AvailableCopy(path, default));
        var replace = new LayoutWriteTicket(path, true);
        Assert.ThrowsAny<IOException>(() => two.Write(path, replace, () => false));
        Assert.Equal(one.Encode(), File.ReadAllBytes(path));
        two.Write(path, replace);
        Assert.Equal(two.Encode(), File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(folder));
        Assert.ThrowsAny<IOException>(() => one.Write(path, replace));
        var current = new LayoutWriteTicket(path, true);
        File.WriteAllText(path, "{}");
        Assert.ThrowsAny<IOException>(() => two.Write(path, current));
        Assert.Equal("{}", File.ReadAllText(path));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => new LayoutWriteTicket(path, true));
    }

    [Fact]
    public void FileIdentityAndParentSurviveNeitherSwapNorLock()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("rsc-swap-").FullName;
        var path = Path.Combine(folder, "Scene.json");
        var data = Example(1);
        data.Write(path);
        var ticket = new LayoutWriteTicket(path, true);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Example(2).Write(path, ticket));
        var copy = Path.Combine(folder, "Copy.json");
        File.Copy(path, copy);
        File.Move(copy, path, true);
        Assert.ThrowsAny<IOException>(() => Example(2).Write(path, ticket));
        Assert.Equal(data.Encode(), File.ReadAllBytes(path));
        var fresh = new LayoutWriteTicket(path, false);
        using (fresh.LockParent(path))
            Assert.ThrowsAny<IOException>(() => Directory.Move(folder, folder + "-held"));
        Directory.Move(folder, folder + "-held");
        Directory.CreateDirectory(folder);
        Assert.ThrowsAny<IOException>(() => data.Write(path, fresh));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task LibraryReadsOnlySelectedDetailsAndDoesNotRetainStaleChoices()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("rsc-library-").FullName;
        var one = Path.Combine(folder, "Chair.json");
        Example(1).Write(one);
        File.WriteAllText(Path.Combine(folder, "Unrelated.json"), "{}");
        Directory.CreateDirectory(Path.Combine(folder, "Other"));
        StoragePickerAction action = default;
        using var browser = new StorageFolderPicker(new StorageFolderSource(), _ => action);
        browser.ProtectedPath = _ => true;
        browser.OpenLayout(false, () => folder);
        browser.Draw();
        Assert.True(browser.Library);
        Assert.Equal(2, browser.Visible.Count);
        Assert.Null(browser.Details);
        action = new(StoragePickerActionKind.PickFile, "Unrelated.json");
        browser.KeepOpen();
        browser.Draw();
        action = new(StoragePickerActionKind.PickFile, "Chair.json");
        browser.KeepOpen();
        browser.Draw();
        action = default;
        for (int i = 0; i < 500 && (browser.Checking || browser.DateOf(one) == null); i++)
        {
            await Task.Delay(10);
            browser.KeepOpen();
            browser.Draw();
        }
        Assert.NotNull(browser.DateOf(one));
        Assert.Contains("Furnishings: 1", browser.Details);
        browser.Filter = "chair";
        browser.FilterChanged();
        Assert.Null(browser.Details);
        Assert.Equal(one, Assert.Single(browser.Visible).Path);
        browser.BrowseFolders();
        Assert.False(browser.Library);
        Assert.Null(browser.ChosenFile);
    }

    [Fact]
    public async Task ChangedDestinationCannotConsumeReviewedReplacement()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("rsc-guard-").FullName;
        var file = Path.Combine(folder, "Scene.json");
        var layout = Example(1);
        layout.Write(file);
        var action = StoragePickerActionKind.File;
        using var browser = new StorageFolderPicker(new StorageFolderSource(), _ => new(action));
        browser.ProtectedPath = _ => true;
        var active = folder;
        browser.OpenLayout(true, () => active);
        browser.Draw();
        action = StoragePickerActionKind.None;
        for (int i = 0; i < 500 && browser.Checking; i++)
        {
            await Task.Delay(10);
            browser.KeepOpen();
            browser.Draw();
        }
        Assert.True(browser.CanReplace);
        active = Path.Combine(folder, "other");
        action = StoragePickerActionKind.Replace;
        browser.KeepOpen();
        browser.Draw();
        Assert.Null(browser.ChosenFile);
        Assert.Null(browser.Replacement);
        Assert.Equal(layout.Encode(), File.ReadAllBytes(file));
    }

    [Fact]
    public async Task UnrecognizedJsonOffersOnlyACopyAndCancelDoesNotWrite()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("rsc-copy-").FullName;
        var file = Path.Combine(folder, "Scene.json");
        File.WriteAllText(file, "{}");
        var action = StoragePickerActionKind.File;
        using var browser = new StorageFolderPicker(new StorageFolderSource(), _ => new(action));
        browser.ProtectedPath = _ => false;
        browser.OpenLayout(true, () => folder);
        browser.Draw();
        action = StoragePickerActionKind.None;
        for (int i = 0; i < 500 && browser.Checking; i++)
        {
            await Task.Delay(10);
            browser.KeepOpen();
            browser.Draw();
        }
        Assert.False(browser.Checking);
        Assert.Equal(file, browser.Collision);
        Assert.False(browser.CanReplace);
        Assert.Equal("Scene (1).json", browser.CopyName);
        action = StoragePickerActionKind.Back;
        browser.KeepOpen();
        browser.Draw();
        Assert.Null(browser.ChosenFile);
        Assert.Equal("{}", File.ReadAllText(file));
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public void CompactPreviewRestoresOnlyAnExpandedMainWindow()
    {
        var state = new PreviewCollapse();
        Assert.Null(state.Update(true, false, 1));
        Assert.Null(state.Update(true, true, 2));
        Assert.Null(state.Update(false, true, 3));
        state.Expanded(3);
        Assert.True(state.Update(true, true, 4));
        Assert.True(state.Update(true, true, 5));
        Assert.False(state.Update(false, false, 6));
        Assert.False(state.Update(false, true, 7));
        state.Expanded(7);
        Assert.Null(state.Update(false, true, 8));
        Assert.Null(state.Update(true, true, 9));
    }

    [Fact]
    public void LayoutDisplayPrefersLocalZoneWithStableFallback()
    {
        Assert.Equal("Island", SceneToolsPanel.PlaceName(Here, "Island"));
        Assert.Equal(SceneToolsPanel.Address(Here), SceneToolsPanel.PlaceName(Here, " "));
        Assert.Equal(LayoutScope.Location, SceneToolsPanel.DefaultScope);
    }

    [Fact]
    public void InlineSelectionKeepsListingAndRejectsStaleStorageOrUnlistedPaths()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("rsc-library-").FullName;
        var file = Path.Combine(folder, "A.json");
        Example(1).Write(file);
        var valid = true;
        var current = folder;
        using var picker = new StorageFolderPicker(new StorageFolderSource(), _ => default);
        picker.ProtectedPath = _ => true;
        picker.StorageGuard = () => valid;
        picker.OpenLayout(false, () => current);
        picker.Draw();
        var rows = picker.Visible;
        Assert.Equal(file, picker.ChooseLibraryFile(file));
        Assert.Same(rows, picker.Visible);
        Assert.True(picker.IsOpen);
        Assert.Null(picker.ChooseLibraryFile(Path.Combine(folder, "Other.json")));
        Assert.Null(picker.ChooseLibraryFile(Path.Combine(folder, ".", "A.json")));
        valid = false;
        Assert.Null(picker.ChooseLibraryFile(file));
        valid = true;
        current = Path.Combine(folder, "Other");
        Assert.Null(picker.ChooseLibraryFile(file));
        picker.Close();
        Assert.Null(picker.ChooseLibraryFile(file));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BrowseStartsInFoldersAndDoesNotCarryAnEditedAddress(bool save)
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("rsc-browse-").FullName;
        using var picker = new StorageFolderPicker(new StorageFolderSource(), _ => default);
        picker.OpenLayout(save, () => folder, folders: true);
        picker.Draw();
        Assert.False(picker.Library);
        Assert.Equal(folder, picker.Current);
        picker.EditingPath = true;
        picker.Address = "pending";
        Assert.True(picker.AddressPending);
        picker.Close();
        picker.OpenLayout(false, () => folder);
        picker.Draw();
        Assert.False(picker.EditingPath);
        Assert.False(picker.AddressPending);
        Assert.True(picker.Library);
    }

    [Fact]
    public void OffsetsTranslateTheRotatedLayoutWithoutMovingItsInternalOrigin()
    {
        var layout = LayoutExport.Prepare(Here, [Chair(1, 1), Chair(2, 5)],
            LayoutScope.Location, new HashSet<RscObjectId>(), null, SharedLayout.DefaultRadius, LayoutPivot.Center, null)!.File;
        Assert.Equal(new Vector3(3, 0, 0), layout.Anchor);
        var draft = new LayoutOffsetDraft();
        draft.Capture(new Vector3(10, 20, 30));
        draft.Value = new Vector3(-1, 2, 3);
        var placed = draft.Place(layout, Here, true, 90)!;
        var a = Assert.IsType<FurnitureCreatePayload>(placed.Objects[0]);
        var b = Assert.IsType<FurnitureCreatePayload>(placed.Objects[1]);
        Assert.Equal(9f, a.Position.X, 4);
        Assert.Equal(22f, a.Position.Y, 4);
        Assert.Equal(33f, (a.Position.Z + b.Position.Z) / 2, 4);
        Assert.Equal(4f, Math.Abs(a.Position.Z - b.Position.Z), 4);
        Assert.Same(layout.Original, draft.Place(layout, Here, false, 90));

        draft.Reset();
        Assert.Equal(new Vector3(10, 20, 30), draft.Target);
        draft.Value = new Vector3(1, 2, 3);
        draft.Capture(new Vector3(40, 50, 60));
        Assert.Equal(Vector3.Zero, draft.Value);
        Assert.Equal(new Vector3(40, 50, 60), draft.Target);
        var moved = Assert.IsType<FurnitureCreatePayload>(draft.Place(layout, Here, true, 90)!.Objects[0]);
        Assert.Equal(a.Rotation, moved.Rotation);
        Assert.Equal(22f, a.Position.Y, 4);
    }

    [Fact]
    public void InvalidOffsetCannotFallBackToOriginalOrSubmitThePreviousPreview()
    {
        var draft = new LayoutOffsetDraft();
        var layout = Example(1);
        Assert.Null(draft.Place(layout, Here, true, 0));
        draft.Capture(Vector3.Zero);
        Assert.NotNull(draft.Place(layout, Here, true, 0));
        draft.Value.X = float.PositiveInfinity;
        Assert.Null(draft.Place(layout, Here, true, 0));
        draft.Value.X = float.MaxValue;
        Assert.Null(draft.Place(layout, Here, true, 0));
        draft.Reset();
        Assert.Null(draft.Place(layout, Here, true, float.NaN));
        Assert.Null(draft.Place(layout, Here with { TerritoryId = Here.TerritoryId + 1 }, false, 0));
    }

    [Fact]
    public void OffsetWheelIsIndependentAndResetDropsFractionalInput()
    {
        var draft = new LayoutOffsetDraft();
        float x = 0;
        bool Tick(int frame, float delta)
        {
            draft.Wheel.BeginPreviewFrame(frame);
            var changed = draft.Wheel.Adjust("X", ref x, delta, .5f, false);
            draft.Wheel.EndFrame();
            return changed;
        }
        Assert.False(Tick(1, .5f));
        draft.Reset();
        Assert.False(Tick(2, .5f));
        Assert.True(Tick(3, .5f));
        Assert.Equal(.5f, x);
        Assert.True(Tick(4, -1));
        Assert.Equal(0, x);
        draft.Wheel.BeginFrame(null, 0, 5);
        Assert.False(draft.Wheel.Adjust("X", ref x, 1, .5f, false));
    }

    [Fact]
    public void FixedLayoutWindowsRespectScalingAndViewport()
    {
        var large = new Vector2(3840, 2160);
        var library = SceneToolsPanel.LayoutSize(false, 1, large);
        var placement = SceneToolsPanel.LayoutSize(true, 1, large);
        Assert.True(library.X > placement.X);
        Assert.Equal(placement * 2, SceneToolsPanel.LayoutSize(true, 2, large));
        var small = SceneToolsPanel.LayoutSize(false, 2, new Vector2(720, 540));
        Assert.True(small.X < 720 && small.Y < 540);
    }

    [Fact]
    public void InlineSaveUsesTheSceneDirectoryAndAnExclusiveTicket()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(Directory.CreateTempSubdirectory("rsc-inline-").FullName, "Scene");
        using var picker = new StorageFolderPicker(new StorageFolderSource(), _ => throw new InvalidOperationException());
        picker.ProtectedPath = _ => true;
        picker.StorageGuard = () => true;
        picker.SaveInScene("Chair", () => folder);
        picker.Draw();
        var path = Path.Combine(folder, "Chair.json");
        Assert.Equal(path, picker.ChosenFile);
        Assert.False(picker.IsOpen);
        Assert.NotNull(picker.Replacement);
        Assert.False(picker.Replacement.Replacing);
        Example(1).Write(path, picker.Replacement, picker.WriteGuard);
        Assert.ThrowsAny<IOException>(() => Example(2).Write(path, picker.Replacement, picker.WriteGuard));
        Assert.Equal(Example(1).Encode(), File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(@"..\..\outside", true)]
    [InlineData("CON.json", true)]
    [InlineData("Chair", false)]
    public void InlineSaveRejectsInvalidNamesAndStaleRoots(string name, bool active)
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("rsc-denied-").FullName;
        using var picker = new StorageFolderPicker(new StorageFolderSource(), _ => default);
        picker.ProtectedPath = _ => true;
        picker.StorageGuard = () => active;
        picker.SaveInScene(name, () => folder);
        picker.Draw();
        Assert.Null(picker.ChosenFile);
        Assert.Null(picker.Replacement);
        Assert.NotNull(picker.ListError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InlineConflictRequiresExplicitActionAndProtectsUnrelatedJson(bool valid)
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateTempSubdirectory("rsc-conflict-").FullName;
        var path = Path.Combine(folder, "Same.json");
        var initial = valid ? Example(1).Encode() : "{}"u8.ToArray();
        File.WriteAllBytes(path, initial);
        StoragePickerAction action = default;
        using var picker = new StorageFolderPicker(new StorageFolderSource(), _ => action);
        picker.ProtectedPath = _ => true;
        picker.StorageGuard = () => true;
        picker.SaveInScene("Same", () => folder);
        picker.Draw();
        for (var i = 0; i < 500 && picker.Checking; i++)
        {
            await Task.Delay(10);
            picker.KeepOpen();
            picker.Draw();
        }
        Assert.False(picker.Checking);
        Assert.Equal(path, picker.Collision);
        Assert.Equal(valid, picker.CanReplace);
        Assert.Null(picker.ChosenFile);
        action = new(valid ? StoragePickerActionKind.Copy : StoragePickerActionKind.Back);
        picker.KeepOpen();
        picker.Draw();
        Assert.False(picker.IsOpen);
        if (valid) Assert.Equal(Path.Combine(folder, "Same (1).json"), picker.ChosenFile);
        else Assert.Null(picker.ChosenFile);
        Assert.Equal(initial, File.ReadAllBytes(path));
    }

    [Fact]
    public void LayoutSortingUsesRealTimestampsWithUnknownLastAndNameTies()
    {
        var names = new[] { "z", "b", "a", "c" };
        var times = new Dictionary<string, DateTime>
        {
            ["b"] = new(2024, 1, 1),
            ["a"] = new(2024, 1, 1),
            ["c"] = new(2023, 12, 31),
        };
        LayoutOrder order = default;
        Assert.Equal(new[] { "a", "b", "c", "z" }, order.Apply(names, times));
        Assert.Equal(new[] { "z", "c", "b", "a" }, order.Toggle(false).Apply(names, times));
        order = order.Toggle(true);
        Assert.True(order.Descending);
        Assert.Equal(new[] { "a", "b", "c", "z" }, order.Apply(names, times));
        Assert.Equal(new[] { "c", "a", "b", "z" }, order.Toggle(true).Apply(names, times));
        Assert.Equal(default, order.Toggle(false));
    }

    [Fact]
    public async Task DateSortRefreshesCachedRowsWithoutChangingSelectedFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("rsc-layout-order-").FullName;
        var first = Path.Combine(dir, "A.json");
        var last = Path.Combine(dir, "Z.json");
        Example(1).Write(first);
        Example(2).Write(last);
        File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddDays(-3));
        using var picker = new StorageFolderPicker(new StorageFolderSource(), _ => default);
        picker.Sort = new(true, true);
        picker.OpenLayout(false, () => dir);
        picker.Draw();
        picker.SelectFile("A.json");
        for (var i = 0; i < 500 && picker.WaitingForDates; i++)
        {
            await Task.Delay(10);
            picker.KeepOpen();
            picker.Draw();
        }
        Assert.False(picker.WaitingForDates);
        Assert.Equal(last, picker.Visible[0].Path);
        var cached = picker.Visible;
        Assert.Same(cached, picker.Visible);
        picker.Sort = picker.Sort.Toggle(true);
        Assert.Equal(first, picker.Visible[0].Path);
        Assert.Equal("A.json", picker.FileName);
        picker.Filter = "Z";
        picker.FilterChanged();
        Assert.Equal(last, Assert.Single(picker.Visible).Path);
    }

    [Theory]
    [InlineData(false, 1.2f, 25)]
    [InlineData(true, 1, 30)]
    public void LayoutGizmoResnapsFromRawInputWhenShiftChanges(bool world, float expectedX, float expectedTurn)
    {
        var prefs = new BuildingPreferences { Distance = 1, Degrees = 15, World = world };
        prefs.SetSnapping(true);
        var origin = new Vector3(.2f, .4f, .6f);
        var draft = new LayoutDrag(origin, 10, origin, false);
        var raw = GizmoCameraMath.Compose(origin + Vector3.UnitX * .6f, LayoutDrag.Facing(24));
        Assert.True(draft.Update(raw, prefs, false, out var snapped, out var turn));
        Assert.Equal(expectedX, snapped.X, 4);
        Assert.Equal(origin.Y, snapped.Y);
        Assert.Equal(origin.Z, snapped.Z);
        Assert.Equal(expectedTurn, turn, 3);
        Assert.True(draft.Update(draft.Raw, prefs, true, out var exact, out var exactTurn));
        Assert.Equal(.8f, exact.X, 4);
        Assert.Equal(24, exactTurn, 3);
        Assert.True(draft.Update(draft.Raw, prefs, false, out var again, out var next));
        Assert.Equal(snapped, again);
        Assert.Equal(turn, next);
    }

    [Fact]
    public void LocalDragPreservesPlayerAnchorAndRejectsNonFiniteMatrices()
    {
        var prefs = new BuildingPreferences { Distance = 1 };
        prefs.SetSnapping(true);
        var start = new Vector3(12, 3, 4);
        var previous = new Vector3(2, 1, 0);
        var facing = LayoutDrag.Facing(45);
        var axis = Vector3.Transform(Vector3.UnitX, facing);
        var draft = new LayoutDrag(start, 45, previous, true);
        var raw = GizmoCameraMath.Compose(start + axis * .6f, facing);
        Assert.True(draft.Update(raw, prefs, false, out var result, out var angle));
        Assert.True(Vector3.Distance(previous + axis, result) < .0001f);
        Assert.Equal(45f, angle);
        raw.M41 = float.NaN;
        Assert.False(draft.Update(raw, prefs, true, out result, out angle));
        Assert.Equal(previous, result);
        Assert.Equal(45f, angle);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(360)]
    [InlineData(345)]
    [InlineData(91.25f)]
    public void InFlightMarkersMatchValidatedMixedPlacement(float turn)
    {
        var light = new LightState(new(Guid.NewGuid()), new(1), new("me"), LocationScenes.SceneFor(Here),
            LightIdentity.Point, new(1, 2, 3), LightLimits.UnitScale) { Location = Here };
        var layout = LayoutExport.Prepare(Here, [Chair(1, 3), light, Chair(2, -6)], LayoutScope.Location,
            new HashSet<RscObjectId>(), null, 25, LayoutPivot.Center, null)!.File;
        var motion = new LayoutMotion(new(layout.Original, layout.Anchor));
        var target = new Vector3(7, 8, 9);
        Assert.True(motion.Update(target, turn));
        var draft = new LayoutOffsetDraft();
        draft.Capture(target);
        var expected = new LayoutGeometry(draft.Place(layout, Here, true, turn)!, target);
        Assert.Equal(expected.Outline, motion.Outline);
        for (int i = 0; i < expected.Markers.Length; i++)
        {
            var marker = expected.Markers[i];
            Assert.Equal(marker.Position, motion.Markers[i].Position);
            if (marker.Tip is { } tip)
                Assert.True(Vector3.Distance(tip, motion.Markers[i].Tip!.Value) < .0001f);
            else Assert.Null(motion.Markers[i].Tip);
        }
    }

    [Fact]
    public void FullCapacityMotionReusesBuffersAndRejectsOutOfBounds()
    {
        var states = Enumerable.Range(1, 4096).Select(i => Chair(i, i % 64)).ToArray();
        var layout = SharedLayout.Capture(Here, states, LayoutScope.Location, new HashSet<RscObjectId>(), null)!;
        var motion = new LayoutMotion(new(layout.Original, layout.Anchor));
        var markers = motion.Markers;
        Assert.True(motion.Update(Vector3.Zero, 45));
        Assert.True(motion.Update(Vector3.UnitX, 15));
        Assert.Same(markers, motion.Markers);
        Assert.Equal(4096, markers.Length);
        Assert.False(motion.Update(new Vector3(FurnitureTransforms.MaximumCoordinate, 0, 0), 0));
        Assert.False(motion.Update(Vector3.Zero, float.NaN));
    }
}
