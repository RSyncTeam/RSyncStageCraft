using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Synthetic Glamourer references for the customize decoder,
/// built from the 36 fields transcribed here independently of the decoder
/// (Penumbra.GameData c4f068c4's CustomizeIndex identifiers, offsets and
/// masks). No owner data.
/// </summary>
internal static class CustomizeReferences
{
    /// <summary>Name, byte and mask, in declaration order.</summary>
    public static readonly (string Name, int Byte, byte Mask)[] Fields =
    [
        ("Race", 0, 0xFF), ("Gender", 1, 0xFF), ("BodyType", 2, 0xFF), ("Height", 3, 0xFF), ("Clan", 4, 0xFF),
        ("Face", 5, 0xFF), ("Hairstyle", 6, 0xFF), ("Highlights", 7, 0x80), ("SkinColor", 8, 0xFF),
        ("EyeColorRight", 9, 0xFF), ("HairColor", 10, 0xFF), ("HighlightsColor", 11, 0xFF),
        ("FacialFeature1", 12, 0x01), ("FacialFeature2", 12, 0x02), ("FacialFeature3", 12, 0x04),
        ("FacialFeature4", 12, 0x08), ("FacialFeature5", 12, 0x10), ("FacialFeature6", 12, 0x20),
        ("FacialFeature7", 12, 0x40), ("LegacyTattoo", 12, 0x80), ("TattooColor", 13, 0xFF), ("Eyebrows", 14, 0xFF),
        ("EyeColorLeft", 15, 0xFF), ("EyeShape", 16, 0x7F), ("SmallIris", 16, 0x80), ("Nose", 17, 0xFF),
        ("Jaw", 18, 0xFF), ("Mouth", 19, 0x7F), ("Lipstick", 19, 0x80), ("LipColor", 20, 0xFF),
        ("MuscleMass", 21, 0xFF), ("TailShape", 22, 0xFF), ("BustSize", 23, 0xFF), ("FacePaint", 24, 0x7F),
        ("FacePaintReversed", 24, 0x80), ("FacePaintColor", 25, 0xFF),
    ];

    /// <summary>The fake scene's player bytes: Hyur / Midlander / male, body 1, every other byte 0.</summary>
    public static byte[] TestPlayer() => [1, 0, 1, 0, 1, .. new byte[21]];

    /// <summary>
    /// A reference as Glamourer writes it for <paramref name="customize"/>:
    /// one equipment slot, then every field (Race without Apply, so one field
    /// the entry does not apply; every other field applied).
    /// </summary>
    public static string For(byte[] customize, int itemId = 7, Func<string, string?>? replace = null)
    {
        var fields = Fields.Select(field =>
        {
            var text = FormattableString.Invariant($"\"{field.Name}\":{{\"Value\":{customize[field.Byte] & field.Mask}") +
                (field.Name == "Race" ? "}" : ",\"Apply\":true}");
            return replace?.Invoke(field.Name) ?? text;
        }).Where(text => text.Length > 0);
        return FormattableString.Invariant($"{{\"FileVersion\":1,\"Equipment\":{{\"Body\":{{\"ItemId\":{itemId},\"Apply\":true}}}},") +
            "\"Customize\":{" + string.Join(",", fields) + "}}";
    }

    /// <summary>A playable identity on the test player's other bytes.</summary>
    public static byte[] Identity(byte race, byte tribe, byte sex)
    {
        var bytes = TestPlayer();
        bytes[0] = race;
        bytes[1] = sex;
        bytes[4] = tribe;
        return bytes;
    }
}

public sealed class HumanCustomizeInitializationTests
{
    [Fact]
    public void TheDecoderNamesAndPacksEveryFieldAsTheExportDoes()
    {
        // The decoder's own table equals the independent transcription, in order.
        Assert.Equal(CustomizeReferences.Fields, HumanCustomizeInitialization.Fields.ToArray());
        // Packed bytes 12, 16, 19 and 24 assemble from their fields; byte 7 carries only Highlights.
        byte[] look = [1, 0, 1, 50, 1, 2, 3, 0xFF, 4, 5, 6, 7, 0xA5, 8, 9, 10, 0x83, 11, 12, 0xFF, 13, 14, 15, 16, 0x7E, 17];
        var (initialization, refusal) = HumanCustomizeInitialization.Decode(CustomizeReferences.For(look), 1, 1, 0, 1);
        Assert.Null(refusal);
        var expected = (byte[])look.Clone();
        expected[7] = 0x80;
        Assert.Equal(expected, initialization!.Exported.ToArray());
        // P7-a: the receiver's own bits 0x7F of byte 7; the receiver's Highlights bit is not kept.
        var receiver = new byte[26];
        receiver[7] = 0x5B;
        Assert.Equal(0x80 | 0x5B, initialization.Complete(receiver)![7]);
        receiver[7] = 0xDB;
        var unlit = HumanCustomizeInitialization.Decode(CustomizeReferences.For(CustomizeReferences.TestPlayer()), 1, 1, 0, 1).Initialization!;
        Assert.Equal(0x5B, unlit.Complete(receiver)![7]);
        Assert.Null(unlit.Complete(new byte[25]));
        Assert.Equal("customize initialization (P7-a)", unlit.ToString());
    }

    [Theory]
    [InlineData("malformed", "the entry's Glamourer reference is not valid JSON")]
    [InlineData("no customize", "the entry's Glamourer reference has no Customize")]
    [InlineData("missing", "the entry's Customize has no Nose")]
    [InlineData("unknown", "the entry's Customize has a field this version does not define")]
    [InlineData("not an integer", "the entry's Jaw has no value from 0 to 255")]
    [InlineData("above 255", "the entry's Jaw has no value from 0 to 255")]
    [InlineData("highlights low bit", "the entry's Highlights has bits outside its field")]
    [InlineData("facial feature", "the entry's FacialFeature1 has bits outside its field")]
    [InlineData("eye shape", "the entry's EyeShape has bits outside its field")]
    [InlineData("model", "the entry's Customize names a non-human model")]
    [InlineData("array", "the entry's Customize is a non-human array")]
    [InlineData("race", "the entry's Customize (race 6 clan 1 gender 0 body 1) contradicts its identity (race 1 clan 1 gender 0 body 1)")]
    [InlineData("clan", "the entry's Customize (race 1 clan 2 gender 0 body 1) contradicts its identity (race 1 clan 1 gender 0 body 1)")]
    [InlineData("gender", "the entry's Customize (race 1 clan 1 gender 1 body 1) contradicts its identity (race 1 clan 1 gender 0 body 1)")]
    [InlineData("body", "the entry's Customize (race 1 clan 1 gender 0 body 3) contradicts its identity (race 1 clan 1 gender 0 body 1)")]
    public void AnIncompleteMalformedOrContradictoryExportIsRefused(string how, string why)
    {
        var player = CustomizeReferences.TestPlayer();
        var reference = how switch
        {
            "malformed" => CustomizeReferences.For(player)[..^1],
            "no customize" => "{\"FileVersion\":1,\"Equipment\":{}}",
            "missing" => CustomizeReferences.For(player, replace: name => name == "Nose" ? "" : null),
            "unknown" => CustomizeReferences.For(player).Replace("\"Customize\":{", "\"Customize\":{\"Horns\":{\"Value\":1},", StringComparison.Ordinal),
            "not an integer" => CustomizeReferences.For(player, replace: name => name == "Jaw" ? "\"Jaw\":{\"Value\":1.5}" : null),
            "above 255" => CustomizeReferences.For(player, replace: name => name == "Jaw" ? "\"Jaw\":{\"Value\":256}" : null),
            "highlights low bit" => CustomizeReferences.For(player, replace: name => name == "Highlights" ? "\"Highlights\":{\"Value\":1}" : null),
            "facial feature" => CustomizeReferences.For(player, replace: name => name == "FacialFeature1" ? "\"FacialFeature1\":{\"Value\":2}" : null),
            "eye shape" => CustomizeReferences.For(player, replace: name => name == "EyeShape" ? "\"EyeShape\":{\"Value\":128}" : null),
            "model" => CustomizeReferences.For(player).Replace("\"Customize\":{", "\"Customize\":{\"ModelId\":5,", StringComparison.Ordinal),
            "array" => CustomizeReferences.For(player).Replace("\"Customize\":{", "\"Customize\":{\"Array\":\"AAAA\",", StringComparison.Ordinal),
            "race" => CustomizeReferences.For(CustomizeReferences.Identity(6, 1, 0)),
            "clan" => CustomizeReferences.For(CustomizeReferences.Identity(1, 2, 0)),
            "gender" => CustomizeReferences.For(CustomizeReferences.Identity(1, 1, 1)),
            _ => CustomizeReferences.For(player, replace: name => name == "BodyType" ? "\"BodyType\":{\"Value\":3,\"Apply\":true}" : null),
        };
        var (initialization, refusal) = HumanCustomizeInitialization.Decode(reference, 1, 1, 0, 1);
        Assert.Null(initialization);
        Assert.Equal(why, refusal);
    }

    // ---- The capture's identity, read with the same decode ----

    [Fact]
    public void TheIdentityIsReadWithTheSameDecodeTheSpawnUses()
    {
        var reference = CustomizeReferences.For(CustomizeReferences.Identity(8, 15, 0));

        var (identity, refusal) = HumanCustomizeInitialization.ReadIdentity(reference);

        Assert.Null(refusal);
        Assert.Equal(new HumanGlamourerIdentity(new RSyncStageCraft.Core.Appearance.AppearanceCharacterRace(8, 15, 0), 1), identity);
        Assert.NotNull(HumanCustomizeInitialization.Decode(reference, 8, 15, 0, 1).Initialization);
    }

    [Theory]
    [InlineData("no customize", "the entry's Glamourer reference has no Customize")]
    [InlineData("empty", "the entry's Glamourer reference is empty")]
    [InlineData("missing", "the entry's Customize has no Face")]
    public void AnIncompleteReferenceGivesNoIdentity(string problem, string why)
    {
        var reference = problem switch
        {
            "no customize" => "{\"FileVersion\":1,\"Equipment\":{}}",
            "empty" => string.Empty,
            _ => CustomizeReferences.For(CustomizeReferences.TestPlayer(), replace: name => name == "Face" ? "" : null),
        };

        var (identity, refusal) = HumanCustomizeInitialization.ReadIdentity(reference);

        Assert.Null(identity);
        Assert.Equal(why, refusal);
        Assert.Equal(why, HumanCustomizeInitialization.Decode(reference, 1, 1, 0, 1).Refusal);
    }
}
