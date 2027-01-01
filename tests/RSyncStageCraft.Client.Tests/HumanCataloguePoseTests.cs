using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Tests;

public sealed partial class HumanCatalogueSpawnTests
{
    private long poseTime;

    private static readonly HumanActorPlacement Shared = new(new(118, 12, -57), 0.75f);

    private (HumanActorBaseline Actor, Timeline Port) SpawnShared()
    {
        var actor = Baseline();
        Assert.True(actor.Spawn(Plan() with { Placement = Shared }));
        RunUntil(actor, HumanActorPhase.Visible);
        Assert.Equal(HumanActorPhase.Visible, actor.Phase);
        var obj = scene.At(200);
        Assert.Equal(Shared, scene.ReadPlacement(obj.Address));
        Assert.Equal(Shared, scene.ReadDrawnPlacement(obj.Address));
        return (actor, new Timeline(obj.Address, drawObject));
    }

    [Theory]
    [InlineData(0.05f)]
    [InlineData(-0.05f)]
    public void StableLocalHeightNeedsVisibleAndDefaultProofAndNeverMovesTheActor(float height)
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        obj.Position += System.Numerics.Vector3.UnitY * height;
        var local = obj.Position;
        actor.FollowPose(port, "idle", Shared, () => true);
        poseTime = 999;
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Empty(port.Steps);
        poseTime++;
        actor.FollowPose(port, "idle", Shared, () => true);
        Assert.False(actor.NeedsPose("idle"));
        actor.FollowPose(port, "chair", Shared, () => true);
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Equal(new[] { PoseStep.Lock, PoseStep.Override, PoseStep.Play }, port.Steps);
        Assert.Equal(643, port.Primary);
        Assert.Null(actor.PoseNotice);
        Assert.Equal(local, obj.Position);
        Assert.Equal(Shared, scene.ReadDrawnPlacement(obj.Address));
        Assert.Single(scene.Calls, x => x == "place 200");
        Assert.DoesNotContain("place drawn 200", scene.Calls);
        var moved = Shared with { Position = Shared.Position + System.Numerics.Vector3.UnitY };
        Assert.True(actor.Move(moved));
        poseTime += 200;
        actor.FollowPose(port, "idle", moved, () => true);
        actor.FollowPose(port, "idle", moved, () => true);
        Assert.Equal(6, port.Steps.Count);
        Assert.Null(actor.PoseNotice);
        Assert.True(actor.Remove());
    }

    [Theory]
    [InlineData("x")]
    [InlineData("z")]
    [InlineData("large")]
    [InlineData("draw follows actor")]
    [InlineData("draw lost")]
    [InlineData("draw yaw")]
    [InlineData("default lost")]
    [InlineData("default changed")]
    [InlineData("yaw")]
    [InlineData("drift")]
    [InlineData("late")]
    [InlineData("missed reveal")]
    [InlineData("authority")]
    [InlineData("different revision")]
    public void SharedDisplacementCannotBecomeAnArbitraryLocalAnchor(string problem)
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        var y = System.Numerics.Vector3.UnitY;
        if (problem != "late") obj.Position += y * 0.05f;
        switch (problem)
        {
            case "x": obj.Position += System.Numerics.Vector3.UnitX * 0.001f; break;
            case "z": obj.Position += System.Numerics.Vector3.UnitZ * 0.001f; break;
            case "large": obj.Position += y * 0.1f; break;
            case "draw follows actor": obj.DrawnPosition = obj.Position; break;
            case "default lost": scene.MissingOrigin = true; break;
            case "yaw": obj.Rotation += 0.02f; break;
            case "missed reveal": actor.OnFrameworkUpdate(); break;
        }
        actor.FollowPose(port, "idle", Shared, () => problem != "authority");
        poseTime = 1000;
        switch (problem)
        {
            case "draw lost": scene.DrawnReadFails = true; break;
            case "draw yaw": obj.DrawnRotation += 0.02f; break;
            case "default changed": obj.Origin = Shared with { Rotation = 0 }; break;
            case "drift": obj.Position += y * 0.02f; break;
            case "late": obj.Position += y * 0.05f; break;
        }
        var target = problem == "different revision" ? Shared with { Position = obj.Position } : Shared;
        actor.FollowPose(port, "chair", target, () => true);
        if (problem == "draw follows actor")
        {
            // A coherent new sample must remain stable. A second displacement is unsafe.
            Assert.Empty(port.Steps);
            Assert.Contains("Checking", actor.PoseNotice);
            obj.Position += y * 0.02f;
            obj.DrawnPosition = obj.Position;
            poseTime += 100;
            actor.FollowPose(port, "chair", target, () => true);
        }
        Assert.Contains(problem == "different revision" ? "placement revision" : "position changed", actor.PoseNotice);
        if (problem == "draw follows actor") Assert.Contains("model with actor", actor.PoseNotice);
        Assert.DoesNotContain("118", actor.PoseNotice);
        Assert.DoesNotContain("-57", actor.PoseNotice);
        Assert.Empty(port.Steps);
        Assert.False(actor.NeedsPose("chair"));
    }

    [Theory]
    [InlineData("draw")]
    [InlineData("origin")]
    [InlineData("slot")]
    [InlineData("movement")]
    public void LosingAnyAnchorEvidenceBetweenStepsStopsPlayback(string problem)
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        obj.Position += System.Numerics.Vector3.UnitY * 0.04f;
        actor.FollowPose(port, "idle", Shared, () => true);
        poseTime = 1000;
        port.After = _ =>
        {
            if (problem == "draw") obj.DrawnPosition = obj.Position;
            if (problem == "origin") scene.MissingOrigin = true;
            if (problem == "slot") scene.Replace(200);
            if (problem == "movement") obj.Position += System.Numerics.Vector3.UnitY * 0.02f;
        };
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Equal(new[] { PoseStep.Lock }, port.Steps);
        Assert.Contains("(lock)", actor.PoseNotice);
        Assert.False(actor.NeedsPose("sleep"));
    }


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HeightCanSettleBackOnlyBeforeFirstValidation(bool early)
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        obj.Position += System.Numerics.Vector3.UnitY * 0.04f;
        actor.FollowPose(port, "idle", Shared, () => true);
        if (early) obj.Position = Shared.Position;
        poseTime = 1000;
        actor.FollowPose(port, "idle", Shared, () => true);
        Assert.Null(actor.PoseNotice);
        obj.Position = Shared.Position;
        actor.FollowPose(port, "chair", Shared, () => true);
        if (early)
        {
            Assert.Null(actor.PoseNotice);
            Assert.Equal(643, port.Primary);
        }
        else
        {
            Assert.Empty(port.Steps);
            Assert.Contains("sample changed", actor.PoseNotice);
        }
    }

    [Fact]
    public void RedrawCannotInheritAPreviousHeightSample()
    {
        var (actor, port) = SpawnShared();
        scene.At(200).Position += System.Numerics.Vector3.UnitY * 0.05f;
        actor.FollowPose(port, "idle", Shared, () => true);
        poseTime = 1000;
        actor.FollowPose(port, "idle", Shared, () => true);
        Assert.Null(actor.PoseNotice);
        port.Draw = drawObject = 0x7100;
        actor.OnFrameworkUpdate();
        RunUntil(actor, HumanActorPhase.Visible);
        Assert.Equal(HumanActorPhase.Visible, actor.Phase);
        actor.FollowPose(port, "chair", Shared, () => true);
        poseTime += 1000;
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Empty(port.Steps);
        Assert.Contains("sample none", actor.PoseNotice);
    }

    [Theory]
    [InlineData(-0.595f, true)]
    [InlineData(-0.595f, false)]
    [InlineData(0.595f, true)]
    [InlineData(1.5f, false)]
    [InlineData(0.047f, true)]
    [InlineData(0.047f, false)]
    [InlineData(-0.06f, false)]
    public void SharedHumanUsesSettledPositionWithoutTouchingPlacement(float y, bool beforeReveal)
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        var local = Shared.Position + System.Numerics.Vector3.UnitY * y;
        if (beforeReveal) obj.Position = obj.DrawnPosition = local;
        actor.FollowPose(port, "idle", Shared, () => true);
        obj.Position = obj.DrawnPosition = local;
        poseTime = 1000;
        actor.FollowPose(port, "idle", Shared, () => true);
        Assert.Contains("Checking", actor.PoseNotice);
        poseTime += 99;
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Empty(port.Steps);
        Assert.Equal(0, port.Reads);
        poseTime++;
        actor.FollowPose(port, "chair", Shared, () => true);
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Equal(new[] { PoseStep.Lock, PoseStep.Override, PoseStep.Play }, port.Steps);
        Assert.False(actor.NeedsPose("chair"));
        Assert.Equal(643, port.Primary);
        Assert.Null(actor.PoseNotice);
        Assert.Equal(local, obj.Position);
        Assert.Equal(local, obj.DrawnPosition);
        Assert.Equal(Shared, obj.Origin);
        Assert.Single(scene.Calls, x => x == "place 200");
        Assert.DoesNotContain("place drawn 200", scene.Calls);

        var moved = Shared with { Position = Shared.Position + System.Numerics.Vector3.UnitX, Rotation = -0.5f };
        Assert.True(actor.Move(moved));
        Assert.Equal(moved.Position, obj.DrawnPosition);
        obj.Position = obj.DrawnPosition = moved.Position + System.Numerics.Vector3.UnitY * 0.032f;
        actor.FollowPose(port, "chair", moved, () => true);
        poseTime += 150;
        actor.FollowPose(port, "chair", moved, () => true);
        Assert.Equal(3, port.Steps.Count);
        poseTime += 100;
        actor.FollowPose(port, "chair", moved, () => true);
        Assert.False(actor.NeedsPose("chair"));
        Assert.Equal(3, port.Steps.Count);
        actor.FollowPose(port, "idle", moved, () => true);
        actor.FollowPose(port, "idle", moved, () => true);
        Assert.Equal(6, port.Steps.Count);
        Assert.Null(actor.PoseNotice);
        Assert.Equal(moved, obj.Origin);
        Assert.True(actor.Remove());
    }

    [Theory]
    [InlineData("lockstep")]
    [InlineData("origin")]
    [InlineData("model")]
    [InlineData("slot")]
    [InlineData("facing")]
    [InlineData("reset")]
    [InlineData("between")]
    [InlineData("slot between")]
    [InlineData("superseded")]
    public void SettledAnchorCannotBeReplacedByLaterMovement(string change)
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        var dy = System.Numerics.Vector3.UnitY;
        actor.FollowPose(port, "idle", Shared, () => true);
        obj.Position = obj.DrawnPosition = Shared.Position + dy * 0.047f;
        poseTime = 1000;
        actor.FollowPose(port, "idle", Shared, () => true);
        poseTime += 100;
        actor.FollowPose(port, "idle", Shared, () => true);
        Assert.Null(actor.PoseNotice);
        switch (change)
        {
            case "lockstep": obj.Position = obj.DrawnPosition += dy * 0.018f; break;
            case "origin": scene.MissingOrigin = true; break;
            case "model": obj.DrawnPosition += dy * 0.018f; break;
            case "slot": scene.Replace(200); break;
            case "facing": obj.Rotation = obj.DrawnRotation = 0; break;
            case "reset": obj.Position = obj.DrawnPosition = Shared.Position; break;
            case "between": port.After = _ => obj.Position = obj.DrawnPosition += dy * 0.02f; break;
            case "slot between": port.After = _ => scene.Replace(200); break;
        }
        actor.FollowPose(port, "chair", Shared, () => change != "superseded");
        if (change == "superseded")
        {
            Assert.Empty(port.Steps);
            actor.FollowPose(port, "idle", Shared, () => true);
            Assert.Null(actor.PoseNotice);
        }
        else
        {
            if (change.Contains("between")) Assert.Equal(new[] { PoseStep.Lock }, port.Steps);
            else Assert.Empty(port.Steps);
            Assert.Contains("paused", actor.PoseNotice);
            Assert.False(actor.NeedsPose("sleep"));
        }
    }

    [Theory]
    [InlineData("large")]
    [InlineData("horizontal")]
    [InlineData("lost origin")]
    [InlineData("wrong facing")]
    [InlineData("missing model")]
    [InlineData("late")]
    public void SettlingNeverExcusesUnprovenCoordinates(string test)
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        actor.FollowPose(port, "idle", Shared, () => true);
        poseTime += 1000;
        if (test == "late") actor.FollowPose(port, "idle", Shared, () => true);
        obj.Position = obj.DrawnPosition = Shared.Position + (test == "horizontal"
            ? System.Numerics.Vector3.UnitX * 0.047f
            : System.Numerics.Vector3.UnitY * (test == "large" ? 1 : 0.047f));
        if (test == "large")
        {
            // A large vertical displacement alone is not proof of drift. Refuse
            // movement after taking the sample, even with a valid origin.
            actor.FollowPose(port, "chair", Shared, () => true);
            Assert.Empty(port.Steps);
            Assert.Contains("Checking", actor.PoseNotice);
            obj.DrawnPosition = obj.Position += System.Numerics.Vector3.UnitY * 0.02f;
            poseTime += 100;
        }
        if (test == "lost origin") scene.MissingOrigin = true;
        if (test == "wrong facing") obj.DrawnRotation = -1;
        if (test == "missing model") scene.DrawnReadFails = true;
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Contains("position changed", actor.PoseNotice);
        Assert.Empty(port.Steps);
        Assert.False(actor.NeedsPose("chair"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ModelMustStayInsideTheSameBoundsAtConfirmationAndEveryStep(bool lateral, bool duringWrite)
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        actor.FollowPose(port, "idle", Shared, () => true);
        obj.Position = obj.DrawnPosition = Shared.Position + System.Numerics.Vector3.UnitY * 0.095f;
        poseTime += 1000;
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Empty(port.Steps);
        void Shift() => obj.DrawnPosition += (lateral ? System.Numerics.Vector3.UnitX :
            System.Numerics.Vector3.UnitY) * 0.008f;
        if (duringWrite) port.After = _ => Shift();
        else Shift();
        poseTime += 100;
        actor.FollowPose(port, "chair", Shared, () => true);
        if (duringWrite) Assert.Equal(new[] { PoseStep.Lock }, port.Steps);
        else Assert.Empty(port.Steps);
        Assert.False(actor.NeedsPose("chair"));
        Assert.Contains("position changed", actor.PoseNotice);
    }

    [Theory]
    [InlineData(PoseStep.Lock)]
    [InlineData(PoseStep.Override)]
    public void SupersedingMoveAndNewChoiceDoNotCompleteTheObsoletePose(PoseStep interrupt)
    {
        var (actor, port) = SpawnShared();
        actor.FollowPose(port, "idle", Shared, () => true);
        var obj = scene.At(200);
        obj.Position = obj.DrawnPosition = Shared.Position + System.Numerics.Vector3.UnitY * 0.047f;
        poseTime = 1000;
        actor.FollowPose(port, "chair", Shared, () => true);
        bool current = true;
        port.After = step => { if (step == interrupt) current = false; };
        poseTime += 100;
        actor.FollowPose(port, "chair", Shared, () => current);
        Assert.Equal(interrupt, port.Steps.Last());
        Assert.DoesNotContain(PoseStep.Play, port.Steps);
        var next = Shared with { Rotation = -0.2f };
        Assert.True(actor.Move(next));
        port.After = null;
        obj.Position = obj.DrawnPosition = next.Position + System.Numerics.Vector3.UnitY * 0.047f;
        actor.FollowPose(port, "chair", next, () => true);
        poseTime += 150;
        actor.FollowPose(port, "chair", next, () => true);
        Assert.DoesNotContain(PoseStep.Play, port.Steps);
        poseTime += 100;
        actor.FollowPose(port, "idle", next, () => true);
        actor.FollowPose(port, "idle", next, () => true);
        Assert.Single(port.Steps, step => step == PoseStep.Play);
        Assert.False(port.Locked);
        Assert.Equal(3, port.Primary);
        Assert.Equal(0, port.Override);
        Assert.Null(actor.PoseNotice);
    }

    [Fact]
    public void ReleaseDuringObservationCannotReachPlayback()
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        obj.Position = obj.DrawnPosition = Shared.Position + System.Numerics.Vector3.UnitY * 0.047f;
        actor.FollowPose(port, "chair", Shared, () => true);
        poseTime = 1000;
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Contains("Checking", actor.PoseNotice);
        Assert.True(actor.Remove());
        poseTime += 100;
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Empty(port.Steps);
        Assert.False(actor.NeedsPose("chair"));
    }

    [Theory]
    [InlineData("no default")]
    [InlineData("wrong default")]
    [InlineData("different model")]
    [InlineData("different facing")]
    [InlineData("bad height")]
    [InlineData("missing draw")]
    [InlineData("stale draw")]
    [InlineData("late movement")]
    [InlineData("unverified move")]
    [InlineData("horizontal")]
    [InlineData("split")]
    [InlineData("nonfinite")]
    public void ReplacementCannotBypassPlacementEvidence(string test)
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        var dy = System.Numerics.Vector3.UnitY;
        var local = Shared.Position - dy * 0.595f;
        obj.Position = obj.DrawnPosition = local;
        if (test == "split") obj.DrawnPosition = Shared.Position;
        actor.FollowPose(port, "chair", Shared, () => true);
        poseTime = 1000;
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Empty(port.Steps);
        Assert.Null(actor.PoseHeightNote);
        var receipt = Shared;
        switch (test)
        {
            case "no default": scene.MissingOrigin = true; break;
            case "wrong default": obj.Origin = Shared with { Position = local }; break;
            case "different model": obj.DrawnPosition += dy * 0.02f; break;
            case "different facing": obj.DrawnRotation += 0.3f; break;
            case "bad height": obj.Position = obj.DrawnPosition = dy * 100001; break;
            case "missing draw": scene.DrawnReadFails = true; break;
            case "stale draw": drawObject = 0x7510; break;
            case "late movement": obj.Position = obj.DrawnPosition = local + dy * 0.02f; break;
            case "unverified move": receipt = Shared with { Position = local }; break;
            case "horizontal": obj.Position = obj.DrawnPosition = local + System.Numerics.Vector3.UnitZ * 0.001f; break;
            case "nonfinite": obj.Position = obj.DrawnPosition = Shared.Position + dy * float.PositiveInfinity; break;
        }
        poseTime += 100;
        actor.FollowPose(port, "chair", receipt, () => true);
        Assert.Empty(port.Steps);
        Assert.Contains("paused locally", actor.PoseNotice);
        Assert.False(actor.NeedsPose("chair"));
        Assert.Null(actor.PoseHeightNote);
    }

    [Theory]
    [InlineData(100001f)]
    [InlineData(-100001f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void LocalAnchorNeedsFiniteInWorldHeight(float height)
    {
        var (actor, port) = SpawnShared();
        var obj = scene.At(200);
        obj.Position = obj.DrawnPosition = new(Shared.Position.X, height, Shared.Position.Z);
        actor.FollowPose(port, "chair", Shared, () => true);
        poseTime += 1000;
        actor.FollowPose(port, "chair", Shared, () => true);
        Assert.Contains("paused locally", actor.PoseNotice);
        Assert.Empty(port.Steps);
        Assert.False(actor.NeedsPose("chair"));
    }

    private sealed class PlacementGate : IHumanActorStepGate
    {
        public bool Allow;
        public int Requests;
        public Action? OnRequest;
        public bool Request(HumanStepClass step)
        {
            Assert.Equal(HumanStepClass.Progress, step);
            Requests++;
            OnRequest?.Invoke();
            return Allow;
        }
    }

    [Theory]
    [InlineData("reported")]
    [InlineData("positive")]
    [InlineData("already moved")]
    [InlineData("failed readback")]
    [InlineData("lost authority")]
    [InlineData("lost slot")]
    [InlineData("changed draw")]
    [InlineData("changed model")]
    [InlineData("changed yaw")]
    [InlineData("after grant")]
    [InlineData("queued drift")]
    [InlineData("queue cancelled")]
    [InlineData("ignored model")]
    [InlineData("late drop")]
    [InlineData("model drop")]
    [InlineData("lost origin")]
    [InlineData("full turns")]
    [InlineData("idle")]
    [InlineData("wait idle")]
    [InlineData("sleep")]
    [InlineData("absent primary on redraw")]
    [InlineData("missing gate")]
    public void SharedRebuildRestoresOnlyWithCurrentProofBeforeFirstPlayback(string test)
    {
        var actor = Baseline(restore: true);
        var target = Shared with { Position = new(-83.223f, 5.852f, 123.868f) };
        Assert.True(actor.Spawn(Plan() with { Placement = target }));
        RunUntil(actor, HumanActorPhase.Visible);
        var obj = scene.At(200);
        var port = new Timeline(obj.Address, drawObject);
        var current = true;
        var key = test == "sleep" ? "sleep" : test == "idle" ? "idle" : "chair";
        void Step(int elapsed)
        {
            poseTime += elapsed;
            actor.FollowPose(port, key, target, () => current);
        }
        if (test == "absent primary on redraw")
        {
            actor.StepGate = new PlacementGate { Allow = true };
            Step(0);
            Step(1000);
            Step(1);
            Assert.True(port.Locked);
            Assert.Equal(643, port.Override);
            Assert.Equal(643, port.Primary);
            port.Steps.Clear();
            actor.StepGate = null;
            port.Draw = drawObject = 0x7100;
            actor.OnFrameworkUpdate();
            RunUntil(actor, HumanActorPhase.Visible);
            Assert.Equal(HumanActorPhase.Visible, actor.Phase);
            port.Primary = 3;
        }

        var gate = new PlacementGate();
        if (test != "missing gate") actor.StepGate = gate;
        var floor = target.Position with { Y = test == "positive" ? 5.912f : 5.612f };
        obj.Position = obj.DrawnPosition = floor;
        Step(0);
        Step(1000);
        Assert.Contains("Checking", actor.PoseNotice);
        if (test == "wait idle") port.Observed = false;
        Step(100);
        if (test == "wait idle")
        {
            Assert.Equal(0, gate.Requests);
            port.Observed = true;
            Step(10);
        }
        Assert.Empty(port.Steps);
        Assert.Single(scene.Calls, x => x == "place 200");
        Assert.Equal(test == "missing gate" ? 0 : 1, gate.Requests);
        gate.Allow = true;
        if (test == "after grant") gate.OnRequest = () => current = false;
        if (test == "queued drift") obj.Position = obj.DrawnPosition = floor + System.Numerics.Vector3.UnitY;
        if (test == "queue cancelled") current = false;
        if (test == "ignored model") scene.DrawnWriteIgnored = true;
        scene.AfterPlacement = value =>
        {
            switch (test)
            {
                case "already moved": value.DrawnPosition = value.Position; break;
                case "lost authority": current = false; break;
                case "lost slot": scene.Replace(200); break;
                case "changed draw": drawObject = 0x7100; break;
                case "changed model": value.DrawnPosition += System.Numerics.Vector3.UnitZ * 0.008f; break;
                case "changed yaw": value.DrawnRotation += 0.25f; break;
                case "failed readback": value.Position = floor; break;
            }
        };
        Step(10);
        Assert.Empty(port.Steps);
        bool neverStarted = test is "missing gate" or "after grant" or "queue cancelled" or "queued drift";
        bool noModel = neverStarted || test is "lost authority" or "lost slot" or "changed draw" or "changed model"
            or "changed yaw" or "failed readback" or "already moved";
        int actorWrites = neverStarted ? 1 : 2, modelWrites = noModel ? 0 : 1;
        Assert.Equal(actorWrites, scene.Calls.Count(x => x == "place 200"));
        Assert.Equal(modelWrites, scene.Calls.Count(x => x == "place drawn 200"));
        Step(149);
        Assert.Empty(port.Steps);
        if (test == "late drop") obj.Position = obj.DrawnPosition = floor;
        if (test == "model drop") obj.DrawnPosition = floor;
        if (test == "lost origin") scene.MissingOrigin = true;
        if (test == "full turns") obj.Rotation += MathF.Tau * 2;
        Step(1);
        for (int i = 0; i < 20; i++) Step(100);
        if (test is "reported" or "positive" or "already moved" or "idle" or "wait idle" or "sleep" or "absent primary on redraw")
        {
            Assert.Null(actor.PoseNotice);
            Assert.Null(actor.PoseHeightNote);
            Assert.Equal(target, scene.ReadPlacement(obj.Address));
            Assert.Equal(target, scene.ReadDrawnPlacement(obj.Address));
            Assert.Equal(target, obj.Origin);
            Assert.Equal(key == "idle" ? 0 : 1, port.Steps.Count(s => s == PoseStep.Play));
            Assert.Equal(key == "idle" ? 3 : key == "sleep" ? 585 : 643, port.Primary);
            Assert.False(actor.NeedsPose(key));
        }
        else
        {
            Assert.Empty(port.Steps);
            if (test is not ("after grant" or "queue cancelled"))
                Assert.Contains("paused locally", actor.PoseNotice);
        }
        Assert.Equal(actorWrites, scene.Calls.Count(x => x == "place 200"));
        Assert.Equal(modelWrites, scene.Calls.Count(x => x == "place drawn 200"));
    }

    private sealed class Timeline(nint actor, nint draw) : IHumanPosePort
    {
        public readonly List<PoseStep> Steps = [];
        public bool Observed = true;
        public ushort Primary = 3;
        public bool Locked;
        public ushort Override;
        public byte Parameter;
        public nint Draw = draw;
        public int Reads;
        public Action<PoseStep>? After;
        public ushort Resolve(string key) => (ushort)(key switch
        {
            "idle" => 3, "chair" => 643, "sleep" => 585, _ => 0
        });
        public BodyFrame Read(nint address, ushort expected)
        {
            if (address != actor) throw new InvalidOperationException();
            Reads++;
            return new(Draw, !Locked, Locked, Parameter, Override, Observed && Primary == expected,
                Primary, Locked ? (byte)42 : (byte)0);
        }
        public void Apply(nint address, PoseStep step, ushort clip)
        {
            if (address != actor) throw new InvalidOperationException();
            Steps.Add(step);
            if (step == PoseStep.Lock) Locked = true;
            if (step == PoseStep.Unlock) Locked = false;
            if (step == PoseStep.Override) Override = clip;
            if (step == PoseStep.Play) Primary = clip;
            After?.Invoke(step);
        }
    }

    private (HumanActorBaseline Actor, Timeline Port, HumanActorPlacement At) WithPose()
    {
        var actor = Visible();
        var address = scene.At(200).Address;
        var port = new Timeline(address, drawObject);
        var at = scene.ReadPlacement(address)!.Value;
        Assert.True(actor.NeedsPose("idle"));
        actor.FollowPose(port, "idle", at, () => true);
        Assert.Empty(port.Steps);
        Assert.Equal(0, port.Reads);
        poseTime = 1000;
        return (actor, port, at);
    }

    [Fact]
    public void VisibleSavedAppearanceSettlesThenChairsOnceAndHoldsAcrossMovement()
    {
        var (actor, port, at) = WithPose();
        actor.FollowPose(port, "idle", at, () => true);
        Assert.False(actor.NeedsPose("idle"));
        Assert.Null(actor.PoseNotice);
        Assert.Empty(port.Steps);
        Assert.Equal(1, port.Reads);
        actor.FollowPose(port, "chair", at, () => true);
        Assert.Equal(new[] { PoseStep.Lock, PoseStep.Override, PoseStep.Play }, port.Steps);
        Assert.Equal(643, port.Primary);
        actor.FollowPose(port, "chair", at, () => true);
        Assert.Null(actor.PoseNotice);
        var next = at with { Rotation = 0.5f };
        Assert.True(actor.Move(next));
        int reads = port.Reads;
        for (int i = 0; i < 1000; i++) Assert.False(actor.NeedsPose("chair"));
        Assert.Equal(reads, port.Reads);
        actor.FollowPose(port, "idle", next, () => true);
        actor.FollowPose(port, "idle", next, () => true);
        Assert.Equal(6, port.Steps.Count);
        Assert.Equal(3, port.Primary);
        Assert.False(port.Locked);
        Assert.Null(actor.PoseNotice);
        Assert.True(actor.Remove());
    }

    [Fact]
    public void HighFrameRateDoesNotExhaustIdleWaitOrReplayAnOlderRequest()
    {
        var (actor, port, at) = WithPose();
        port.Observed = false;
        for (int i = 0; i < 350; i++)
        {
            actor.FollowPose(port, "chair", at, () => true);
            poseTime += 2;
        }
        Assert.Empty(port.Steps);
        Assert.Contains("Waiting", actor.PoseNotice);
        port.Observed = true;
        actor.FollowPose(port, "chair", at, () => false);
        Assert.Empty(port.Steps);
        actor.FollowPose(port, "sleep", at, () => true);
        actor.FollowPose(port, "sleep", at, () => true);
        Assert.Equal(585, port.Primary);
        Assert.Equal(3, port.Steps.Count);
        Assert.Null(actor.PoseNotice);
    }

    [Fact]
    public void VerifiedEarlierIdleCannotAuthorizeAChangedTimeline()
    {
        var (actor, port, at) = WithPose();
        actor.FollowPose(port, "idle", at, () => true);
        port.Primary = 909;
        actor.FollowPose(port, "chair", at, () => true);
        poseTime += 3000;
        actor.FollowPose(port, "chair", at, () => true);
        Assert.Contains("before change", actor.PoseNotice);
        Assert.Contains("timeline 3 absent, primary 909", actor.PoseNotice);
        port.Primary = 3;
        actor.FollowPose(port, "sleep", at, () => true);
        Assert.Empty(port.Steps);
        Assert.False(actor.NeedsPose("sleep"));
    }

    [Theory]
    [InlineData("position", "position changed")]
    [InlineData("facing", "facing changed")]
    [InlineData("slot", "slot")]
    [InlineData("name", "identity")]
    [InlineData("model", "model unavailable")]
    [InlineData("target", "targetable")]
    [InlineData("draw", "draw changed")]
    [InlineData("param", "parameter 7")]
    [InlineData("lock", "expected normal")]
    [InlineData("override", "override 66")]
    [InlineData("invalid", "placement unavailable")]
    public void InitialSafetyFailuresHaveDistinctStableReasons(string failure, string reason)
    {
        var (actor, port, at) = WithPose();
        switch (failure)
        {
            case "position": scene.At(200).Position += System.Numerics.Vector3.UnitY; break;
            case "facing": scene.At(200).Rotation += 0.4f; break;
            case "slot": scene.Replace(200); break;
            case "name": scene.At(200).Name = "Private Name"; break;
            case "model": scene.At(200).DrawEnabled = false; break;
            case "target": scene.At(200).Targetable = true; break;
            case "draw": port.Draw++; break;
            case "param": port.Parameter = 7; break;
            case "lock": port.Locked = true; break;
            case "override": port.Override = 66; break;
            case "invalid": scene.At(200).Rotation = float.NaN; break;
        }
        actor.FollowPose(port, "chair", at, () => true);
        var message = actor.PoseNotice;
        Assert.Contains("initial idle", message);
        Assert.Contains(reason, message);
        Assert.DoesNotContain("Private Name", message);
        actor.FollowPose(port, "sleep", at, () => true);
        Assert.Equal(message, actor.PoseNotice);
        Assert.Empty(port.Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SignedPiBoundaryRequiresDrawAgreement(bool aligned)
    {
        var (actor, port, at) = WithPose();
        at = at with { Rotation = MathF.PI };
        Assert.True(actor.Move(at));
        scene.At(200).Rotation = -MathF.PI;
        if (!aligned) scene.At(200).DrawnRotation = 0;
        actor.FollowPose(port, "chair", at, () => true);
        if (aligned)
        {
            Assert.Equal(643, port.Primary);
            Assert.Null(actor.PoseNotice);
        }
        else
        {
            Assert.Empty(port.Steps);
            Assert.Contains("wrapped facing", actor.PoseNotice);
        }
    }

    [Fact]
    public void LostSlotAfterLockPreventsOverrideAndPlay()
    {
        var (actor, port, at) = WithPose();
        port.After = _ => scene.Replace(200);
        actor.FollowPose(port, "chair", at, () => true);
        Assert.Equal(new[] { PoseStep.Lock }, port.Steps);
        Assert.Contains("(lock)", actor.PoseNotice);
        Assert.Contains("slot", actor.PoseNotice);
    }

    [Fact]
    public void FailureAfterPlayIsDistinctFromMissingIdleAndNeverReplays()
    {
        var (actor, port, at) = WithPose();
        port.After = s => { if (s == PoseStep.Play) port.Primary = 3; };
        actor.FollowPose(port, "chair", at, () => true);
        actor.FollowPose(port, "chair", at, () => true);
        poseTime += 3000;
        actor.FollowPose(port, "chair", at, () => true);
        Assert.Contains("verify play", actor.PoseNotice);
        Assert.Contains("timeline 643 absent", actor.PoseNotice);
        Assert.Equal(3, port.Steps.Count);
        Assert.False(actor.NeedsPose("chair"));
    }
}
