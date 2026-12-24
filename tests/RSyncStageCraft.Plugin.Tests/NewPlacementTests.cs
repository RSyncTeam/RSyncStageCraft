using System.Numerics;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class NewPlacementTests
{
    private static readonly SceneLocation Here = new(128, null);

    [Fact]
    public void SharedPlacementUsesHorizontalFacingAndOnlyLightsGainHeight()
    {
        foreach (var (yaw, x, z) in new[]
        {
            (0f, 4f, -1f), (MathF.PI / 2, 6f, -3f), (-MathF.PI / 2, 2f, -3f),
            (MathF.PI, 4f, -5f), (MathF.PI / 4, 5.414214f, -1.585786f),
            (-MathF.PI, 4f, -5f), (-MathF.PI / 4, 2.585786f, -1.585786f),
        })
        {
            var pose = new PlayerPose(new(4, 11, -3), yaw, Here);
            foreach (var light in new[] { false, true })
            {
                var target = pose.NewPlacement(Here, light);
                Assert.True(target.HasValue);
                if (light)
                    Assert.Equal(yaw, target.Value.Rotation);
                else
                {
                    Assert.InRange(target.Value.Rotation, -MathF.PI, MathF.PI);
                    var (sin, cos) = MathF.SinCos(target.Value.Rotation);
                    var towardPlayer = Vector3.Normalize(pose.Position - target.Value.Position);
                    Assert.InRange(Vector3.Distance(towardPlayer, new(sin, 0, cos)), 0f, 0.00001f);
                }
                var expected = new Vector3(x, light ? 12.5f : 11f, z);
                Assert.InRange(Vector3.Distance(expected, target.Value.Position), 0f, 0.00001f);
            }
            Assert.Equal(new Vector3(4, 11, -3), pose.Position);
        }
    }

    [Fact]
    public void MissingInvalidOrStaleLocationCannotSupplyAPlacement()
    {
        var pose = new PlayerPose(Vector3.Zero, 0, Here);
        Assert.Null(pose.NewPlacement(null));
        Assert.Null(pose.NewPlacement(new SceneLocation(129, null)));
        Assert.Null((pose with { Scene = null }).NewPlacement(Here));
        Assert.Null((pose with { Scene = new SceneLocation() }).NewPlacement(new SceneLocation()));
    }

    [Fact]
    public void SourceAndOffsetMustBothBeFiniteAndWithinWorldBounds()
    {
        const float limit = FurnitureTransforms.MaximumCoordinate;
        var pose = new PlayerPose(new(0, limit, limit - 2), 0, Here);
        Assert.NotNull(pose.NewPlacement(Here));
        Assert.Null(pose.NewPlacement(Here, pointLight: true));
        Assert.Null((pose with { Position = new(0, 0, limit) }).NewPlacement(Here));
        Assert.Null((pose with { Position = new(0, 0, -limit - 1) }).NewPlacement(Here));
        Assert.Null((pose with { Position = new(float.NaN, 0, 0) }).NewPlacement(Here));
        Assert.Null((pose with { Rotation = float.PositiveInfinity }).NewPlacement(Here));
    }
}
