using System.Numerics;
using System.Text;
using System.Text.Json;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class SharedLayoutTests
{
    [Fact]
    public void SavingIsAtomicAndCannotOverwriteAnExistingLayout()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rsc-layout-test-{Guid.NewGuid():N}.json");
        Layout.Write(path);
        Assert.Equal(Layout.Encode(), SharedLayout.Read(path).Encode());
        var different = SharedLayout.Capture(Place, [Snapshot.Objects[0]], LayoutScope.Location,
            new HashSet<RscObjectId>(), null)!;
        Assert.ThrowsAny<IOException>(() => different.Write(path));
        Assert.Equal(Layout.Encode(), File.ReadAllBytes(path));
        Assert.Throws<InvalidDataException>(() => different.Write(path + ".exe"));
    }
    private static ObjectSnapshotMessage Snapshot => (ObjectSnapshotMessage)ScenePhaseBTests.Rows[0];
    private static SceneLocation Place => Snapshot.Objects[0].Location!.Value;
    private static SharedLayout Layout => SharedLayout.Capture(Place, Snapshot.Objects,
        LayoutScope.Location, new HashSet<RscObjectId>(), null)!;

    [Fact]
    public void RoundTripPreservesOnlyFurnitureAndLights()
    {
        var data = Layout.Encode();
        var text = Encoding.UTF8.GetString(data);
        foreach (var word in new[] { "synthetic", "objectId", "owner", "actor", "bundle", "revision", "creator", "isValid" })
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
        var loaded = SharedLayout.Decode(data);
        Assert.Equal(3, loaded.Original.Objects.Count);
        Assert.Equal(Layout.Original.Objects.ToArray(), loaded.Original.Objects.ToArray());
        Assert.Equal(data, loaded.Encode());
        Assert.Equal(Layout.Anchor, loaded.Anchor);
    }

    [Fact]
    public void NearbyUsesInclusiveThreeDimensionalDistanceAndPlayerPivot()
    {
        var f = (FurnitureState)Snapshot.Objects[0];
        var l = (LightState)Snapshot.Objects[1];
        var center = new Vector3(10, 2, 20);
        var layout = SharedLayout.Capture(Place, [f with { Position = new(10, 27, 20) },
            l with { Position = new(10, 27.01f, 20) }], LayoutScope.Nearby, new HashSet<RscObjectId>(), center);
        Assert.IsType<FurnitureCreatePayload>(Assert.Single(layout!.Original.Objects));
        Assert.Equal(center, layout.Anchor);
        Assert.Null(SharedLayout.Capture(Place, [f], LayoutScope.Nearby, new HashSet<RscObjectId>(), null));
    }

    [Fact]
    public void SelectionRejectsMissingMembersAndCannotIncludeActors()
    {
        var items = Snapshot.Objects;
        var selected = new HashSet<RscObjectId> { items[1].ObjectId };
        Assert.Single(SharedLayout.Capture(Place, items, LayoutScope.Selection, selected, null)!.Original.Objects);
        selected.Add(items[3].ObjectId);
        Assert.Null(SharedLayout.Capture(Place, items, LayoutScope.Selection, selected, null));
        Assert.Null(SharedLayout.Capture(Place, [], LayoutScope.Selection, selected, null));
    }

    [Fact]
    public void OriginalRequiresExactAddressAndRelativeRotatesAroundAnchor()
    {
        var other = ((ImportLayoutRequest)ScenePhaseBTests.Rows[13]).Location;
        var loaded = SharedLayout.Decode(Layout.Encode());
        Assert.Null(loaded.Place(other, null, 0));
        var relative = loaded.Place(other, new(100, 10, 200), MathF.PI / 2)!;
        Assert.InRange(Vector3.Distance(SharedLayout.Position(relative.Objects[1]), new(100, 13, 198)), 0, .0001f);
        Assert.All(relative.Objects, item => Assert.Equal(other, item.Location));
    }

    [Theory]
    [InlineData("\"version\":1", "\"version\":2")]
    [InlineData("\"version\":1", "\"version\":1,\"version\":1")]
    [InlineData("\"version\":1", "\"version\":1,\"owner\":1")]
    [InlineData("\"kind\":\"light\"", "\"kind\":\"human\"")]
    [InlineData("\"x\":10,", "")]
    [InlineData("\"range\":12", "\"range\":-2")]
    public void InvalidMemberRejectsWholeFile(string source, string replacement)
    {
        var text = Encoding.UTF8.GetString(Layout.Encode());
        Assert.Contains(source, text);
        var failure = Record.Exception(() => SharedLayout.Decode(Encoding.UTF8.GetBytes(text.Replace(source, replacement))));
        Assert.True(failure is InvalidDataException or JsonException);
    }

    [Fact]
    public void FullLayoutRoundTripsAndLargerOrInvalidDataIsRejected()
    {
        var f = (FurnitureState)Snapshot.Objects[0];
        var full = Enumerable.Range(0, 4096).Select(_ => f with { ObjectId = new(Guid.NewGuid()) }).ToArray();
        var layout = SharedLayout.Capture(Place, full, LayoutScope.Location, new HashSet<RscObjectId>(), null)!;
        Assert.Equal(4096, SharedLayout.Decode(layout.Encode()).Original.Objects.Count);
        Assert.Throws<InvalidDataException>(() => SharedLayout.Decode(new byte[ProtocolLimits.MaximumControlMessageBytes + 1]));
        Assert.Throws<InvalidDataException>(() => SharedLayout.Decode(Encoding.UTF8.GetBytes(
            "{\"objects\":[" + string.Join(",", Enumerable.Repeat("{}", 4097)) + "]}")));
    }
}
