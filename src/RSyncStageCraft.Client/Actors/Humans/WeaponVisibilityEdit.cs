using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// Visibility edit result. The temporary copy of the stored state (base64 of plain
/// UTF-8 JSON text) and the comparison reference with the same edit, whether
/// each edit changed anything, and the decompressed size of the stored state.
/// It is held in memory only and never stored.
/// </summary>
internal sealed record WeaponVisibilityCopy(string State, string Reference, bool StateChanged, bool ReferenceChanged, int DecompressedBytes)
{
    /// <summary>Never the data.</summary>
    public override string ToString() => $"weapon visibility copy ({DecompressedBytes} decompressed byte(s))";
}

/// <summary>
/// To apply the visibility setting, use
/// a temporary copy of a saved look's Glamourer state that differs from it
/// only in <c>Equipment.Weapon</c>, and the comparison reference with the same
/// edit. Protocol 8: a shared human's <see cref="RSyncStageCraft.Core.Protocol.HumanWeaponVisibility"/>
/// other than <c>AsSavedLook</c> is drawn from this copy, made during the
/// human's background preparation; the bundle itself never changes. The probe
/// runner (Debug only) uses it too.
/// <list type="bullet">
/// <item>The stored state is outside data: its base64 text is read up to
/// 2 MiB, its first decoded byte must be 6 (Glamourer 1.7.1.3's version byte
/// before the gzip data), and it is decompressed up to 2 MiB.</item>
/// <item>The JSON must be valid UTF-8 with no byte-order mark, start with
/// <c>{</c>, parse within a depth of 64, have no duplicate property name
/// anywhere, have <c>FileVersion</c> 1 and no <c>Identifier</c> (so
/// Glamourer reads it through <c>DesignBase.LoadDesignBase</c>, the path the
/// source reading covered), and hold an <c>Equipment</c> object with a
/// <c>Weapon</c> object.</item>
/// <item>The edit replaces the bytes of the <c>Equipment.Weapon</c> value
/// only; every other byte is kept as it was, numbers included.</item>
/// <item>The self-check parses the result again and compares it with the
/// original, member by member, by raw text, leaving out only
/// <c>Equipment.Weapon</c>, which must be exactly the new value.</item>
/// </list>
/// Anything that fails refuses, with the reason; nothing is applied then.
/// Values never appear in a reason.
/// </summary>
internal static class WeaponVisibilityEdit
{
    /// <summary>The stored state's base64 text, at most (RSC's existing limit for Glamourer text).</summary>
    internal const int MaximumStateText = GameAppearanceCaptureReader.MaximumGlamourerTextLength;

    /// <summary>The stored state's decompressed JSON, at most.</summary>
    internal const int MaximumDecompressedBytes = 2 * 1024 * 1024;

    /// <summary>The comparison reference's UTF-8 text, at most (the bundle format's reference limit, applied here).</summary>
    internal const long MaximumReferenceBytes = AppearanceLimits.MaximumHumanGlamourerReferenceBytes;

    internal const int MaximumDepth = 64;

    /// <summary>Glamourer 1.7.1.3's version byte before the gzip data of an exported state.</summary>
    internal const byte StateVersion = 6;

    private const int ChunkBytes = 81920;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        MaxDepth = MaximumDepth,
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };

    private static readonly JsonReaderOptions ReaderOptions = new()
    {
        MaxDepth = MaximumDepth,
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };

    /// <summary>The new <c>Equipment.Weapon</c> value, as Glamourer writes it.</summary>
    internal static byte[] WeaponValue(bool show) => show ? "{\"Show\":true,\"Apply\":true}"u8.ToArray() : "{\"Show\":false,\"Apply\":true}"u8.ToArray();

    /// <summary>
    /// The copy for <paramref name="show"/>: the stored state and the
    /// reference, each edited at <c>Equipment.Weapon</c> only and self-checked.
    /// Null with the reason when anything does not hold.
    /// </summary>
    internal static WeaponVisibilityCopy? Edit(string? state, string? reference, bool show, out string? refusal)
    {
        refusal = null;
        if (DecodeState(state, out var stateJson) is { } badState)
        {
            refusal = "the stored state " + badState;
            return null;
        }
        if (EditJson(stateJson, show, out var editedState, out var stateChanged) is { } stateProblem)
        {
            refusal = "the stored state " + stateProblem;
            return null;
        }
        if (ReferenceBytes(reference, out var referenceJson) is { } badReference)
        {
            refusal = "the stored reference " + badReference;
            return null;
        }
        if (EditJson(referenceJson, show, out var editedReference, out var referenceChanged) is { } referenceProblem)
        {
            refusal = "the stored reference " + referenceProblem;
            return null;
        }
        return new WeaponVisibilityCopy(Convert.ToBase64String(editedState), StrictUtf8.GetString(editedReference), stateChanged, referenceChanged,
            stateJson.Length);
    }

    /// <summary>
    /// The reference's <c>Equipment.Weapon</c> as stored, for the log of an
    /// unchanged draw: its <c>Show</c> when it is a boolean, and whether
    /// <c>Apply</c> is true. Null when the reference does not pass the checks.
    /// </summary>
    internal static (bool? Show, bool Apply)? StoredWeapon(string? reference)
    {
        if (ReferenceBytes(reference, out var json) is not null || Check(json) is not null)
            return null;
        using var document = JsonDocument.Parse(json, DocumentOptions);
        var weapon = document.RootElement.GetProperty("Equipment").GetProperty("Weapon");
        bool? show = weapon.TryGetProperty("Show", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.ValueKind == JsonValueKind.True
            : null;
        return (show, weapon.TryGetProperty("Apply", out var apply) && apply.ValueKind == JsonValueKind.True);
    }

    /// <summary>The stored state's JSON bytes: the bounded base64 decode, the version byte and the bounded decompression.</summary>
    internal static string? DecodeState(string? state, out byte[] json)
    {
        json = [];
        if (string.IsNullOrEmpty(state))
            return "is empty";
        if (state.Length > MaximumStateText)
            return $"is longer than its {MaximumStateText}-character limit";
        var decoded = new byte[(state.Length / 4 * 3) + 3];
        if (!Convert.TryFromBase64String(state, decoded, out var written))
            return "is not base64";
        if (written < 2)
            return "is too short";
        if (decoded[0] != StateVersion)
            return $"has version byte {decoded[0]}, not {StateVersion}";
        try
        {
            using var input = new MemoryStream(decoded, 1, written - 1, writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var chunk = new byte[ChunkBytes];
            int read;
            while ((read = gzip.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (output.Length + read > MaximumDecompressedBytes)
                    return $"decompresses to more than its {MaximumDecompressedBytes}-byte limit";
                output.Write(chunk, 0, read);
            }
            json = output.ToArray();
        }
        catch (InvalidDataException)
        {
            return "does not decompress";
        }
        return json.Length == 0 ? "decompresses to nothing" : null;
    }

    /// <summary>The reference's UTF-8 bytes within its limit.</summary>
    internal static string? ReferenceBytes(string? reference, out byte[] json)
    {
        json = [];
        if (string.IsNullOrEmpty(reference))
            return "is empty";
        // A UTF-16 length over the byte limit is always over it in UTF-8 too (each UTF-16 unit is at least one byte).
        if (reference.Length > MaximumReferenceBytes)
            return $"is larger than its {MaximumReferenceBytes}-byte limit";
        try
        {
            json = StrictUtf8.GetBytes(reference);
        }
        catch (EncoderFallbackException)
        {
            return "is not valid text";
        }
        return json.Length > MaximumReferenceBytes ? $"is larger than its {MaximumReferenceBytes}-byte limit" : null;
    }

    /// <summary>
    /// The shape checks, then the edit of <c>Equipment.Weapon</c>'s bytes,
    /// then the self-check. <paramref name="changed"/> is false when the
    /// stored value already equals the new one.
    /// </summary>
    internal static string? EditJson(byte[] json, bool show, out byte[] edited, out bool changed)
    {
        edited = [];
        changed = false;
        if (Check(json) is { } problem)
            return problem;
        if (WeaponSpan(json, out var start, out var end) is { } missing)
            return missing;
        using (var original = JsonDocument.Parse(json, DocumentOptions))
            changed = !IsWeaponValue(original.RootElement.GetProperty("Equipment").GetProperty("Weapon"), show);
        var value = WeaponValue(show);
        var result = new byte[json.Length - (end - start) + value.Length];
        json.AsSpan(0, start).CopyTo(result);
        value.CopyTo(result.AsSpan(start));
        json.AsSpan(end).CopyTo(result.AsSpan(start + value.Length));
        if (SelfCheck(json, result, show) is { } different)
            return different;
        edited = result;
        return null;
    }

    /// <summary>
    /// The shape checks: valid UTF-8 with no byte-order mark, starting with
    /// <c>{</c>; a JSON object within the depth cap with no duplicate name
    /// anywhere; <c>FileVersion</c> 1, no <c>Identifier</c>, and an
    /// <c>Equipment</c> object holding a <c>Weapon</c> object.
    /// </summary>
    internal static string? Check(byte[] json)
    {
        if (json.Length == 0)
            return "is empty";
        if (json.Length >= 3 && json[0] == 0xEF && json[1] == 0xBB && json[2] == 0xBF)
            return "starts with a byte-order mark";
        if (json[0] != (byte)'{')
            return "does not start with {";
        if (!Utf8.IsValid(json))
            return "is not valid UTF-8";
        try
        {
            using var document = JsonDocument.Parse(json, DocumentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return "is not a JSON object";
            if (HasDuplicateName(root))
                return "has a duplicate property name";
            if (!root.TryGetProperty("FileVersion", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var number) || number != 1)
                return "does not have FileVersion 1";
            if (root.TryGetProperty("Identifier", out _))
                return "has an Identifier, so it is not a plain state";
            if (!root.TryGetProperty("Equipment", out var equipment) || equipment.ValueKind != JsonValueKind.Object ||
                !equipment.TryGetProperty("Weapon", out var weapon) || weapon.ValueKind != JsonValueKind.Object)
                return "has no Equipment.Weapon object";
            return null;
        }
        catch (JsonException)
        {
            return "is not valid JSON within the depth limit";
        }
    }

    /// <summary>
    /// The byte range of the <c>Equipment.Weapon</c> value: from its opening
    /// brace to just after its closing brace. The JSON has passed
    /// <see cref="Check"/>, so each name occurs once.
    /// </summary>
    internal static string? WeaponSpan(byte[] json, out int start, out int end)
    {
        start = -1;
        end = -1;
        try
        {
            var reader = new Utf8JsonReader(json, ReaderOptions);
            var inEquipment = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (!inEquipment && reader.CurrentDepth == 1 && reader.ValueTextEquals("Equipment"u8))
                    {
                        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                            return "has no Equipment object";
                        inEquipment = true;
                        continue;
                    }
                    if (inEquipment && reader.CurrentDepth == 2 && reader.ValueTextEquals("Weapon"u8))
                    {
                        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                            return "has no Equipment.Weapon object";
                        var opening = checked((int)reader.TokenStartIndex);
                        if (!reader.TrySkip() || reader.TokenType != JsonTokenType.EndObject)
                            return "has an incomplete Equipment.Weapon object";
                        start = opening;
                        end = checked((int)reader.BytesConsumed);
                        return null;
                    }
                }
                else if (inEquipment && reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 1)
                {
                    inEquipment = false;
                }
            }
        }
        catch (JsonException)
        {
            return "is not valid JSON within the depth limit";
        }
        return "has no Equipment.Weapon object";
    }

    /// <summary>
    /// The self-check: the edited JSON passes <see cref="Check"/>; its
    /// top-level members and its <c>Equipment</c> members have the same names
    /// in the same order as the original's, each with the same raw text,
    /// except <c>Equipment.Weapon</c>, which must be exactly the new value.
    /// </summary>
    internal static string? SelfCheck(byte[] original, byte[] edited, bool show)
    {
        if (Check(edited) is { } problem)
            return "fails its self-check: the copy " + problem;
        using var before = JsonDocument.Parse(original, DocumentOptions);
        using var after = JsonDocument.Parse(edited, DocumentOptions);
        var oldMembers = before.RootElement.EnumerateObject().ToArray();
        var newMembers = after.RootElement.EnumerateObject().ToArray();
        if (oldMembers.Length != newMembers.Length)
            return "fails its self-check: the copy has a different number of top-level members";
        for (var i = 0; i < oldMembers.Length; i++)
        {
            if (!string.Equals(oldMembers[i].Name, newMembers[i].Name, StringComparison.Ordinal))
                return "fails its self-check: a top-level member differs in name or order";
            if (oldMembers[i].Name != "Equipment")
            {
                if (!string.Equals(oldMembers[i].Value.GetRawText(), newMembers[i].Value.GetRawText(), StringComparison.Ordinal))
                    return $"fails its self-check: {oldMembers[i].Name} differs";
                continue;
            }
            var oldSlots = oldMembers[i].Value.EnumerateObject().ToArray();
            var newSlots = newMembers[i].Value.EnumerateObject().ToArray();
            if (oldSlots.Length != newSlots.Length)
                return "fails its self-check: Equipment has a different number of members";
            for (var j = 0; j < oldSlots.Length; j++)
            {
                if (!string.Equals(oldSlots[j].Name, newSlots[j].Name, StringComparison.Ordinal))
                    return "fails its self-check: an Equipment member differs in name or order";
                if (oldSlots[j].Name == "Weapon")
                {
                    if (!IsWeaponValue(newSlots[j].Value, show) ||
                        !string.Equals(newSlots[j].Value.GetRawText(), Encoding.UTF8.GetString(WeaponValue(show)), StringComparison.Ordinal))
                        return "fails its self-check: Equipment.Weapon is not the new value";
                    continue;
                }
                if (!string.Equals(oldSlots[j].Value.GetRawText(), newSlots[j].Value.GetRawText(), StringComparison.Ordinal))
                    return $"fails its self-check: Equipment.{oldSlots[j].Name} differs";
            }
        }
        return null;
    }

    /// <summary>True when <paramref name="weapon"/> is exactly <c>{"Show":show,"Apply":true}</c>, in that order.</summary>
    internal static bool IsWeaponValue(JsonElement weapon, bool show)
    {
        if (weapon.ValueKind != JsonValueKind.Object)
            return false;
        var members = weapon.EnumerateObject().ToArray();
        return members.Length == 2 &&
            members[0].Name == "Show" && members[0].Value.ValueKind == (show ? JsonValueKind.True : JsonValueKind.False) &&
            members[1].Name == "Apply" && members[1].Value.ValueKind == JsonValueKind.True;
    }

    /// <summary>True when any object at any depth repeats a property name.</summary>
    private static bool HasDuplicateName(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in element.EnumerateObject())
                {
                    if (!names.Add(member.Name) || HasDuplicateName(member.Value))
                        return true;
                }
                return false;
            }
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (HasDuplicateName(item))
                        return true;
                }
                return false;
            default:
                return false;
        }
    }
}
