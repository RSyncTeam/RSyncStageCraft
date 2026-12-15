using System.Text.Json;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// The look's identity as Glamourer's structured state gives it: the race,
/// clan and gender bytes and the body-type byte of its <c>"Customize"</c>,
/// from the same fail-closed decode the spawn uses.
/// </summary>
public sealed record HumanGlamourerIdentity(AppearanceCharacterRace Race, byte BodyType);

/// <summary>
/// The actor's 26-byte customize array (every
/// exported field; byte 7's unexported bits per policy P7-a), decoded
/// before anything is created from the entry's stored Glamourer readback
/// reference (C7, <c>GetState</c> as JSON), and written to the
/// hidden actor before its first draw.
/// <para>The reference's <c>"Customize"</c> object is Glamourer 1.7.1.3's
/// <c>DesignBase.SerializeCustomize</c> for a human: one object per
/// <c>CustomizeIndex</c> member, named by the member's identifier (ImSharp's
/// <c>StringU8</c> from <c>Enum.GetNames</c>), each
/// <c>{"Value": n, "Apply": true}</c> with <c>Apply</c> written only when
/// true; <c>ModelId</c> only when not 0; <c>Wetness</c>. Each value is the
/// raw byte masked by its field, unshifted (Penumbra.GameData
/// <c>CustomizeArray.Get</c>); the offsets and masks are Penumbra.GameData
/// c4f068c4's <c>ToByteAndMask</c>.</para>
/// <para>Fail-closed: anything else (a field missing, repeated, unknown, a
/// value outside 0–255 or outside its mask, a non-zero <c>ModelId</c>, an
/// <c>Array</c>, an identity that contradicts the entry's) refuses before
/// creation. No default is filled.</para>
/// <para>Byte 7's bits 0x7F are in no field, so the export does not carry
/// them. Under <see cref="Policy"/>, the receiver's
/// own bits are kept as the copies left them. That is the receiver's data,
/// not the saved look's, and not an exact reconstruction. Only the policy is
/// ever logged, never those bits.</para>
/// </summary>
public sealed class HumanCustomizeInitialization
{
    /// <summary>Policy for the unexported bits of byte 7.</summary>
    public const string Policy = "P7-a";

    /// <summary>Byte 7's bits that no field covers.</summary>
    public const byte UnexportedMask = 0x7F;

    /// <summary>The byte whose low bits the export omits.</summary>
    public const int UnexportedByte = 7;

    /// <summary>The 36 fields in Penumbra.GameData c4f068c4's declaration order: the JSON name, the byte and the mask.</summary>
    internal static readonly IReadOnlyList<(string Name, int Byte, byte Mask)> Fields =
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

    private readonly byte[] exported;

    private HumanCustomizeInitialization(byte[] exported) => this.exported = exported;

    /// <summary>The 26 bytes the export carries; byte 7's bits 0x7F are 0 here and are never taken from it.</summary>
    public IReadOnlyList<byte> Exported => exported;

    /// <summary>
    /// The decoded export, or null with the refusal. <paramref name="race"/>
    /// to <paramref name="bodyType"/> are the entry's own identity fields: the
    /// export must carry exactly these. Total: never throws.
    /// </summary>
    public static (HumanCustomizeInitialization? Initialization, string? Refusal) Decode(
        string? reference, byte race, byte tribe, byte sex, byte bodyType)
    {
        var (bytes, refusal) = Parse(reference);
        if (bytes is null)
            return (null, refusal);
        if (bytes[0] != race || bytes[4] != tribe || bytes[1] != sex || bytes[2] != bodyType)
            return (null, FormattableString.Invariant(
                $"the entry's Customize (race {bytes[0]} clan {bytes[4]} gender {bytes[1]} body {bytes[2]}) contradicts its identity (race {race} clan {tribe} gender {sex} body {bodyType})"));
        return (new HumanCustomizeInitialization(bytes), null);
    }

    /// <summary>
    /// The identity a reference carries (race 0x00, clan 0x04, gender 0x01,
    /// body type 0x02), after the same whole, fail-closed decode as
    /// <see cref="Decode(string?, byte, byte, byte, byte)"/>; null with the
    /// refusal otherwise. Total: never throws.
    /// </summary>
    public static (HumanGlamourerIdentity? Identity, string? Refusal) ReadIdentity(string? reference)
    {
        var (bytes, refusal) = Parse(reference);
        return bytes is null
            ? (null, refusal)
            : (new HumanGlamourerIdentity(new AppearanceCharacterRace(bytes[0], bytes[4], bytes[1]), bytes[2]), null);
    }

    private static (byte[]? Bytes, string? Refusal) Parse(string? reference)
    {
        if (string.IsNullOrEmpty(reference))
            return (null, "the entry's Glamourer reference is empty");
        try
        {
            using var document = JsonDocument.Parse(reference, new JsonDocumentOptions { MaxDepth = 64 });
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            return (null, "the entry's Glamourer reference is not valid JSON");
        }
    }

    private static (byte[]? Bytes, string? Refusal) Parse(JsonElement root)
    {
        if (Properties(root) is not { } top)
            return (null, "the entry's Glamourer reference is not one JSON object with unique names");
        if (!top.TryGetValue("Customize", out var customizeElement))
            return (null, "the entry's Glamourer reference has no Customize");
        if (Properties(customizeElement) is not { } customize)
            return (null, "the entry's Customize is not an object with unique names");
        if (customize.ContainsKey("Array"))
            return (null, "the entry's Customize is a non-human array");
        if (customize.TryGetValue("ModelId", out var model) &&
            (model.ValueKind != JsonValueKind.Number || !model.TryGetUInt32(out var modelId) || modelId != 0))
            return (null, "the entry's Customize names a non-human model");
        if (customize.TryGetValue("Wetness", out var wetness) && wetness.ValueKind != JsonValueKind.Object)
            return (null, "the entry's Customize has a malformed Wetness");
        foreach (var name in customize.Keys)
        {
            if (name is not ("ModelId" or "Wetness") && !Fields.Any(field => field.Name == name))
                return (null, "the entry's Customize has a field this version does not define");
        }

        var bytes = new byte[HumanPuppetFacts.CustomizeLength];
        foreach (var (name, offset, mask) in Fields)
        {
            if (!customize.TryGetValue(name, out var fieldElement))
                return (null, $"the entry's Customize has no {name}");
            if (Properties(fieldElement) is not { } field)
                return (null, $"the entry's {name} is not an object with unique names");
            foreach (var key in field.Keys)
            {
                if (key is not ("Value" or "Apply"))
                    return (null, $"the entry's {name} has an unexpected member");
            }
            if (field.TryGetValue("Apply", out var apply) && apply.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return (null, $"the entry's {name} has a malformed Apply");
            if (!field.TryGetValue("Value", out var valueElement) || valueElement.ValueKind != JsonValueKind.Number ||
                !valueElement.TryGetInt32(out var value) || value is < 0 or > 255)
                return (null, $"the entry's {name} has no value from 0 to 255");
            if ((value & ~mask) != 0)
                return (null, $"the entry's {name} has bits outside its field");
            bytes[offset] |= (byte)value;
        }
        return (bytes, null);
    }

    /// <summary>
    /// Policy P7-a: the export's 26 bytes, with byte 7's bits 0x7F the
    /// receiver's own from <paramref name="afterCopies"/> (what the copies
    /// left). Null when <paramref name="afterCopies"/> is not 26 bytes.
    /// </summary>
    public byte[]? Complete(byte[]? afterCopies)
    {
        if (afterCopies is not { Length: HumanPuppetFacts.CustomizeLength })
            return null;
        var bytes = (byte[])exported.Clone();
        bytes[UnexportedByte] = (byte)(bytes[UnexportedByte] | (afterCopies[UnexportedByte] & UnexportedMask));
        return bytes;
    }

    /// <summary>The first index at which two 26-byte arrays differ, or null when equal.</summary>
    public static int? FirstDifference(byte[] expected, byte[] actual)
    {
        for (var index = 0; index < HumanPuppetFacts.CustomizeLength; index++)
        {
            if (expected[index] != actual[index])
                return index;
        }
        return null;
    }

    /// <summary>Never the data.</summary>
    public override string ToString() => "customize initialization (" + Policy + ")";

    private static Dictionary<string, JsonElement>? Properties(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!properties.TryAdd(property.Name, property.Value))
                return null;
        }
        return properties;
    }
}
