using System.Numerics;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class LayoutReviewTests
{
    private static IReadOnlyList<AuthoritativeObjectState> Rows =>
        ((ObjectSnapshotMessage)ScenePhaseBTests.Rows[0]).Objects;
    private static FurnitureState Chair => (FurnitureState)Rows[0];
    private static LightState Light => (LightState)Rows[1];
    private static SceneLocation Here => Chair.Location!.Value;
    private readonly HashSet<RscObjectId> selection = [];

    [Fact]
    public void FrozenSelectionChecksIdentityMembershipAndValuesWhileIgnoringUnrelatedEdits()
    {
        var duplicate = Chair with { ObjectId = new(Guid.NewGuid()) };
        selection.UnionWith([Chair.ObjectId, Light.ObjectId, duplicate.ObjectId]);
        var draft = LayoutExport.Prepare(Here, [.. Rows, duplicate], LayoutScope.Selection, selection, null,
            25, LayoutPivot.Member, Light.ObjectId)!;
        Assert.Equal(3, draft.File.Original.Objects.Count);
        Assert.Equal(LayoutExport.Position(Light), draft.File.Anchor);
        Assert.True(draft.Matches([duplicate, Light, Chair], selection));
        Assert.False(draft.Matches(Rows, selection));
        Assert.False(draft.Matches([duplicate, Light with { Intensity = 3 }, Chair], selection));
        Assert.False(draft.Matches([duplicate, Light, Chair with { Stain = 14 }], selection));
        selection.Remove(duplicate.ObjectId);
        Assert.False(draft.Matches([duplicate, Light, Chair], selection));
        Assert.Null(LayoutExport.Prepare(Here, Rows, LayoutScope.Selection, selection, null,
            25, LayoutPivot.Member, Rows[2].ObjectId));
    }

    [Fact]
    public void CenterUsesBoundingBoxAcrossAllAxesAndRetainsLegacyAnchorOnRead()
    {
        var draft = LayoutExport.Prepare(Here, Rows, LayoutScope.Location, selection, null, 25,
            LayoutPivot.Center, null)!;
        Assert.Equal(new Vector3(12.5f, 3.5f, 20), draft.File.Anchor);
        Assert.Equal(draft.File.Anchor, SharedLayout.Decode(draft.File.Encode()).Anchor);
        var old = SharedLayout.Capture(Here, Rows, LayoutScope.Location, selection, null)!;
        Assert.Equal(LayoutExport.Position(Chair), SharedLayout.Decode(old.Encode()).Anchor);
        Assert.Equal(old.Original.Objects.ToArray(), draft.File.Original.Objects.ToArray());
        Assert.False(draft.Matches([.. Rows, Chair with { ObjectId = new(Guid.NewGuid()) }], selection));
    }

    [Fact]
    public void NearbyRetainsFrozenMembershipIndependentOfChosenPivot()
    {
        var target = new Vector3(10, 2, 19);
        var draft = LayoutExport.Prepare(Here, Rows, LayoutScope.Nearby, selection, target, 4,
            LayoutPivot.Member, Light.ObjectId)!;
        Assert.Equal(2, draft.Members.Count);
        Assert.Equal(LayoutExport.Position(Light), draft.File.Anchor);
        Assert.True(draft.Matches(Rows, selection));
        Assert.False(draft.Matches([Chair, Light with { Position = new(0, 0, 0) }], selection));
        Assert.Null(LayoutExport.Prepare(Here, Rows, LayoutScope.Nearby, selection, target, 4,
            LayoutPivot.Member, Rows[2].ObjectId));
        Assert.Null(LayoutExport.Prepare(Here, Rows, LayoutScope.Location, selection,
            new(float.NaN, 0, 0), 4, LayoutPivot.Player, null));
        Assert.Equal(target, LayoutExport.Prepare(Here, Rows, LayoutScope.Location, selection, target,
            4, LayoutPivot.Player, null)!.File.Anchor);
    }

    [Fact]
    public void TurnsRebuildFromOriginalAndMarkersFollowTheFinalTransforms()
    {
        var layout = LayoutExport.Prepare(Here, Rows, LayoutScope.Location, selection, null, 25,
            LayoutPivot.Member, Chair.ObjectId)!.File;
        var target = new Vector3(100, 33, 8);
        var original = layout.Encode();
        var angle = LayoutGeometry.Turn(0, 1);
        var preview = layout.Place(Here, target, angle * MathF.PI / 180)!;
        var shape = new LayoutGeometry(preview, target);
        Assert.Equal(2, shape.Furniture);
        Assert.Equal(target, shape.Pivot);
        Assert.Equal(target, shape.Markers[0].Position);
        Near(target + Vector3.UnitX * .7f, shape.Markers[0].Tip!.Value);
        Assert.Null(shape.Markers[1].Tip);
        Near(target + new Vector3(0, 3, -2), shape.Markers[1].Position);
        Near(target + new Vector3(0, 0, -5), shape.Outline[0]);
        Near(target + new Vector3(0, 3, 0), shape.Outline[6]);
        for (int i = 1; i < 4; i++) angle = LayoutGeometry.Turn(angle, 1);
        Assert.Equal(0f, angle);
        Assert.Equal(-90f, LayoutGeometry.Turn(angle, -1));
        Assert.True(float.IsNaN(LayoutGeometry.Turn(float.PositiveInfinity, 1)));
        Assert.Equal(original, layout.Encode());
        Assert.Equal(layout.Place(Here, target, 0)!.Objects.ToArray(),
            layout.Place(Here, target, angle * MathF.PI / 180)!.Objects.ToArray());

        static void Near(Vector3 expected, Vector3 actual) => Assert.InRange(Vector3.Distance(expected, actual), 0, .0001f);
    }

    [Fact]
    public void LocalCompatibilityIncludesSilentObjectsAndRefusesStaleOrPartialAdmission()
    {
        var assets = new FakeFurnitureAssets();
        var row = new FurnitureCatalogRow(FurnitureSource.Indoor, 1001, 1, "Chair");
        assets.AddSingleModel(row);
        var path = FurnitureModelPaths.Layout(row.Source, row.ModelKey);
        assets.Layouts[path] = [.. assets.Layouts[path],
            FakeFurnitureAssets.Helper("Sound") with { Kind = FurnitureLayoutInstanceKind.Sound }];
        var resolver = new FurnitureSupportResolver(new FurnitureCatalog([row]), assets);
        var full = SharedLayout.Capture(Here, Rows, LayoutScope.Location, selection, null)!;
        var review = LayoutCompatibility.Inspect(full.Original, resolver, default);
        Assert.Equal(2, review.Furniture);
        Assert.Equal(1, review.Lights);
        Assert.Equal(1, review.Silent);
        Assert.Equal(1, review.Unsupported);
        Assert.Single(review.Reasons);
        Assert.False(review.Ready(resolver));
        var supported = SharedLayout.Capture(Here, [Chair, Light], LayoutScope.Location, selection, null)!;
        var pass = LayoutCompatibility.Inspect(supported.Original, resolver, default);
        Assert.True(pass.Ready(resolver));
        resolver.Rescan();
        Assert.False(pass.Ready(resolver));
        Assert.Throws<OperationCanceledException>(() =>
            LayoutCompatibility.Inspect(full.Original, resolver, new CancellationToken(true)));
    }

    [Fact]
    public void FullLayoutBoundsDiagnosticOutputAndRetainsExactCounts()
    {
        var states = Enumerable.Range(0, ProtocolLimits.MaximumObjectsPerSnapshot)
            .Select(i => Chair with { ObjectId = new(Guid.NewGuid()), FurnitureIdentity = $"furniture:indoor:{i + 1}" })
            .ToArray();
        var layout = LayoutExport.Prepare(Here, states, LayoutScope.Location, selection, null, 25,
            LayoutPivot.Center, null)!;
        Assert.True(layout.Matches(states, selection));
        var resolver = new FurnitureSupportResolver(new FurnitureCatalog([]), new FakeFurnitureAssets());
        var review = LayoutCompatibility.Inspect(layout.File.Original, resolver, default);
        Assert.Equal(ProtocolLimits.MaximumObjectsPerSnapshot, review.Unsupported);
        Assert.Equal(3, review.Reasons.Count);
        var shape = new LayoutGeometry(layout.File.Original, layout.File.Anchor);
        Assert.Equal(states.Length, shape.Furniture);
        Assert.All(shape.Outline, p => Assert.Equal(LayoutExport.Position(Chair), p));
    }
}
