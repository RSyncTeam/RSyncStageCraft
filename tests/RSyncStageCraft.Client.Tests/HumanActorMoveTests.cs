using System.Numerics;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Tests;

/// <summary>
/// A move places the object and, when the actor
/// has a human draw object, that draw object too, in the same checked write.
/// The object's read-back alone is never a success while a draw object exists:
/// the fake keeps the drawn placement separately, as the game does, so a move
/// that reaches only the object is caught. No redraw, no alpha change.
/// Synthetic only: no game.
/// </summary>
public sealed class HumanActorMoveTests
{
    private static readonly HumanActorPlacement Target = new(new Vector3(14f, 0.5f, -1f), -1.25f);

    private readonly FakeHumanActorScene scene = new();
    private readonly List<string> lines = [];

    private HumanActorBaseline Baseline() => new(scene, () => null, lines.Add);

    private static void Run(HumanActorBaseline baseline, int updates)
    {
        for (var i = 0; i < updates; i++)
            baseline.OnFrameworkUpdate();
    }

    private HumanActorBaseline Visible()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn(), string.Join(" | ", lines));
        Run(baseline, 4);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        return baseline;
    }

    [Fact]
    public void AMoveOfTheDrawnHumanMovesItsDrawnModelWithNoRedraw()
    {
        var baseline = Visible();
        var actor = scene.At(200);
        var drawsBefore = scene.Calls.Count(call => call.StartsWith("draw ", StringComparison.Ordinal));
        var customize = (byte[])actor.Customize!.Clone();
        var mark = scene.Calls.Count;

        Assert.True(baseline.Move(Target), string.Join(" | ", lines));

        Assert.Equal(Target.Position, actor.Position);
        Assert.Equal(Target.Rotation, actor.Rotation);
        Assert.Equal(Target.Position, actor.DrawnPosition);
        Assert.Equal(Target.Rotation, actor.DrawnRotation);
        // The object first, then its draw object, in one write; nothing else.
        Assert.Equal(new[] { "place 200", "place drawn 200" }, scene.Calls.Skip(mark).ToArray());
        Assert.Equal(drawsBefore, scene.Calls.Count(call => call.StartsWith("draw ", StringComparison.Ordinal)));
        Assert.Equal(1f, actor.Alpha);
        Assert.Equal(customize, actor.Customize);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Null(baseline.Stop);
    }

    [Fact]
    public void TheObjectsReadBackAloneIsNotASuccessWhileTheDrawnModelStays()
    {
        // T-I1: the object's fields moved and read back, and the drawn human stayed where it was.
        var baseline = Visible();
        var actor = scene.At(200);
        var drawnBefore = actor.DrawnPosition;
        scene.DrawnWriteIgnored = true;

        Assert.False(baseline.Move(Target));

        Assert.Equal("move: the drawn model did not move with the placement", baseline.Stop);
        Assert.Equal(Target.Position, actor.Position);
        Assert.Equal(drawnBefore, actor.DrawnPosition);
        Assert.Contains(lines, line => line.Contains("STOP at move: the drawn model did not move with the placement; deleted, slot empty yes.",
            StringComparison.Ordinal));
        Assert.False(scene.Exists(200));
        Assert.Equal(0, baseline.LiveCount);
    }

    [Fact]
    public void AnUnreadableDrawnPlacementIsAStop()
    {
        var baseline = Visible();
        scene.DrawnReadFails = true;

        Assert.False(baseline.Move(Target));

        Assert.Equal("move: the drawn model did not move with the placement", baseline.Stop);
        Assert.False(scene.Exists(200));
    }

    [Fact]
    public void BeforeTheFirstDrawOnlyTheObjectIsPlacedAndTheDrawIsBuiltThere()
    {
        var baseline = Baseline();
        Assert.True(baseline.Spawn());
        Assert.Equal(HumanActorPhase.WaitingForReady, baseline.Phase);
        // The spawn's own placement never writes a draw object.
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("place drawn", StringComparison.Ordinal));
        var actor = scene.At(200);

        Assert.True(baseline.Move(Target), string.Join(" | ", lines));
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("place drawn", StringComparison.Ordinal));
        Assert.DoesNotContain(scene.Calls, call => call.StartsWith("draw on", StringComparison.Ordinal));
        Assert.Equal(0f, actor.Alpha);

        Run(baseline, 4);
        Assert.Equal(HumanActorPhase.Visible, baseline.Phase);
        Assert.Equal(Target.Position, actor.DrawnPosition);
        Assert.Equal(Target.Rotation, actor.DrawnRotation);
    }

    [Fact]
    public void AMoveOnASlotThatChangedHandsWritesNothing()
    {
        var baseline = Visible();
        scene.Replace(200);
        var other = scene.At(200);
        var mark = scene.Calls.Count;

        Assert.False(baseline.Move(Target));

        Assert.StartsWith("ownership: before the move:", baseline.Stop, StringComparison.Ordinal);
        Assert.DoesNotContain(scene.Calls.Skip(mark), call => call.StartsWith("place", StringComparison.Ordinal));
        Assert.NotEqual(Target.Position, other.Position);
        Assert.NotEqual(Target.Position, other.DrawnPosition);
    }

    [Theory]
    [InlineData(float.NaN, 0.5f, -1f, -1.25f)]
    [InlineData(14f, 0.5f, -1f, float.NaN)]
    [InlineData(float.PositiveInfinity, 0.5f, -1f, -1.25f)]
    [InlineData(14f, 0.5f, -1f, float.NegativeInfinity)]
    public void ANonFiniteDrawnReadBackIsAStopAndTheActorIsCleanedUp(float x, float y, float z, float yaw)
    {
        // "difference > tolerance" is false for NaN, so success is tested positively.
        var baseline = Visible();
        scene.DrawnReadsAs = new HumanActorPlacement(new Vector3(x, y, z), yaw);

        Assert.False(baseline.Move(Target));

        Assert.Equal("move: the drawn model did not move with the placement", baseline.Stop);
        Assert.Contains(lines, line => line.Contains("STOP at move: the drawn model did not move with the placement; deleted, slot empty yes.",
            StringComparison.Ordinal));
        Assert.False(scene.Exists(200));
        Assert.Equal(0, baseline.LiveCount);
    }

    [Theory]
    [InlineData(float.NaN, 0.5f, -1f, -1.25f)]
    [InlineData(14f, 0.5f, -1f, float.NaN)]
    [InlineData(float.PositiveInfinity, 0.5f, -1f, -1.25f)]
    [InlineData(14f, 0.5f, -1f, float.NegativeInfinity)]
    public void ANonFiniteObjectReadBackIsAStopAndTheActorIsCleanedUp(float x, float y, float z, float yaw)
    {
        // The object's own read-back is judged the same way within Move.
        var baseline = Visible();
        scene.PlacementReadsAs = new HumanActorPlacement(new Vector3(x, y, z), yaw);

        Assert.False(baseline.Move(Target));

        Assert.Equal("move: the placement did not read back", baseline.Stop);
        Assert.Contains(lines, line => line.Contains("STOP at move: the placement did not read back; deleted, slot empty yes.",
            StringComparison.Ordinal));
        Assert.False(scene.Exists(200));
        Assert.Equal(0, baseline.LiveCount);
    }

    [Fact]
    public void AReadBackSucceedsOnlyWhenItIsPositivelyWithinTheTolerance()
    {
        Assert.True(HumanActorBaseline.ReadsBackAt(Target, Target, wrapYaw: false));
        Assert.True(HumanActorBaseline.ReadsBackAt(Target with { Rotation = Target.Rotation + MathF.Tau }, Target, wrapYaw: true));
        Assert.False(HumanActorBaseline.ReadsBackAt(Target with { Rotation = Target.Rotation + MathF.Tau }, Target, wrapYaw: false));
        Assert.False(HumanActorBaseline.ReadsBackAt(null, Target, wrapYaw: true));
        Assert.False(HumanActorBaseline.ReadsBackAt(Target with { Position = Target.Position + new Vector3(0.1f, 0f, 0f) }, Target, wrapYaw: true));
        Assert.False(HumanActorBaseline.ReadsBackAt(Target with { Position = new Vector3(float.NaN) }, Target, wrapYaw: true));
        Assert.False(HumanActorBaseline.ReadsBackAt(Target with { Rotation = float.NaN }, Target, wrapYaw: false));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(1.25f)]
    [InlineData(-1.25f)]
    [InlineData(3.1f)]
    [InlineData(-3.1f)]
    public void TheDrawnRotationIsAVerticalTurnByTheYawAndReadsBack(float yaw)
    {
        var rotation = HumanActorBaseline.DrawnRotation(yaw);
        Assert.Equal(0f, rotation.X, 6);
        Assert.Equal(0f, rotation.Z, 6);
        Assert.True(HumanActorBaseline.YawDifference(HumanActorBaseline.DrawnYaw(rotation), yaw) < 1e-4f);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.5f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void InvalidDrawRotationCannotProveZeroFacing(float w)
    {
        Assert.True(float.IsNaN(HumanActorBaseline.DrawnYaw(new(0, 0, 0, w))));
    }

    [Fact]
    public void OppositeEndsOfTheYawRangeAreTheSameFacing()
    {
        Assert.True(HumanActorBaseline.YawDifference(MathF.PI, -MathF.PI) < 1e-5f);
        Assert.True(HumanActorBaseline.YawDifference(0.1f, MathF.Tau + 0.1f) < 1e-5f);
        Assert.Equal(0.5f, HumanActorBaseline.YawDifference(0.25f, -0.25f), 5);
    }
}
