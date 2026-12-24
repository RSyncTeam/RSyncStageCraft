using System.Numerics;
using System.Text.RegularExpressions;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The selection coordinator, Object controls'
/// placement, the input claim, the five-row lists' scroll and the ImGuizmo
/// seam, without ImGui or a native binding.
/// </summary>
public sealed class ObjectControlsTests
{
    private static RscObjectId Id(int last) => new(new Guid($"00000000-0000-0000-0000-{last:D12}"));

    private static readonly RscObjectId Chair = Id(1);
    private static readonly RscObjectId Lamp = Id(2);
    private static readonly RscObjectId Human = Id(3);
    private static readonly RscObjectId OtherHuman = Id(4);

    [Theory]
    [InlineData("  Requiem #2  ", "Object controls - (Requiem #2)")]
    [InlineData("Moon###River", "Object controls - (Moon# # # River)")]
    [InlineData("雪\r\nLight\0Blue", "Object controls - (雪 Light Blue)")]
    [InlineData(null, "Object controls")]
    [InlineData(" \t\0 ", "Object controls")]
    public void TitleKeepsOneWindowIdAndOneVisibleLabel(string? name, string expected)
    {
        var title = ObjectControlsTitle.For(name);
        Assert.Equal(expected + "###RSyncStageCraftObjectControls", title);
        Assert.Equal(expected.Length, title.IndexOf("##", StringComparison.Ordinal));
    }

    /// <summary>The two gizmo controllers and the here rule, recorded.</summary>
    private sealed class Targets : ISelectionTargets
    {
        internal HashSet<RscObjectId> Humans { get; } = [];

        internal HashSet<RscObjectId> Here { get; } = [];

        internal List<string> Calls { get; } = [];

        internal List<(RscObjectId Id, bool Human)> HereChecks { get; } = [];

        public RscObjectId? ObjectSelected { get; private set; }

        public RscObjectId? HumanSelected { get; private set; }

        public bool HumansAvailable { get; set; } = true;

        public void SelectObject(RscObjectId? objectId)
        {
            Calls.Add($"object {Name(objectId)}");
            ObjectSelected = objectId;
        }

        public void SelectHuman(RscObjectId? objectId)
        {
            Calls.Add($"human {Name(objectId)}");
            HumanSelected = objectId;
        }

        public bool IsHuman(RscObjectId objectId) => Humans.Contains(objectId);

        public bool IsHere(RscObjectId objectId, bool human)
        {
            HereChecks.Add((objectId, human));
            return Here.Contains(objectId);
        }

        private static string Name(RscObjectId? objectId) => objectId is { } id ? id.Value.ToString()[^1..] : "none";
    }

    /// <summary>Object controls' open state as Dalamud holds it: written by the coordinator, closed by Esc.</summary>
    private sealed class OpenState
    {
        internal bool IsOpen { get; set; }

        internal List<bool> Writes { get; } = [];

        internal int Fronts { get; private set; }

        internal void Write(bool open)
        {
            Writes.Add(open);
            IsOpen = open;
        }

        internal void Front() => Fronts++;
    }

    private static (SelectionCoordinator Selection, Targets Targets, OpenState Open) Coordinator()
    {
        var targets = new Targets();
        targets.Humans.UnionWith([Human, OtherHuman]);
        targets.Here.UnionWith([Chair, Lamp, Human, OtherHuman]);
        var open = new OpenState();
        var selection = new SelectionCoordinator(targets);
        selection.Attach(open.Write, open.Front);
        return (selection, targets, open);
    }

    [Fact]
    public void ASelectRoutesByKindAndAlwaysClearsTheOtherGizmo()
    {
        var (selection, targets, _) = Coordinator();

        selection.Select(Chair);
        Assert.Equal<string>(["human none", "object 1"], targets.Calls);
        Assert.Equal(Chair, selection.Selected);
        Assert.False(selection.SelectedIsHuman);

        // A human goes to the human gizmo, never through the furniture gizmo first (no later take-over).
        targets.Calls.Clear();
        selection.Select(Human);
        Assert.Equal<string>(["object none", "human 3"], targets.Calls);
        Assert.Null(targets.ObjectSelected);
        Assert.Equal(Human, selection.Selected);
        Assert.True(selection.SelectedIsHuman);

        targets.Calls.Clear();
        selection.Select(Lamp);
        Assert.Equal<string>(["human none", "object 2"], targets.Calls);
        Assert.Null(targets.HumanSelected);
        Assert.Equal(Lamp, selection.Selected);

        targets.Calls.Clear();
        selection.Select(null);
        Assert.Equal<string>(["human none", "object none"], targets.Calls);
        Assert.Null(selection.Selected);
    }

    [Fact]
    public void WithoutTheHumanGizmoAHumanIsNeverSelected()
    {
        var (selection, targets, open) = Coordinator();
        targets.HumansAvailable = false;

        selection.Select(Human);

        Assert.Null(selection.Selected);
        Assert.Null(targets.ObjectSelected);
        Assert.Null(targets.HumanSelected);
        Assert.Empty(open.Writes);
        Assert.Equal(0, selection.Changes);
    }

    [Fact]
    public void ObjectControlsOpenStateIsWrittenOnlyOnASelectionChange()
    {
        var (selection, _, open) = Coordinator();

        selection.Select(Chair);
        Assert.Equal<bool>([true], open.Writes);
        Assert.Equal(1, selection.Changes);

        // The same selection again (every frame, a repeated click): nothing is written.
        selection.Select(Chair);
        Assert.Equal<bool>([true], open.Writes);
        Assert.Equal(1, selection.Changes);

        // Another object: still open, on the new target.
        selection.Select(Human);
        Assert.Equal<bool>([true, true], open.Writes);
        Assert.Equal(2, selection.Changes);

        selection.Select(null);
        Assert.Equal<bool>([true, true, false], open.Writes);
        selection.Select(null);
        Assert.Equal<bool>([true, true, false], open.Writes);
        Assert.Equal(3, selection.Changes);
    }

    [Fact]
    public void AnEscCloseIsNotUndoneAndTheNextSelectionReopens()
    {
        // Dalamud's Esc sets IsOpen false; the coordinator never rewrites it per frame. OnClose deselects in the next
        // frame; a later selection opens Object controls again.
        var (selection, _, open) = Coordinator();
        selection.Select(Chair);
        open.IsOpen = false;

        // The one frame between the Esc and OnClose: the same selection is not a change.
        selection.Select(Chair);
        Assert.False(open.IsOpen);

        selection.Select(null);
        Assert.False(open.IsOpen);
        selection.Select(Chair);
        Assert.True(open.IsOpen);
        Assert.Equal<bool>([true, false, true], open.Writes);
    }

    [Fact]
    public void ARowSelectedInTheEscGapReopensObjectControlsOnTheNewObject()
    {
        // The frame between Dalamud's Esc (IsOpen false, selection kept) and OnClose: another row is clicked.
        var (selection, _, open) = Coordinator();
        selection.Select(Chair);
        open.IsOpen = false;

        selection.Select(Lamp);

        Assert.True(open.IsOpen);
        Assert.Equal(Lamp, selection.Selected);
        Assert.Equal<bool>([true, true], open.Writes);
    }

    [Fact]
    public void BringToFrontOnlyBringsObjectControlsForward()
    {
        var (selection, targets, open) = Coordinator();
        selection.Select(Chair);
        targets.Calls.Clear();

        selection.BringToFront();

        Assert.Equal(1, open.Fronts);
        Assert.Empty(targets.Calls);
        Assert.Equal<bool>([true], open.Writes);
        Assert.Equal(Chair, selection.Selected);
    }

    [Fact]
    public void TheHereRuleDropsASelectionThatIsNoLongerHereByItsKind()
    {
        var (selection, targets, open) = Coordinator();
        Assert.False(selection.ObserveHere());
        Assert.Empty(targets.HereChecks);

        selection.Select(Chair);
        Assert.False(selection.ObserveHere());
        Assert.Equal((Chair, false), targets.HereChecks[^1]);

        // A deleted (or moved, or disconnected) object is dropped, whichever tab selected it; Object controls closes.
        targets.Here.Remove(Chair);
        Assert.True(selection.ObserveHere());
        Assert.Null(selection.Selected);
        Assert.Equal(SelectionCoordinator.GoneNotice, selection.Notice);
        Assert.Equal<bool>([true, false], open.Writes);

        selection.Select(Human);
        Assert.Null(selection.Notice);
        Assert.False(selection.ObserveHere());
        Assert.Equal((Human, true), targets.HereChecks[^1]);
        targets.Here.Remove(Human);
        Assert.True(selection.ObserveHere());
        Assert.Null(targets.HumanSelected);
        Assert.Equal(SelectionCoordinator.GoneNotice, selection.Notice);

        // Nothing selected: nothing to drop, and the notice stays until the next selection.
        Assert.False(selection.ObserveHere());
        Assert.Equal(SelectionCoordinator.GoneNotice, selection.Notice);
        selection.Select(Lamp);
        Assert.Null(selection.Notice);
    }

    [Fact]
    public void ADeselectKeepsTheNoticeOnlyUntilSomethingIsSelected()
    {
        var (selection, targets, _) = Coordinator();
        selection.Select(Chair);
        targets.Here.Clear();
        selection.ObserveHere();

        // Deselecting again does not clear the notice; selecting does.
        selection.Select(null);
        Assert.Equal(SelectionCoordinator.GoneNotice, selection.Notice);
        targets.Here.Add(Lamp);
        selection.Select(Lamp);
        Assert.Null(selection.Notice);
    }

    [Fact]
    public void ACloseThatDiscardsAHalfTypedFieldNeverCommitsIt()
    {
        // Close discards the owning editor's open edit before the selection is
        // cleared, so the field's deactivation by that click finds no open edit and nothing is sent.
        var context = new EditContext(Chair, TestLocations.Default, 1, 1, new ObjectRevision(3));
        var session = new EditCommitSession();
        session.Observe(context);
        Assert.Equal(new EditStep(EditDecision.None, true), session.Step(context, new EditSignals("position-x", ["position-x"], [], false, false)));
        Assert.True(session.IsOpen);

        // Close: DiscardEdits (the session closes, the draft is reset), then the selection is cleared.
        session.Close();
        Assert.False(session.Observe(null));

        // The deactivation the click caused, in a later frame: no commit.
        Assert.Equal(EditStep.Nothing, session.Step(context, new EditSignals(null, [], [], false, false)));
        Assert.False(session.IsOpen);

        // Without the discard first, the same deactivation would have committed the half-typed value.
        var kept = new EditCommitSession();
        kept.Observe(context);
        kept.Step(context, new EditSignals("position-x", ["position-x"], [], false, false));
        kept.Observe(context);
        Assert.Equal(new EditStep(EditDecision.Commit, false), kept.Step(context, new EditSignals(null, [], [], false, false)));
    }

    private static readonly ScreenRect Viewport = new(Vector2.Zero, new Vector2(1920, 1080));
    private static readonly Vector2 Size = new(390, 470);

    [Fact]
    public void ObjectControlsRestoresDraggedPositionBeforeFirstInputOnAnotherDisplay()
    {
        var before = new ObjectControlsPlacement();
        var start = before.Place(new(120, 300), true, Viewport, Size, false);
        before.BeginDrag(start);
        Assert.True(before.EndDrag(new(282, 417)));
        var config = new Configuration { ObjectControlsPosition = before.Capture(new(100, 200)) };
        var saved = Newtonsoft.Json.JsonConvert.SerializeObject(config);
        var loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<Configuration>(saved)!;
        var viewport = ScreenRect.Of(new(-1920, 40), Viewport.Size);
        var restored = ObjectControlsPlacement.Restore(loaded.ObjectControlsPosition, viewport.Min);
        var after = new ObjectControlsPlacement();
        var expected = viewport.Min + new Vector2(182, 217);
        Near(expected, after.Place(new(-700, 100), true, viewport, Size, true, restored: restored));
        Near(expected, after.Place(null, false, viewport, Size, false));
    }

    [Fact]
    public void SmallerViewportFitsRestoredControlsAndIgnoresBadCoordinates()
    {
        var placement = new ObjectControlsPlacement();
        var saved = ObjectControlsPlacement.Restore(new(2400, 900), Vector2.Zero);
        Near(Viewport.Max - Size, placement.Place(null, false, Viewport, Size, true, restored: saved));
        Assert.Null(ObjectControlsPlacement.Restore(new(float.NaN, 40), Vector2.Zero));
        Assert.Null(ObjectControlsPlacement.Restore(new(1, float.PositiveInfinity), Vector2.Zero));
        Assert.Null(ObjectControlsPlacement.Restore(new Configuration().ObjectControlsPosition, Vector2.Zero));
    }

    [Fact]
    public void FirstAutomaticPlacementIsRememberedAndTitleClickDoesNotReplaceIt()
    {
        var placement = new ObjectControlsPlacement();
        var first = placement.Place(new(300, 400), true, Viewport, Size, false);
        placement.BeginDrag(first);
        Assert.False(placement.EndDrag(first));
        var restored = ObjectControlsPlacement.Restore(placement.Capture(Viewport.Min), Viewport.Min);
        Near(first, new ObjectControlsPlacement().Place(new(1400, 100), true, Viewport, Size, false, restored: restored));
    }
    /// <summary>Without a measured reach: the widest gizmo RSC draws, facing the camera, at 1920 px wide (123.2 px) plus the margin.</summary>
    private static readonly float Clearance = ObjectControlsPlacement.Clearance(Viewport);

    private static void Near(Vector2 expected, Vector2 actual)
    {
        Assert.InRange(actual.X, expected.X - 0.01f, expected.X + 0.01f);
        Assert.InRange(actual.Y, expected.Y - 0.01f, expected.Y + 0.01f);
    }

    [Fact]
    public void ObjectControlsSitsRightOfTheGizmosAreaOrLeftWhenTheRightDoesNotFit()
    {
        Assert.InRange(Clearance, 1920 * 0.06f + 8 + 24 - 0.01f, 1920 * 0.06f + 8 + 24 + 0.01f);
        Near(new Vector2(500 + Clearance, 500 - 235), ObjectControlsPlacement.Beside(new Vector2(500, 500), Viewport, Size));
        Near(new Vector2(1700 - Clearance - 390, 500 - 235), ObjectControlsPlacement.Beside(new Vector2(1700, 500), Viewport, Size));

        // Never over the gizmo's area: the window's nearest edge is the clearance away from the target.
        var right = ScreenRect.Of(ObjectControlsPlacement.Beside(new Vector2(500, 500), Viewport, Size), Size);
        Assert.False(right.Contains(new Vector2(500 + Clearance - 1, 500)));
    }

    // Gizmo clearance scales with viewport width.

    /// <summary>
    /// A camera looking down -Z at the origin with square pixels: X is across
    /// the screen, Y up it and Z into it. Orthographic, 20 world units wide.
    /// </summary>
    private static GizmoCamera Front(float width, float height, Vector2 position = default) => new(
        Matrix4x4.CreateLookAt(new Vector3(0, 0, 10), Vector3.Zero, Vector3.UnitY),
        Matrix4x4.CreateOrthographic(20, 20 * height / width, 0.1f, 100f),
        true, position, new Vector2(width, height));

    private const int Translate = GizmoScreenExtent.TranslateX | GizmoScreenExtent.TranslateY | GizmoScreenExtent.TranslateZ;

    [Fact]
    public void TheLocalArrowReachUsesTheObjectsYaw()
    {
        var camera = Front(1920, 1080);
        var world = GizmoScreenExtent.Radius(camera, Vector3.Zero, GizmoScreenExtent.TranslateX);
        var local = GizmoScreenExtent.Radius(camera, Vector3.Zero, GizmoScreenExtent.TranslateX, MathF.PI / 2);
        Assert.InRange(world!.Value, 107.99f, 108.01f);
        Assert.InRange(local!.Value, 11.99f, 12.01f);
        Assert.Null(GizmoScreenExtent.Radius(camera, Vector3.Zero, Translate, float.NaN));
    }

    [Theory]
    [InlineData(1280f, 1024f)]
    [InlineData(1920f, 1080f)]
    [InlineData(2560f, 1080f)]
    [InlineData(3440f, 1440f)]
    [InlineData(5120f, 1440f)]
    public void TheGizmosReachFollowsImGuizmosWidthBasedSize(float width, float height)
    {
        // A screen-facing screen-factor segment is 5% of the width (0.1 clip units over the 2-unit clip width), whatever the height.
        var unit = width * 0.05f;
        var camera = Front(width, height);
        // Arrows: the tip plus the 12 px hit distance; plane handles: the (0.8, 0.8) corner plus its outline and fringe (2 px).
        var arrows = MathF.Max(unit + 12, unit * 0.8f * MathF.Sqrt(2) + 2);
        // The vertical-axis ring: 1.2 screen factors, seen edge on here (its X extent), plus the 8 px hit distance.
        var ring = unit * 1.2f + 8;

        Assert.InRange(GizmoScreenExtent.Radius(camera, Vector3.Zero, Translate)!.Value, arrows - 0.05f, arrows + 0.05f);
        Assert.InRange(GizmoScreenExtent.Radius(camera, Vector3.Zero, GizmoScreenExtent.RotateY)!.Value, ring - 0.05f, ring + 0.05f);
        var any = MathF.Max(arrows, ring);
        Assert.InRange(GizmoScreenExtent.Radius(camera, Vector3.Zero, GizmoScreenExtent.AnyOperation)!.Value, any - 0.05f, any + 0.05f);
        // The same away from the origin and in a viewport that does not start at the screen's corner.
        Assert.InRange(GizmoScreenExtent.Radius(Front(width, height, new Vector2(100, 50)), new Vector3(3, -2, 1),
            GizmoScreenExtent.AnyOperation)!.Value, any - 0.05f, any + 0.05f);

        // Without a camera the same parts facing the camera are assumed, at the viewport's width.
        Assert.InRange(GizmoScreenExtent.Fallback(width, Translate), arrows - 0.01f, arrows + 0.01f);
        Assert.InRange(GizmoScreenExtent.Fallback(width, GizmoScreenExtent.AnyOperation), any - 0.01f, any + 0.01f);
        Assert.InRange(ObjectControlsPlacement.Clearance(ScreenRect.Of(Vector2.Zero, new Vector2(width, height))),
            any + ObjectControlsPlacement.Margin - 0.01f, any + ObjectControlsPlacement.Margin + 0.01f);
    }

    [Fact]
    public void OnAWideScreenObjectControlsClearsTheArrowAndTheRing()
    {
        // 2560 x 1080, where a height-based 8% plus the margin allowed 110.4 px.
        var viewport = ScreenRect.Of(Vector2.Zero, new Vector2(2560, 1080));
        var camera = Front(2560, 1080);
        var radius = GizmoScreenExtent.Radius(camera, Vector3.Zero, GizmoScreenExtent.AnyOperation);
        Assert.NotNull(radius);
        Assert.True(GizmoCameraMath.TryProject(camera, Vector3.Zero, out var point));
        Near(new Vector2(1280, 540), point);
        // The horizontal arrow reaches 128 px (plus its 12 px hit area); the ring 153.6 px (plus 8).
        // (Float rounding puts the ring at 161.59998, so the bound allows 0.01 px.)
        Assert.True(radius >= 128 + 12 && radius >= 153.6f + 8 - 0.01f, $"{radius}");

        var right = ScreenRect.Of(ObjectControlsPlacement.Beside(point, viewport, Size, radius), Size);
        Assert.True(right.Min.X >= point.X + radius + ObjectControlsPlacement.Margin - 0.01f);
        // Where the right does not fit: left of the gizmo, by the same reach.
        var edge = new Vector2(2300, 540);
        var left = ScreenRect.Of(ObjectControlsPlacement.Beside(edge, viewport, Size, radius), Size);
        Assert.True(left.Max.X <= edge.X - radius - ObjectControlsPlacement.Margin + 0.01f);

        // The placement uses the measured reach; without one, the width-based reach (never the old height-based 110.4).
        var placement = new ObjectControlsPlacement();
        placement.Select(Chair);
        Near(new Vector2(1280 + radius!.Value + 24, 540 - 235), placement.Place(point, true, viewport, Size, held: false, radius));
        Assert.True(ObjectControlsPlacement.Clearance(viewport) >= 153.6f + 8 + 24 - 0.01f);
    }

    [Fact]
    public void APerspectiveCameraDrawsTheNearerPartsLargerAndTheReachMeasuresThem()
    {
        // Looking down at the target from above and in front: the ring's near side is nearer the camera than the target.
        var camera = new GizmoCamera(
            Matrix4x4.CreateLookAt(new Vector3(0, 1.5f, 3), Vector3.Zero, Vector3.UnitY),
            Matrix4x4.CreatePerspectiveFieldOfView(1f, 2560f / 1080f, 0.1f, 100f),
            false, Vector2.Zero, new Vector2(2560, 1080));
        var radius = GizmoScreenExtent.Radius(camera, Vector3.Zero, GizmoScreenExtent.AnyOperation);
        Assert.NotNull(radius);
        var facing = GizmoScreenExtent.Fallback(2560, GizmoScreenExtent.AnyOperation);
        Assert.InRange(radius!.Value, facing + 0.5f, facing * 1.1f);
    }

    [Fact]
    public void WithoutAReachInFrontOfTheCameraTheWidthBasedReachIsUsed()
    {
        var camera = Front(2560, 1080);
        var perspective = camera with { Projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, 2560f / 1080f, 0.1f, 100f), Orthographic = false };
        // Behind the camera, or not a point: no reach.
        Assert.Null(GizmoScreenExtent.Radius(perspective, new Vector3(0, 0, 20), GizmoScreenExtent.AnyOperation));
        Assert.Null(GizmoScreenExtent.Radius(camera, new Vector3(float.NaN, 0, 0), GizmoScreenExtent.AnyOperation));
        Assert.Null(GizmoScreenExtent.Radius(camera with { ViewportSize = new Vector2(0, 1080) }, Vector3.Zero, GizmoScreenExtent.AnyOperation));

        var viewport = ScreenRect.Of(Vector2.Zero, new Vector2(2560, 1080));
        var wide = GizmoScreenExtent.Fallback(2560, GizmoScreenExtent.AnyOperation) + ObjectControlsPlacement.Margin;
        Assert.Equal(wide, ObjectControlsPlacement.Clearance(viewport, null));
        Assert.Equal(wide, ObjectControlsPlacement.Clearance(viewport, float.NaN));
        Assert.Equal(wide, ObjectControlsPlacement.Clearance(viewport, 0f));
        Assert.Equal(wide, ObjectControlsPlacement.Clearance(viewport, float.PositiveInfinity));
        Assert.Equal(wide, ObjectControlsPlacement.Clearance(viewport, -5f));
        Assert.Equal(150f + ObjectControlsPlacement.Margin, ObjectControlsPlacement.Clearance(viewport, 150f));
    }

    [Fact]
    public void TheRingPointsFollowImGuizmosAxisOrder()
    {
        // axisPos = (cos, sin, 0) with its components taken from the axis index: ROTATE_Z (0) in XY, ROTATE_Y (1) in XZ, ROTATE_X (2) in YZ.
        Assert.Equal(new Vector3(0.6f, 0.8f, 0), GizmoScreenExtent.RingPoint(0, 0.6f, 0.8f));
        Assert.Equal(new Vector3(0.8f, 0, 0.6f), GizmoScreenExtent.RingPoint(1, 0.6f, 0.8f));
        Assert.Equal(new Vector3(0, 0.6f, 0.8f), GizmoScreenExtent.RingPoint(2, 0.6f, 0.8f));
        Assert.Equal(GizmoScreenExtent.RotateZ >> 1, GizmoScreenExtent.RotateY);
        Assert.Equal(GizmoScreenExtent.RotateZ >> 2, GizmoScreenExtent.RotateX);
    }

    [Fact]
    public void ThePlacementIsClampedToTheViewport()
    {
        var placement = new ObjectControlsPlacement();
        placement.Select(Chair);

        Near(new Vector2(500 + Clearance, 0), placement.Place(new Vector2(500, 100), true, Viewport, Size, held: false));
        var bottom = new ObjectControlsPlacement();
        Near(new Vector2(500 + Clearance, 1080 - 470), bottom.Place(new Vector2(500, 1000), true, Viewport, Size, held: false));
        Assert.False(placement.OffScreen);

        // A window larger than the viewport keeps its top-left corner inside.
        Near(Vector2.Zero, ObjectControlsPlacement.Clamp(new Vector2(-50, -50), Viewport, new Vector2(3000, 2000)));
    }

    [Fact]
    public void ObjectControlsHoldsStillWhileHeldAndWithoutACamera()
    {
        var placement = new ObjectControlsPlacement();
        placement.Select(Chair);

        // No camera on the first frame: the viewport's centre.
        Near(new Vector2(960 - 195, 540 - 235), placement.Place(null, false, Viewport, Size, held: false));
        var first = placement.Place(new Vector2(500, 500), true, Viewport, Size, held: false);
        Near(new Vector2(960 - 195, 540 - 235), first);

        // Hovered, an item active or a popup open: the rectangle the player sees stays put while the target moves.
        Assert.Equal(first, placement.Place(new Vector2(800, 300), true, Viewport, Size, held: true));
        // Then the camera is lost: where it was.
        Assert.Equal(first, placement.Place(null, false, Viewport, Size, held: false));
    }

    [Fact]
    public void AnOffScreenTargetSetsTheNoticeWithoutMovingAnOpenWindow()
    {
        var placement = new ObjectControlsPlacement();
        placement.Select(Chair);
        var at = placement.Place(new Vector2(500, 500), true, Viewport, Size, held: false);
        Assert.Equal(at, placement.Place(new Vector2(2500, 500), true, Viewport, Size, held: false));
        Assert.True(placement.OffScreen);
        Assert.Equal(at, placement.Place(null, true, Viewport, Size, held: false));
        Assert.True(placement.OffScreen);
        Assert.Equal(at, placement.Place(new Vector2(300, 100), true, Viewport, Size, held: false));
        Assert.False(placement.OffScreen);

        // When first opened off screen, use the clamped projection or the right edge.
        var outside = new ObjectControlsPlacement();
        Near(new Vector2(1920 - Clearance - 390, 265), outside.Place(new Vector2(2500, 500), true, Viewport, Size, held: false));
        Assert.True(outside.OffScreen);
        var behind = new ObjectControlsPlacement();
        Near(new Vector2(1920 - 390, 540 - 235), behind.Place(null, true, Viewport, Size, held: false));
        Assert.True(behind.OffScreen);
    }

    [Fact]
    public void OnlyARealDragChangesTheScreenPositionAndNewSelectionsKeepIt()
    {
        var placement = new ObjectControlsPlacement();
        placement.Select(Chair);
        var target = new Vector2(500, 500);
        var at = placement.Place(target, true, Viewport, Size, held: false);
        placement.BeginDrag(at);
        Assert.True(placement.Dragging);
        placement.EndDrag(at + new Vector2(0.25f, 0));
        Assert.False(placement.Dragging);
        Assert.Equal(at, placement.Last);

        placement.BeginDrag(at);
        placement.BeginDrag(at + new Vector2(10, 0));
        var dropped = new Vector2(100, 600);
        placement.EndDrag(dropped);
        Assert.False(placement.Dragging);
        Assert.Equal(dropped, placement.Last);
        Assert.Equal(dropped, placement.Place(new Vector2(550, 450), true, Viewport, Size, held: false));
        placement.Select(Chair);
        Assert.Equal(dropped, placement.Last);
        placement.Select(Lamp);
        Assert.Equal(dropped, placement.Last);
        Assert.Equal(Lamp, placement.TargetId);
        Assert.Equal(dropped, placement.Place(target, true, Viewport, Size, held: false));
    }

    [Fact]
    public void AFieldEditAndCameraMovementLeaveTheWindowAtItsScreenPosition()
    {
        var placement = new ObjectControlsPlacement();
        placement.Select(Chair);
        var at = placement.Place(new Vector2(500, 500), true, Viewport, Size, held: false);
        Assert.Equal(at, placement.Place(new Vector2(700, 400), true, Viewport, Size, held: true));
        placement.EndDrag(at + new Vector2(80, 0)); // No BeginDrag.
        Assert.False(placement.Dragging);
        Assert.Equal(at, placement.Last);
        Assert.Equal(at, placement.Place(new Vector2(700, 400), true, Viewport, Size, held: false, gizmoRadius: 300));
    }

    [Fact]
    public void ADragEndedWhileTheTargetIsOffScreenKeepsTheNewPosition()
    {
        var placement = new ObjectControlsPlacement();
        placement.Select(Chair);
        var at = placement.Place(null, true, Viewport, Size, held: false);
        Assert.True(placement.OffScreen);
        placement.BeginDrag(at);
        placement.EndDrag(new Vector2(300, 300));
        Assert.False(placement.Dragging);
        Assert.Equal(new Vector2(300, 300), placement.Last);
        Assert.Equal(placement.Last, placement.Place(Viewport.Center, true, Viewport, Size, held: false));
    }

    [Fact]
    public void AViewportOrWindowResizeClampsOnlyAsFarAsNeeded()
    {
        var placement = new ObjectControlsPlacement();
        var at = placement.Place(Viewport.Center, true, Viewport, Size, held: false);
        var smaller = ScreenRect.Of(new Vector2(20, 30), new Vector2(900, 800));
        Assert.Equal(at, placement.Place(Vector2.Zero, true, smaller, Size, held: true));
        var clamped = placement.Place(Vector2.Zero, true, smaller, Size, held: false);
        Assert.Equal(new Vector2(smaller.Max.X - Size.X, at.Y), clamped);
        Assert.Equal(smaller.Min, placement.Place(null, false, smaller, new Vector2(960, 900), held: false));
        Assert.Equal(smaller.Min, placement.Place(Viewport.Center, true, Viewport, Size, held: false));
    }

    private static readonly ScreenRect Controls = new(new Vector2(600, 200), new Vector2(990, 670));
    private static readonly ScreenRect MainWindow = new(new Vector2(50, 50), new Vector2(450, 650));

    private static GizmoClaimInputs Inputs(bool pressed = true, Vector2? mouse = null, bool hovered = false, bool active = false,
        bool popup = false, bool firstFrame = false, ScreenRect? now = null, ScreenRect? last = null, ScreenRect[]? others = null) =>
        new(pressed, mouse ?? new Vector2(1500, 900), hovered, active, popup, firstFrame, now, last, others ?? []);

    [Fact]
    public void OnlyAPressIsEverClaimed()
    {
        Assert.False(GizmoInputClaim.Claimed(Inputs(pressed: false, hovered: true, popup: true, firstFrame: true,
            now: Controls, mouse: Controls.Center)));
        Assert.False(GizmoInputClaim.Claimed(Inputs()));
    }

    [Fact]
    public void APopupAnOpeningWindowAHoveredWindowOrAnActiveItemClaimsThePressAnywhere()
    {
        Assert.True(GizmoInputClaim.Claimed(Inputs(popup: true)));
        Assert.True(GizmoInputClaim.Claimed(Inputs(firstFrame: true)));
        Assert.True(GizmoInputClaim.Claimed(Inputs(hovered: true)));
        Assert.True(GizmoInputClaim.Claimed(Inputs(active: true)));
    }

    [Fact]
    public void ObjectControlsClaimsItsRectanglesWithAMarginAndOtherWindowsTheirOwnRectangle()
    {
        var margin = GizmoInputClaim.Margin;
        // This frame's rectangle (as the pre-pass fixed it) and last frame's, each with the margin.
        Assert.True(GizmoInputClaim.Claimed(Inputs(now: Controls, mouse: Controls.Center)));
        Assert.True(GizmoInputClaim.Claimed(Inputs(now: Controls, mouse: Controls.Max + new Vector2(margin - 1))));
        Assert.False(GizmoInputClaim.Claimed(Inputs(now: Controls, mouse: Controls.Max + new Vector2(margin + 1))));
        Assert.True(GizmoInputClaim.Claimed(Inputs(last: Controls, mouse: Controls.Min - new Vector2(margin - 1))));

        // The main window's last rectangle, without a margin.
        Assert.True(GizmoInputClaim.Claimed(Inputs(others: [MainWindow], mouse: MainWindow.Center)));
        Assert.False(GizmoInputClaim.Claimed(Inputs(others: [MainWindow], mouse: MainWindow.Max + new Vector2(1))));
    }

    [Fact]
    public void AWindowNotDrawnLastFrameClaimsTheViewportOnlyWhileItOpens()
    {
        Assert.True(GizmoInputClaim.Opening(1, drawnLast: false));
        Assert.True(GizmoInputClaim.Opening(GizmoInputClaim.OpeningFrames, drawnLast: false));
        // Collapsed (never drawn) after its opening: it stops claiming.
        Assert.False(GizmoInputClaim.Opening(GizmoInputClaim.OpeningFrames + 1, drawnLast: false));
        Assert.False(GizmoInputClaim.Opening(1, drawnLast: true));
        Assert.False(GizmoInputClaim.Opening(0, drawnLast: false));
    }

    [Fact]
    public void AClaimedPressSkipsTheGizmoOnlyWhileTheOverlayIsIdle()
    {
        Assert.True(GizmoInputClaim.SkipGizmo(claimedPress: true, dragging: false));
        // A drag in progress always runs to its end.
        Assert.False(GizmoInputClaim.SkipGizmo(claimedPress: true, dragging: true));
        Assert.False(GizmoInputClaim.SkipGizmo(claimedPress: false, dragging: false));
        Assert.False(GizmoInputClaim.SkipGizmo(claimedPress: false, dragging: true));
    }

    [Fact]
    public void TheWindowTrackerKeepsLastFramesRectanglesAndHandles()
    {
        var tracker = new RscWindowTracker();
        tracker.BeginFrame();
        tracker.Record(RscWindowTracker.Main, 11, MainWindow.Min, MainWindow.Size);
        tracker.Record(RscWindowTracker.ObjectControls, 0, Controls.Min, Controls.Size);
        Assert.False(tracker.DrawnLast(RscWindowTracker.Main));

        tracker.BeginFrame();
        Assert.True(tracker.DrawnLast(RscWindowTracker.Main));
        Assert.Equal(MainWindow, tracker.LastRect(RscWindowTracker.Main));
        Assert.Equal((nint)11, tracker.LastHandle(RscWindowTracker.Main));
        // A zero handle is never offered as a window.
        Assert.Equal<nint>([11], tracker.LastHandles);
        Assert.Equal<ScreenRect>([MainWindow], tracker.LastRectsExcept(RscWindowTracker.ObjectControls));

        // A window not drawn this frame is gone from the next frame's records.
        tracker.BeginFrame();
        Assert.False(tracker.DrawnLast(RscWindowTracker.Main));
        Assert.Null(tracker.LastRect(RscWindowTracker.ObjectControls));
        Assert.Empty(tracker.LastHandles);
    }

    [Fact]
    public void APointerEnteringWhileTheTargetMovesHoldsObjectControlsUnderItsClick()
    {
        // The hold is this frame's observation, not Dalamud's last-frame IsHovered.
        var placement = new ObjectControlsPlacement();
        placement.Select(Chair);
        var shown = ScreenRect.Of(placement.Place(new Vector2(500, 500), true, Viewport, Size, held: false), Size);

        // Next frame: the target moved and the pointer has just entered the window (last frame it was elsewhere, so
        // last frame's hover was false and ImGui's hovered window may not be it yet). The press lands this frame.
        var mouse = shown.Min + new Vector2(20, 20);
        var held = ObjectControlsHold.Held(mouse, shown, hoveredNow: false, itemActive: false, popupOpen: false, gizmoDragging: false);
        Assert.True(held);
        var now = ScreenRect.Of(placement.Place(new Vector2(900, 300), true, Viewport, Size, held), Size);

        // The window stays where the player sees it, and the press inside it is claimed (no gizmo drag starts).
        Assert.Equal(shown, now);
        Assert.True(GizmoInputClaim.Claimed(Inputs(mouse: mouse, now: now, last: shown)));

        // Even with no hover observation the press still lands on the same rectangle.
        var unheld = new ObjectControlsPlacement();
        unheld.Select(Chair);
        unheld.Place(new Vector2(500, 500), true, Viewport, Size, held: false);
        Assert.True(ScreenRect.Of(unheld.Place(new Vector2(900, 300), true, Viewport, Size, held: false), Size).Contains(mouse));
    }

    [Fact]
    public void ThisFramesHoverActiveItemOrPopupHoldsAndAPointerBeyondTheMarginDoesNot()
    {
        var shown = Controls;
        var outside = shown.Max + new Vector2(GizmoInputClaim.Margin + 1);
        Assert.True(ObjectControlsHold.Held(shown.Max + new Vector2(GizmoInputClaim.Margin - 1), shown, false, false, false, false));
        Assert.False(ObjectControlsHold.Held(outside, shown, false, false, false, false));
        Assert.True(ObjectControlsHold.Held(outside, shown, hoveredNow: true, false, false, false));
        Assert.True(ObjectControlsHold.Held(outside, shown, false, itemActive: true, false, false));
        Assert.True(ObjectControlsHold.Held(outside, shown, false, false, popupOpen: true, false));
        // Not drawn yet (first frame of an opening): nothing to hold.
        Assert.False(ObjectControlsHold.Held(outside, null, false, false, false, false));
    }

    [Fact]
    public void AGizmoDragPassingOverObjectControlsKeepsTheWindowStillWithoutClaimingThePointer()
    {
        // The gizmo owns this drag until release, even over the stationary window.
        var placement = new ObjectControlsPlacement();
        placement.Select(Chair);
        var shown = ScreenRect.Of(placement.Place(new Vector2(500, 500), true, Viewport, Size, held: false), Size);
        var mouse = shown.Min + new Vector2(5, 200);

        var held = ObjectControlsHold.Held(mouse, shown, hoveredNow: false, itemActive: false, popupOpen: false, gizmoDragging: true);

        Assert.False(held);
        Assert.Equal(shown.Min, placement.Place(new Vector2(560, 500), true, Viewport, Size, held));
        // Its own active item or popup still holds it during a drag (those are the player's controls in it).
        Assert.True(ObjectControlsHold.Held(mouse, shown, false, itemActive: true, false, gizmoDragging: true));
        Assert.True(ObjectControlsHold.Held(mouse, shown, false, false, popupOpen: true, gizmoDragging: true));
    }

    [Fact]
    public void ControlsMeasureExpandableContentAndRespectManualHeightScaleAndViewport()
    {
        var model = new ObjectPanelHeight();
        Vector2 Size(int selection = 1, float? top = null) =>
            model.Size(selection, RscObjectKind.Furniture, 1, new(1000, 800), top);
        model.Measure(1, 320, 1);
        Assert.Equal(new Vector2(408, 320), Size());
        model.Measure(1, 610, 1);
        Assert.Equal(new Vector2(408, 610), Size());
        Assert.Equal(new Vector2(408, 200), Size(top: 600));
        model.Resize(280, 1, 800);
        model.Measure(1, 700, 1);
        Assert.Equal(new Vector2(408, 280), Size());
        Assert.Equal(new Vector2(816, 560), model.Size(1, RscObjectKind.Light, 2, new(900, 800)));
        Assert.Equal(new Vector2(300, 100), model.Size(1, RscObjectKind.Actor, 1, new(300, 100)));
        model.Automatic();
        Assert.Equal(new Vector2(408, 700), Size());
        model.Resize(190, 1, 800);
        model.Measure(2, 510, 1);
        Assert.Equal(new Vector2(408, 510), Size(2));
    }

    [Fact]
    public void FixedControlsUseTheActualReportedInputRectangleAndKeepTheirDraggedPosition()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "RSyncStageCraft", "Ui", "ObjectControlsWindow.cs"));
        Assert.Contains("ImGuiWindowFlags.NoCollapse", source, StringComparison.Ordinal);
        Assert.Contains("ImGuiWindowFlags.NoResize", source, StringComparison.Ordinal);
        Assert.Contains("SizeCondition = ImGuiCond.Always;", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ImGuiWindowFlags.NoMove", source, StringComparison.Ordinal);
        var placement = new ObjectControlsPlacement();
        placement.Select(Chair);
        var position = placement.Place(Viewport.Center, true, Viewport, Size, held: false);
        var tracker = new RscWindowTracker();
        tracker.Record(RscWindowTracker.ObjectControls, 11, position, Size);
        tracker.BeginFrame();
        // Like the main window, a collapsed window is begun but its editor isn't drawn.
        var bar = ScreenRect.Of(position, new Vector2(Size.X, 22));
        tracker.ObserveBegun(RscWindowTracker.ObjectControls, ((nint)11, bar.Min, bar.Size));
        tracker.BeginFrame();
        var last = tracker.LastRect(RscWindowTracker.ObjectControls);
        Assert.Equal(bar, last);
        Assert.False(GizmoInputClaim.Opening(2, tracker.DrawnLast(RscWindowTracker.ObjectControls)));
        var next = ScreenRect.Of(placement.Place(null, true, Viewport, bar.Size, held: false), bar.Size);
        Assert.Equal(bar, next);
        Assert.True(GizmoInputClaim.Claimed(Inputs(mouse: bar.Center, now: next, last: last)));
        Assert.False(GizmoInputClaim.Claimed(Inputs(mouse: position + Size / 2, now: next, last: last)));
        placement.BeginDrag(position);
        var moved = new Vector2(130, 190);
        placement.EndDrag(moved);
        Assert.Equal(moved, placement.Place(Viewport.Center, true, Viewport, Size, held: false));
        Assert.Equal(Chair, placement.TargetId);
    }

    [Fact]
    public void ACollapsedMainWindowClaimsItsTitleBarAndNotTheWholeViewport()
    {
        // Dalamud skips Draw for a collapsed window; the plugin records the window
        // ImGui began, at its current (title-bar) size, after the windows.
        var titleBar = new ScreenRect(new Vector2(50, 50), new Vector2(450, 72));
        var tracker = new RscWindowTracker();
        for (var frame = 1; frame <= GizmoInputClaim.OpeningFrames + 3; frame++)
        {
            tracker.BeginFrame();
            // The opening frames claim the viewport only while the window was not seen last frame.
            var opening = GizmoInputClaim.Opening(frame, tracker.DrawnLast(RscWindowTracker.Main));
            Assert.Equal(frame == 1, opening);
            if (frame > 1)
            {
                Assert.Equal(titleBar, tracker.LastRect(RscWindowTracker.Main));
                var others = tracker.LastRectsExcept(RscWindowTracker.ObjectControls).ToArray();
                Assert.True(GizmoInputClaim.Claimed(Inputs(mouse: titleBar.Center, others: others)));
                Assert.False(GizmoInputClaim.Claimed(Inputs(mouse: new Vector2(1500, 900), others: others)));
                Assert.Equal<nint>([21], tracker.LastHandles);
            }
            // Collapsed: no Draw, so no Record; the after-windows observation keeps it.
            tracker.ObserveBegun(RscWindowTracker.Main, ((nint)21, titleBar.Min, titleBar.Size));
        }
    }

    [Fact]
    public void TheAfterWindowsObservationNeverOverridesADrawnWindowOrKeepsAClosedOne()
    {
        var tracker = new RscWindowTracker();
        tracker.BeginFrame();
        tracker.Record(RscWindowTracker.Main, 11, MainWindow.Min, MainWindow.Size);
        tracker.ObserveBegun(RscWindowTracker.Main, ((nint)99, Vector2.Zero, new Vector2(10, 10)));
        // Not begun this frame (closed) or no handle: nothing is recorded.
        tracker.ObserveBegun(RscWindowTracker.ObjectControls, null);
        tracker.ObserveBegun("other", ((nint)0, Vector2.Zero, new Vector2(10, 10)));

        tracker.BeginFrame();
        Assert.Equal(MainWindow, tracker.LastRect(RscWindowTracker.Main));
        Assert.Equal((nint)11, tracker.LastHandle(RscWindowTracker.Main));
        Assert.False(tracker.DrawnLast(RscWindowTracker.ObjectControls));
        Assert.False(tracker.DrawnLast("other"));
    }

    [Fact]
    public void AListScrollsASelectionMadeElsewhereIntoViewOnce()
    {
        var follow = new ListFollow();
        const float pitch = 26f;
        const float visible = 5 * pitch;

        // Row 7 of a scrolled-to-top list: scrolled to once.
        Assert.Equal(7 * pitch, follow.Due(1, 7, pitch, 0, visible));
        Assert.Null(follow.Due(1, 7, pitch, 0, visible));

        Assert.Null(follow.Due(2, 2, pitch, 0, visible));
        // A selection in the other list (not in this one): nothing, and it is not retried later.
        Assert.Null(follow.Due(3, -1, pitch, 0, visible));
        Assert.Null(follow.Due(3, 9, pitch, 0, visible));

        Assert.Equal(4 * pitch, ListFollow.Into(4, pitch, 120, visible));
        Assert.Null(ListFollow.Into(4, pitch, 10, visible));
        Assert.Equal(0f, ListFollow.Into(0, pitch, 10, visible));
    }

    /// <summary>A recording stand-in for Dalamud's ImGuizmo, with another plugin's interaction in its shared state.</summary>
    private sealed class RecordingGizmo : IGizmoNative
    {
        internal List<string> Calls { get; } = [];

        internal bool Using { get; set; }

        internal bool Over { get; set; }

        internal bool Changes { get; set; }

        /// <summary>Another plugin's drag in ImGuizmo's shared state, cleared only by disabling ImGuizmo.</summary>
        internal bool OtherOwnersInteraction { get; set; } = true;

        public void SetId(int id) => Calls.Add($"SetId {id}");

        public void SetDrawList(nint drawList) => Calls.Add($"SetDrawList {drawList}");

        public void SetOrthographic(bool orthographic) => Calls.Add($"SetOrthographic {orthographic}");

        public void SetRect(float x, float y, float width, float height) => Calls.Add($"SetRect {x} {y} {width} {height}");

        public void BeginFrame() => Calls.Add("BeginFrame");

        public void EnableInput() => Calls.Add("EnableInput");

        public bool Manipulate(ref Matrix4x4 view, ref Matrix4x4 projection, int operation, ref Matrix4x4 matrix, bool local)
        {
            Calls.Add(local ? $"Local {operation}" : $"Manipulate {operation}");
            if (Changes)
                matrix.M41 += 1;
            return Changes;
        }

        public bool IsUsing()
        {
            Calls.Add("IsUsing");
            return Using;
        }

        public bool IsOver()
        {
            Calls.Add("IsOver");
            return Over;
        }
    }

    [Fact]
    public void GizmoRestoresSharedIdOnException()
    {
        var native = new RecordingGizmo();
        var matrix = Matrix4x4.Identity;
        Assert.Throws<InvalidOperationException>(() =>
            GizmoPass.Run(native, 42, 7, Camera, 3, ref matrix, () => throw new InvalidOperationException()));
        Assert.Equal("SetId -1", native.Calls.Last());
        Assert.True(native.OtherOwnersInteraction);
    }

    private static readonly GizmoCamera Camera = new(Matrix4x4.Identity, Matrix4x4.Identity, false, new Vector2(1, 2), new Vector2(3, 4));

    [Fact]
    public void LocalModeIsPassedForThisManipulationOnly()
    {
        var native = new RecordingGizmo();
        var matrix = Matrix4x4.Identity;
        GizmoPass.Run(native, 42, 7, Camera, 3, ref matrix, local: true);
        Assert.Contains("Local 3", native.Calls);
        native.Calls.Clear();
        GizmoPass.Run(native, 42, 7, Camera, 3, ref matrix);
        Assert.Contains("Manipulate 3", native.Calls);
    }

    /// <summary>One overlay frame as the overlays run it: the claim first, then the pass.</summary>
    private static GizmoPassResult? Frame(RecordingGizmo native, bool claimedPress, bool dragging, Action? before = null)
    {
        if (GizmoInputClaim.SkipGizmo(claimedPress, dragging))
            return null;
        var matrix = Matrix4x4.Identity;
        return GizmoPass.Run(native, 42, 7, Camera, 3, ref matrix, before);
    }

    [Fact]
    public void TheGizmoPassMakesTheOverlaysCallsInTheirOrder()
    {
        var native = new RecordingGizmo();
        var matrix = Matrix4x4.Identity;

        var result = GizmoPass.Run(native, 42, 7, Camera, 3, ref matrix, () => native.Calls.Add("outline"));

        Assert.Equal<string>(
            ["SetId 42", "SetDrawList 7", "SetOrthographic False", "SetRect 1 2 3 4", "BeginFrame", "EnableInput", "outline",
                "Manipulate 3", "IsUsing", "IsOver", "SetId -1"],
            native.Calls);
        Assert.Equal(new GizmoPassResult(false, false, false), result);
    }

    [Fact]
    public void WhileTheGizmoIsUsedIsOverIsNotAskedAndTheChangeReachesTheMatrix()
    {
        var native = new RecordingGizmo { Using = true, Changes = true };
        var matrix = Matrix4x4.Identity;

        var result = GizmoPass.Run(native, 42, 7, Camera, 1, ref matrix);

        Assert.DoesNotContain("IsOver", native.Calls);
        Assert.Equal(new GizmoPassResult(true, true, true), result);
        Assert.Equal(1f, matrix.M41);

        var hovered = new RecordingGizmo { Over = true };
        Assert.Equal(new GizmoPassResult(false, false, true), GizmoPass.Run(hovered, 42, 7, Camera, 1, ref matrix));
    }

    [Fact]
    public void AClaimedPressMakesNoImGuizmoCallAndLeavesAnotherPluginsInteraction()
    {
        // No Enable(false), and no call at all on a claimed press while idle.
        var native = new RecordingGizmo();

        Assert.Null(Frame(native, claimedPress: true, dragging: false));

        Assert.Empty(native.Calls);
        Assert.True(native.OtherOwnersInteraction);
    }

    [Fact]
    public void ADragInProgressRunsThroughAClaimedPress()
    {
        var native = new RecordingGizmo { Using = true };

        var result = Frame(native, claimedPress: true, dragging: true);

        Assert.NotNull(result);
        Assert.True(result.Value.InUse);
        Assert.Contains("Manipulate 3", native.Calls);
        Assert.Single(native.Calls, call => call == "EnableInput");
        Assert.True(native.OtherOwnersInteraction);
    }

    [Fact]
    public void TheSeamOffersNoWayToDisableImGuizmo()
    {
        var methods = typeof(IGizmoNative).GetMethods();
        Assert.Equal<string>(
            ["BeginFrame", "EnableInput", "IsOver", "IsUsing", "Manipulate", "SetDrawList", "SetId", "SetOrthographic", "SetRect"],
            methods.Select(method => method.Name).Order(StringComparer.Ordinal));
        Assert.Empty(typeof(IGizmoNative).GetMethod(nameof(IGizmoNative.EnableInput))!.GetParameters());
        Assert.DoesNotContain(methods, method => method.Name.Contains("Disable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OnlyTheSeamCallsImGuizmoAndEveryEnablePassesTrue()
    {
        var root = RepositoryRoot();
        var plugin = Path.Combine(root, "src", "RSyncStageCraft");
        var calls = new Regex(@"\bImGuizmo\.\w+\s*\(", RegexOptions.CultureInvariant);
        var enable = new Regex(@"\bImGuizmo\.Enable\s*\(\s*(?<value>[^)]*)\)", RegexOptions.CultureInvariant);
        var callers = new List<string>();
        var enables = new List<string>();
        foreach (var file in Directory.EnumerateFiles(plugin, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                continue;
            var text = File.ReadAllText(file);
            if (calls.IsMatch(text))
                callers.Add(Path.GetFileName(file));
            enables.AddRange(enable.Matches(text).Select(match => match.Groups["value"].Value.Trim()));
        }

        Assert.Equal<string>(["GizmoNative.cs"], callers);
        Assert.Equal<string>(["true"], enables);
    }

    [Fact]
    public void ObjectControlsUsesTheTitleBarXAndKeepsEscAndIsNeverPinnedOrClickThrough()
    {
        var ui = Path.Combine(RepositoryRoot(), "src", "RSyncStageCraft", "Ui");
        var source = File.ReadAllText(Path.Combine(ui, "ObjectControlsWindow.cs"));
        foreach (var line in new[] { "ShowCloseButton = true;", "RespectCloseHotkey = true;", "AllowPinning = false;",
                     "AllowClickthrough = false;", "AllowBackgroundBlur = false;", "PositionCondition = ImGuiCond.Always;" })
            Assert.Contains(line, source, StringComparison.Ordinal);
        foreach (var line in new[] { "ShowCloseButton = false", "AllowPinning = true", "AllowClickthrough = true", "RespectCloseHotkey = false", "rsc-object-controls-close" })
            Assert.DoesNotContain(line, source, StringComparison.Ordinal);
        var state = File.ReadAllText(Path.Combine(ui, "ImGuiWindowState.cs"));
        Assert.Contains("Pressed() => ImGui.IsMouseClicked(ImGuiMouseButton.Left)", state, StringComparison.Ordinal);
        Assert.Contains("Pressed() && ImGuiP.GetActiveID() == ImGui.GetID(\"#CLOSE\")", state, StringComparison.Ordinal);
        Assert.Matches(@"if \(ImGuiWindowState\.TitleBarClosePressed\(\)\)\s*\{\s*CloseNow\(\);\s*return;\s*\}", source);
        Assert.Equal(5, ActorWindow.VisibleRows);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RSyncStageCraft-Client.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
