using System.Numerics;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class PrecisionEditorTests
{
    private static readonly EditContext Target = new(new(Guid.NewGuid()), new(128, null), 1, 2, new(3));

    [Fact]
    public void HumanContextUsesSceneIdentityWithoutExplicitLocation()
    {
        var here = new SceneLocation(128, null);
        var actor = new HumanActorState(Target.ObjectId, Target.Revision, new("self"), LocationScenes.SceneFor(here),
            new string('a', 64), default, 1, HumanWeaponVisibility.Hidden);
        Assert.Null(actor.Location);
        Assert.True(EditControls.Here(actor, here));
        Assert.False(EditControls.Here(actor, new SceneLocation(129, null)));
        Assert.False(EditControls.Here(actor, null));
        Assert.False(EditControls.Here(null, here));
    }

    [Fact]
    public void LocksFollowTheSelectionAndExpireEvenOnReselectionOfTheSameId()
    {
        var gizmo = new GizmoToggle();
        Assert.False(gizmo.LocalAxes);
        gizmo.Observe(Target.ObjectId, 1, 1);
        var locks = new AxisLocks(true, false, true);
        gizmo.Locks = locks;
        gizmo.Observe(Target.ObjectId, 1, 1);
        Assert.Equal(locks, gizmo.Locks);
        gizmo.Observe(Target.ObjectId, 2, 1);
        Assert.Equal(default, gizmo.Locks);
        gizmo.Locks = locks;
        gizmo.Observe(Target.ObjectId, 2, 2);
        Assert.Equal(default, gizmo.Locks);
        gizmo.Locks = locks;
        gizmo.Observe(new RscObjectId(Guid.NewGuid()), 2, 2);
        Assert.Equal(default, gizmo.Locks);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void WorldLocksSurviveLocalAxisMotionAndShift(bool snap, bool bypass)
    {
        var p = new BuildingPreferences { SnapPosition = snap, Distance = 1f };
        var locks = new AxisLocks(true, true, false);
        var start = new Vector3(1, 2, 3);
        var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4);
        var diagonal = Vector3.Transform(Vector3.UnitZ, yaw);
        var raw = start + .6f * diagonal + Vector3.UnitY;
        var result = locks.Apply(start, p.Snap(start, yaw, raw, yaw, bypass, true).Position);
        Assert.Equal(start.X, result.X);
        Assert.Equal(start.Y, result.Y);
        Assert.Equal(snap && !bypass ? start.Z + diagonal.Z : raw.Z, result.Z, 5);
    }

    [Fact]
    public void SmoothWheelAccumulatesWholeStepsOnceAndWrapsFacing()
    {
        var gesture = new WheelGesture();
        var value = 355f;
        for (var frame = 1; frame <= 4; frame++)
        {
            gesture.BeginFrame(Target, 1, frame);
            Assert.Equal(frame == 4, gesture.Adjust("bar", ref value, .25f, 15, true));
            Assert.False(gesture.Adjust("bar", ref value, 1, 15, true));
            gesture.EndFrame();
        }
        Assert.Equal(10f, value, 3);
        gesture.BeginFrame(Target, 1, 5);
        Assert.True(gesture.Adjust("bar", ref value, -2, 15, true));
        Assert.Equal(340f, value, 3);
    }

    [Fact]
    public void FractionalWheelTravelCannotTransferBetweenContexts()
    {
        var gesture = new WheelGesture();
        var value = 1f;
        void Half(EditContext? context, int frame, int selection, string id)
        {
            gesture.BeginFrame(context, selection, frame);
            Assert.False(gesture.Adjust(id, ref value, .5f, .25f, false));
            gesture.EndFrame();
        }
        Half(Target, 1, 1, "x");
        Half(Target, 2, 1, "y");
        Half(Target, 3, 2, "y");
        Half(Target with { Revision = new(4) }, 4, 2, "y");
        Half(Target, 5, 2, "y");
        Half(Target, 7, 2, "y");
        gesture.BeginFrame(Target, 2, 8);
        gesture.EndFrame();
        Half(Target, 9, 2, "y");
        gesture.BeginFrame(Target, 2, 10);
        Assert.True(gesture.Adjust("y", ref value, .5f, .25f, false));
        Assert.Equal(1.25f, value);
    }

    [Fact]
    public void ReleasingCtrlCommitsOnceAndEscDiscards()
    {
        var edit = new EditCommitSession();
        EditStep Frame(bool ctrl, bool escape = false)
        {
            Assert.False(edit.Observe(Target));
            return edit.Step(Target, new EditSignals(ctrl ? "x" : null, [], ctrl ? ["x"] : [], escape, ctrl));
        }
        Assert.Equal(new EditStep(EditDecision.None, true), Frame(true));
        Assert.Equal(new EditStep(EditDecision.None, true), Frame(true));
        Assert.Equal(new EditStep(EditDecision.Commit, false), Frame(false));
        Assert.Equal(EditStep.Nothing, Frame(false));
        Assert.Equal(new EditStep(EditDecision.None, true), Frame(true));
        Assert.Equal(EditStep.Cancelled, Frame(false, true));
    }
}
