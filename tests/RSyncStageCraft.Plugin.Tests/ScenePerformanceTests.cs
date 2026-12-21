using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Ui;

namespace RSyncStageCraft.Tests;

public sealed class ScenePerformanceTests
{
    [Fact]
    public void SceneHereReusesOnlyMatchingPlaceAccountAndSnapshot()
    {
        var place = new SceneLocation(128, null);
        var item = new FurnitureState(new(Guid.NewGuid()), new(1), new("a"), new(Guid.NewGuid()),
            "furniture:indoor:6000", new(1, 2, 3), new(0, 0, 0, 1)) { Location = place };
        AuthoritativeObjectState[] states = [item];
        var cache = new SceneFurnishingCache();
        var first = cache.Read(states, place, new("a"), _ => "Chair");
        Assert.Same(first, cache.Read(states, place, new("a"), _ => throw new InvalidOperationException()));
        var changed = cache.Read(states, place, new("b"), _ => "Chair");
        Assert.NotEqual(first[0].Ownership, changed[0].Ownership);
        Assert.Empty(cache.Read(states, new(129, null), new("b"), _ => "Chair"));
        Assert.Single(cache.Read(states, place, new("a"), _ => "Chair"));
        Assert.Empty(cache.Read([], place, new("a"), _ => "Chair"));
    }
    [Fact]
    public void ReusesSortedSearchUntilQueryLocationOrSceneChanges()
    {
        var here = new SceneLocation(128, null);
        var away = new SceneLocation(129, null);
        var item = new FurnitureState(new(Guid.NewGuid()), new(1), new("a"), new(Guid.NewGuid()),
            "furniture:indoor:6000", new(1, 2, 3), new(0, 0, 0, 1)) { Location = here };
        var light = new LightState(new(Guid.NewGuid()), new(1), new("a"), item.SceneId,
            LightIdentity.Point, new(1, 2, 3), LightLimits.UnitScale) { Location = here };
        var other = item with { ObjectId = new(Guid.NewGuid()), Location = away };
        AuthoritativeObjectState[] source = [light, other, item];
        var rows = new PlacedFurnitureRows();
        var all = rows.Read(source, here, "", _ => true);
        Assert.Equal(new AuthoritativeObjectState[] { item, light }, all);
        Assert.Equal(1, rows.Lights);
        var filtered = rows.Read(source, here, "light", x => x is LightState);
        Assert.Equal(light, Assert.Single(filtered));
        Assert.Same(filtered, rows.Read(source, here, "LIGHT", _ => throw new InvalidOperationException()));
        Assert.Equal(2, rows.Total);
        Assert.Empty(rows.Read(source, away, "light", x => x is LightState));
        Assert.Equal(other, Assert.Single(rows.Read(source, away, "", _ => true)));
        Assert.Equal(0, rows.Lights);
        Assert.Empty(rows.Read([item], away, "", _ => true));
    }
}
