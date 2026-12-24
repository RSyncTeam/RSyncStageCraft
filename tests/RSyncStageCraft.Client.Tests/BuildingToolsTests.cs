using System.Numerics;
using System.Text.Json;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class BuildingToolsTests
{
    private static readonly SceneLocation Here = new(128, null);
    private static readonly FurnitureState Item = new(new(Guid.NewGuid()), new(3), new("other"),
        LocationScenes.SceneFor(Here), "furniture:indoor:6000", new(-3, 2, 4), new(0, 1, 0, 0))
        { Location = Here, Stain = 5 };
    private static readonly LightState Light = new(new(Guid.NewGuid()), new(4), new("other"),
        Item.SceneId, LightIdentity.Point, new(3, 4, 5), LightLimits.UnitScale)
        { Location = Here, Intensity = 2, Range = 11, Color = new(.7f, .2f, .1f) };

    [Fact]
    public void RelativeStepsFollowLocalYawWithoutRotatingTheWorldGrid()
    {
        var p = new BuildingPreferences { SnapPosition = true, Distance = 1f };
        var start = new Vector3(1.1f, 2.125f, 3.1f);
        var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4);
        var forward = Vector3.Transform(Vector3.UnitZ, yaw);
        var raw = start + forward * .6f;
        var local = p.Snap(start, yaw, raw, yaw, false, localAxes: true);
        Assert.InRange(Vector3.Distance(start + forward, local.Position), 0f, 0.00001f);
        Assert.Equal(yaw, local.Rotation);
        Assert.Equal(start, p.Snap(start, yaw, raw, yaw, false).Position);
        Assert.Equal(raw, p.Snap(start, yaw, raw, yaw, true, localAxes: true).Position);
        p.World = true;
        Assert.Equal(new Vector3(2, start.Y, 4), p.Snap(start, yaw, raw, yaw, false, localAxes: true).Position);
        p.SetSnapping(false);
        Assert.Equal(raw, p.Snap(start, yaw, raw, yaw, false, localAxes: true).Position);
    }

    [Fact]
    public async Task DuplicateCreatesFreshRequestsPreservingAllProperties()
    {
        var sent = new List<CreateObjectRequest>();
        var editor = new FurnitureEditor((request, _) =>
        {
            sent.Add(Assert.IsType<CreateObjectRequest>(request));
            return Task.FromResult(new ServerCommandResult(ServerCommandStatus.Busy));
        });
        await editor.DuplicateAsync(Here, Item);
        await editor.DuplicateAsync(Here, Item);
        await editor.DuplicateAsync(Here, Light);
        Assert.Equal(3, sent.Count);
        Assert.All(sent, r => Assert.True(r.IsValid));
        Assert.NotEqual(sent[0].ClientRequestId, sent[1].ClientRequestId);
        Assert.Equal(new FurnitureCreatePayload(Item.SceneId, Item.FurnitureIdentity, Item.Position, Item.Rotation, Here)
            { Stain = 5 }, sent[0].Payload);
        Assert.Equal(new LightCreatePayload(Item.SceneId, LightIdentity.Point, Light.Position, Light.Scale, Here)
            { Intensity = 2, Range = 11, Color = Light.Color }, sent[2].Payload);
    }

    [Fact]
    public async Task DuplicateRefusesMissingOrStaleScene()
    {
        var editor = new FurnitureEditor((_, _) => throw new InvalidOperationException());
        Assert.Equal(ServerCommandStatus.Invalid, (await editor.DuplicateAsync(null, Item)).Status);
        Assert.Equal(ServerCommandStatus.Invalid, (await editor.DuplicateAsync(new SceneLocation(130, null), Light)).Status);
        Assert.Equal(ServerCommandStatus.Invalid, (await editor.DuplicateAsync(Here, Item with { SceneId = null })).Status);
    }

    [Fact]
    public void PasteIsReusableAndPositionIsOptIn()
    {
        var copy = BuildingCopy.From(Item)!;
        var target = Item with { Position = new(1, 2, 3), Stain = 0, Rotation = new(0, 0, 0, 1) };
        var options = new PasteFields { Dye = true };
        var first = copy.FurniturePatch(target, options);
        Assert.Equal(new Vector3(1, 2, 3), first.Position);
        Assert.Equal(new Quaternion(0, 1, 0, 0), first.Rotation);
        Assert.Equal((byte)5, first.Stain);
        options.Position = true;
        options.Dye = options.Rotation = false;
        var second = copy.FurniturePatch(target, options);
        Assert.Equal(new Vector3(-3, 2, 4), second.Position);
        Assert.Equal(Quaternion.Identity, second.Rotation);
        Assert.Null(second.Stain);
        Assert.Equal(new LightPointPatch(Item.Position, null, null, null), copy.LightPatch(Light, options));
    }

    [Fact]
    public void LightsOmitUnchosenAndUnchangedFields()
    {
        var copy = BuildingCopy.From(Light)!;
        Assert.False(copy.LightPatch(Light, new()).IsValid);
        var target = Light with { Position = default, Intensity = 3, Range = 4, Color = LightColor.White };
        Assert.Equal(new LightPointPatch(null, Light.Color, null, 11), copy.LightPatch(target, new() { Intensity = false }));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void LegacySettingsUseOneToggleAndShiftIsTransient(bool move, bool turn, bool enabled)
    {
        var json = JsonSerializer.Serialize(new { SnapPosition = move, SnapRotation = turn, Shortcuts = false, Distance = .5f, Degrees = 45 });
        var p = JsonSerializer.Deserialize<BuildingPreferences>(json)!;
        Assert.Equal(enabled, p.SnappingEnabled());
        var raw = (Position: new Vector3(.41f, 0, 0), Rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitY, .63f));
        (Vector3 Position, Quaternion Rotation) Drag(bool shift) =>
            p.Snap(default, Quaternion.Identity, raw.Position, raw.Rotation, shift);
        var result = Drag(false);
        Assert.Equal(enabled ? .5f : .41f, result.Position.X);
        Assert.Equal(enabled ? MathF.PI / 4 : .63f, FurnitureTransforms.Yaw(result.Rotation), 4);
        Assert.Equal(raw, Drag(true));
        Assert.Equal(result, Drag(false));
        p.SetSnapping(false);
        Assert.Equal(raw, Drag(false));
        Assert.False(p.SnapPosition || p.SnapRotation);
    }

    [Fact]
    public void PreferencesAreOptInAndRoundTrip()
    {
        var p = new BuildingPreferences();
        Assert.False(p.SnappingEnabled() || p.World);
        p.SetSnapping(true);
        p.Distance = .25f;
        p.Favorites.Add(Item.FurnitureIdentity);
        var restored = JsonSerializer.Deserialize<BuildingPreferences>(JsonSerializer.Serialize(p))!;
        Assert.True(restored.SnapRotation && restored.SnapPosition);
        Assert.Equal(.25f, restored.Distance);
        Assert.Contains(Item.FurnitureIdentity, restored.Favorites);
    }

    [Theory]
    [InlineData(false, -.63f)]
    [InlineData(true, -.5f)]
    public void SnapOnlyMovesDraggedAxesAndBypassRestoresRawValue(bool world, float expected)
    {
        var p = new BuildingPreferences { SnapPosition = true, World = world, Distance = .5f };
        var start = new Vector3(-.13f, .22f, .15f);
        var moved = start with { X = -.45f };
        Assert.Equal(start with { X = expected }, p.Snap(start, Quaternion.Identity, moved, Quaternion.Identity, false).Position);
        Assert.Equal(moved, p.Snap(start, Quaternion.Identity, moved, Quaternion.Identity, true).Position);
    }

    [Theory]
    [InlineData(false, 55)]
    [InlineData(true, 45)]
    public void SnappedHeadingPreservesTilt(bool world, int expected)
    {
        var p = new BuildingPreferences { SnapRotation = true, World = world, Degrees = 45 };
        static Quaternion Turn(int degrees) => Quaternion.CreateFromYawPitchRoll(degrees * MathF.PI / 180, .25f, 0);
        var result = p.Snap(default, Turn(10), default, Turn(42), false);
        Assert.True(FurnitureTransforms.AngleBetween(Turn(expected), result.Rotation) < .001f);
        Assert.Equal(Turn(10), p.Snap(default, Turn(10), Vector3.One, Turn(10), false).Rotation);
    }

    [Fact]
    public void FavoritesIntersectSearchAndSourceAndRefreshOnRemoval()
    {
        var stool = new FurnitureCatalogRow(FurnitureSource.Indoor, 6000, 1, "Wood stool");
        var bench = new FurnitureCatalogRow(FurnitureSource.Outdoor, 6000, 2, "Wood bench");
        var browser = new FurnitureCatalogBrowser(new FurnitureCatalog([stool, bench]));
        var favorites = new HashSet<string> { stool.Identity };
        browser.SetFilter("wood", FurnitureSourceFilter.All, favorites);
        Assert.Equal(stool, Assert.Single(browser.Rows));
        Assert.False(browser.SetFilter("wood", FurnitureSourceFilter.All, favorites));
        browser.SetFilter("wood", FurnitureSourceFilter.Outdoor, favorites);
        Assert.Empty(browser.Rows);
        browser.SetFilter("bench", FurnitureSourceFilter.All, favorites);
        Assert.Empty(browser.Rows);
        favorites.Add(bench.Identity);
        browser.RefreshFavorites();
        browser.SetFilter("bench", FurnitureSourceFilter.All, favorites);
        Assert.Equal(bench, Assert.Single(browser.Rows));
        favorites.Remove(bench.Identity);
        browser.RefreshFavorites();
        browser.SetFilter("bench", FurnitureSourceFilter.All, favorites);
        Assert.Empty(browser.Rows);
    }
}
