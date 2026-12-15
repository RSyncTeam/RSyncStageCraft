#nullable enable
using System.IO.Compression;
using System.Text;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Protocol 8 uses the same behavior in both build configurations. Test
/// bounded decoding of stored state, changing
/// only <c>Equipment.Weapon</c> while preserving all other bytes, the self-check,
/// the reference edit, the payload's form, and the unchanged comparison rules.
/// Protocol 8: <see cref="HumanWeaponDisplay"/>'s payload for each weapon
/// visibility and the settings' text.
/// </summary>
public sealed class WeaponVisibilityEditTests
{
    /// <summary>A plain state as Glamourer exports it, with numbers whose text a re-serializer would change.</summary>
    private const string Json =
        "{\"FileVersion\":1,\"Equipment\":{\"MainHand\":{\"ItemId\":18446744073709551615,\"Stain\":0,\"Stain2\":0,\"Crest\":false,\"Apply\":true," +
        "\"ApplyStain\":true,\"ApplyCrest\":true},\"Head\":{\"ItemId\":10032,\"Stain\":12,\"Stain2\":0,\"Apply\":true,\"ApplyStain\":true}," +
        "\"Hat\":{\"Show\":true,\"Apply\":true},\"Weapon\":{\"Show\":true,\"Apply\":true},\"Visor\":{\"IsToggled\":false,\"Apply\":true}}," +
        "\"Customize\":{\"ModelId\":0,\"Race\":{\"Value\":1,\"Apply\":true}},\"Parameters\":{\"SkinDiffuse\":{\"Red\":1.50,\"Green\":1e2," +
        "\"Blue\":-0.0,\"Apply\":true}},\"Materials\":{\"Weapon\":{\"Enabled\":false}},\"Weapon\":{\"Show\":true}}";

    private static string Hidden(string json) =>
        json.Replace("\"Weapon\":{\"Show\":true,\"Apply\":true}", "\"Weapon\":{\"Show\":false,\"Apply\":true}", StringComparison.Ordinal);

    /// <summary>Base64 of the version byte, then gzip of the bytes, as Glamourer 1.7.1.3 exports a state.</summary>
    private static string State(byte[] json, byte version = WeaponVisibilityEdit.StateVersion)
    {
        using var output = new MemoryStream();
        output.WriteByte(version);
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(json);
        return Convert.ToBase64String(output.ToArray());
    }

    private static string State(string json) => State(Encoding.UTF8.GetBytes(json));

    /// <summary>
    /// A complete gzip member of empty input: the 10-byte header, one final fixed-Huffman block holding only its end
    /// code, then CRC-32 0 and size 0. GZipStream writes nothing at all for empty input, so this is built by hand.
    /// </summary>
    private static readonly byte[] EmptyGzipMember = [0x1F, 0x8B, 8, 0, 0, 0, 0, 0, 0, 0xFF, 0x03, 0x00, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>The copy's payload as text: base64 of plain UTF-8 JSON (no version byte, no gzip).</summary>
    private static string Decoded(string payload) => new UTF8Encoding(false, true).GetString(Convert.FromBase64String(payload));

    private static string? Refusal(string json) => WeaponVisibilityEdit.EditJson(Encoding.UTF8.GetBytes(json), false, out _, out _);

    [Fact]
    public void HiddenChangesOnlyTheWeaponValueAndKeepsEveryOtherByte()
    {
        var copy = WeaponVisibilityEdit.Edit(State(Json), Json, false, out var refusal);

        Assert.Null(refusal);
        Assert.NotNull(copy);
        Assert.Equal(Hidden(Json), Decoded(copy.State));
        Assert.Equal(Hidden(Json), copy.Reference);
        Assert.True(copy.StateChanged);
        Assert.True(copy.ReferenceChanged);
        Assert.Equal(Encoding.UTF8.GetByteCount(Json), copy.DecompressedBytes);
        // Numbers keep their exact text, and the other members named Weapon (top level, in Materials) are untouched.
        foreach (var kept in new[] { "18446744073709551615", "\"Red\":1.50", "\"Green\":1e2", "\"Blue\":-0.0", "\"Materials\":{\"Weapon\":{\"Enabled\":false}}",
                     ",\"Weapon\":{\"Show\":true}}" })
            Assert.Contains(kept, Decoded(copy.State), StringComparison.Ordinal);
    }

    [Fact]
    public void ThePayloadIsBase64OfPlainJsonTextStartingWithABrace()
    {
        var copy = WeaponVisibilityEdit.Edit(State(Json), Json, false, out _)!;

        var bytes = Convert.FromBase64String(copy.State);
        Assert.Equal((byte)'{', bytes[0]);
        Assert.Equal(Hidden(Json), new UTF8Encoding(false, true).GetString(bytes));
        Assert.Equal("weapon visibility copy (" + copy.DecompressedBytes + " decompressed byte(s))", copy.ToString());
    }

    [Fact]
    public void ShownOnAShownLookChangesNothingAndReportsNoChange()
    {
        var copy = WeaponVisibilityEdit.Edit(State(Json), Json, true, out var refusal);

        Assert.Null(refusal);
        Assert.Equal(Json, Decoded(copy!.State));
        Assert.Equal(Json, copy.Reference);
        Assert.False(copy.StateChanged);
        Assert.False(copy.ReferenceChanged);
    }

    [Fact]
    public void ShownOnAHiddenLookChangesTheWeaponValue()
    {
        var hidden = Hidden(Json);

        var copy = WeaponVisibilityEdit.Edit(State(hidden), hidden, true, out _)!;

        Assert.Equal(Json, Decoded(copy.State));
        Assert.True(copy.StateChanged);
        Assert.True(copy.ReferenceChanged);
    }

    [Theory]
    [InlineData("{ \"Show\" : true , \"Apply\" : true }")]
    [InlineData("{\"Apply\":true,\"Show\":true}")]
    [InlineData("{\"Show\":true,\"Apply\":false}")]
    [InlineData("{\"Show\":true}")]
    [InlineData("{\"Show\":true,\"Apply\":true,\"Extra\":1}")]
    public void AnyOtherWeaponValueIsReplacedWithTheExactNewValue(string weapon)
    {
        var json = Json.Replace("\"Weapon\":{\"Show\":true,\"Apply\":true}", "\"Weapon\":" + weapon, StringComparison.Ordinal);

        var copy = WeaponVisibilityEdit.Edit(State(json), json, true, out var refusal);

        Assert.Null(refusal);
        Assert.Equal(Json, Decoded(copy!.State));
        // Only the exact value counts as unchanged: whitespace alone is a change of text but not of value.
        Assert.Equal(!weapon.StartsWith("{ ", StringComparison.Ordinal), copy.StateChanged);
    }

    [Fact]
    public void TheStateAndTheReferenceAreEditedSeparately()
    {
        var hidden = Hidden(Json);

        var copy = WeaponVisibilityEdit.Edit(State(Json), hidden, false, out _)!;

        Assert.True(copy.StateChanged);
        Assert.False(copy.ReferenceChanged);
        Assert.Equal(hidden, copy.Reference);
    }

    [Fact]
    public void TheStoredStatesLimitsAndFormAreChecked()
    {
        Assert.Equal("is empty", WeaponVisibilityEdit.DecodeState(null, out _));
        Assert.Equal("is empty", WeaponVisibilityEdit.DecodeState(string.Empty, out _));
        Assert.Equal($"is longer than its {WeaponVisibilityEdit.MaximumStateText}-character limit",
            WeaponVisibilityEdit.DecodeState(new string('A', WeaponVisibilityEdit.MaximumStateText + 1), out _));
        Assert.Equal("is not base64", WeaponVisibilityEdit.DecodeState("not base64!", out _));
        Assert.Equal("is too short", WeaponVisibilityEdit.DecodeState(Convert.ToBase64String(new[] { WeaponVisibilityEdit.StateVersion }), out _));
        Assert.Equal("has version byte 5, not 6", WeaponVisibilityEdit.DecodeState(State(Encoding.UTF8.GetBytes(Json), 5), out _));
        // A plain JSON payload (first decoded byte '{') is not a stored state.
        Assert.Equal("has version byte 123, not 6", WeaponVisibilityEdit.DecodeState(Convert.ToBase64String(Encoding.UTF8.GetBytes(Json)), out _));
        Assert.Equal("does not decompress", WeaponVisibilityEdit.DecodeState(Convert.ToBase64String(new byte[] { 6, 1, 2, 3, 4, 5, 6, 7, 8, 9 }), out _));
        // A valid version byte and a valid gzip member that decompresses to zero bytes.
        var empty = new[] { WeaponVisibilityEdit.StateVersion }.Concat(EmptyGzipMember).ToArray();
        Assert.Equal("decompresses to nothing", WeaponVisibilityEdit.DecodeState(Convert.ToBase64String(empty), out var json));
        Assert.Empty(json);
    }

    [Fact]
    public void TheDecompressedSizeIsCapped()
    {
        var atLimit = new byte[WeaponVisibilityEdit.MaximumDecompressedBytes];
        Array.Fill(atLimit, (byte)' ');
        atLimit[0] = (byte)'{';
        Assert.Null(WeaponVisibilityEdit.DecodeState(State(atLimit), out var json));
        Assert.Equal(WeaponVisibilityEdit.MaximumDecompressedBytes, json.Length);

        var over = new byte[WeaponVisibilityEdit.MaximumDecompressedBytes + 1];
        Array.Fill(over, (byte)' ');
        Assert.Equal($"decompresses to more than its {WeaponVisibilityEdit.MaximumDecompressedBytes}-byte limit",
            WeaponVisibilityEdit.DecodeState(State(over), out json));
        Assert.Empty(json);
    }

    [Fact]
    public void InvalidUtf8IsRefusedNeverReplaced()
    {
        // {"x":"<0xFF>", then the rest of the state: well-formed apart from the one invalid byte.
        var json = Encoding.UTF8.GetBytes("{\"x\":\"").Append((byte)0xFF).Concat(Encoding.UTF8.GetBytes("\"," + Json[1..])).ToArray();

        Assert.Equal("is not valid UTF-8", WeaponVisibilityEdit.Check(json));
        Assert.Null(WeaponVisibilityEdit.Edit(State(json), Json, false, out var refusal));
        Assert.Equal("the stored state is not valid UTF-8", refusal);
    }

    [Theory]
    [InlineData("\uFEFF{\"FileVersion\":1}", "starts with a byte-order mark")]
    [InlineData(" {\"FileVersion\":1}", "does not start with {")]
    [InlineData("[1]", "does not start with {")]
    [InlineData("{\"FileVersion\":1,", "is not valid JSON within the depth limit")]
    [InlineData("{\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true},},}", "is not valid JSON within the depth limit")]
    [InlineData("{/*c*/\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true}}}", "is not valid JSON within the depth limit")]
    [InlineData("{\"FileVersion\":1,\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true}}}", "has a duplicate property name")]
    [InlineData("{\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true},\"Weapon\":{\"Show\":false,\"Apply\":true}}}", "has a duplicate property name")]
    [InlineData("{\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true},\"Weap\\u006fn\":{\"Show\":false}}}", "has a duplicate property name")]
    [InlineData("{\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Show\":false,\"Apply\":true}}}", "has a duplicate property name")]
    [InlineData("{\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true}},\"Materials\":{\"A\":{\"B\":1,\"B\":2}}}", "has a duplicate property name")]
    [InlineData("{\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true}}}", "does not have FileVersion 1")]
    [InlineData("{\"FileVersion\":2,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true}}}", "does not have FileVersion 1")]
    [InlineData("{\"FileVersion\":\"1\",\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true}}}", "does not have FileVersion 1")]
    [InlineData("{\"FileVersion\":1.0,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true}}}", "does not have FileVersion 1")]
    [InlineData("{\"FileVersion\":1,\"Identifier\":\"00000000-0000-0000-0000-000000000000\",\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true}}}",
        "has an Identifier, so it is not a plain state")]
    [InlineData("{\"FileVersion\":1}", "has no Equipment.Weapon object")]
    [InlineData("{\"FileVersion\":1,\"Equipment\":[]}", "has no Equipment.Weapon object")]
    [InlineData("{\"FileVersion\":1,\"Equipment\":{}}", "has no Equipment.Weapon object")]
    [InlineData("{\"FileVersion\":1,\"Equipment\":{\"Weapon\":true}}", "has no Equipment.Weapon object")]
    [InlineData("{\"FileVersion\":1,\"Equipment\":{\"Head\":{\"Weapon\":{\"Show\":true}}},\"Weapon\":{\"Show\":true}}", "has no Equipment.Weapon object")]
    public void TheShapeIsChecked(string json, string expected) => Assert.Equal(expected, Refusal(json));

    [Fact]
    public void TheDepthIsCapped()
    {
        string Nested(int depth) => "{\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":true}},\"Deep\":" +
            string.Concat(Enumerable.Repeat("[", depth)) + string.Concat(Enumerable.Repeat("]", depth)) + "}";

        // The root object is one level; 63 arrays inside it reach the cap of 64 exactly.
        Assert.Null(Refusal(Nested(WeaponVisibilityEdit.MaximumDepth - 1)));
        Assert.Equal("is not valid JSON within the depth limit", Refusal(Nested(WeaponVisibilityEdit.MaximumDepth)));
    }

    [Fact]
    public void TheReferencesLimitsAreChecked()
    {
        var state = State(Json);
        Assert.Null(WeaponVisibilityEdit.Edit(state, null, false, out var refusal));
        Assert.Equal("the stored reference is empty", refusal);
        Assert.Null(WeaponVisibilityEdit.Edit(state, "{\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":\"\uD800\"}}}", false, out refusal));
        Assert.Equal("the stored reference is not valid text", refusal);
        Assert.Null(WeaponVisibilityEdit.Edit(state, new string(' ', (int)WeaponVisibilityEdit.MaximumReferenceBytes + 1), false, out refusal));
        Assert.Equal($"the stored reference is larger than its {WeaponVisibilityEdit.MaximumReferenceBytes}-byte limit", refusal);
        // Within the UTF-16 length but over the byte limit once encoded.
        var wide = new string('é', (int)(WeaponVisibilityEdit.MaximumReferenceBytes / 2) + 1);
        Assert.Equal($"is larger than its {WeaponVisibilityEdit.MaximumReferenceBytes}-byte limit", WeaponVisibilityEdit.ReferenceBytes(wide, out _));
        Assert.Null(WeaponVisibilityEdit.Edit(state, "{\"FileVersion\":2,\"Equipment\":{\"Weapon\":{}}}", false, out refusal));
        Assert.Equal("the stored reference does not have FileVersion 1", refusal);
    }

    [Fact]
    public void AStateRefusalComesBeforeTheReference()
    {
        Assert.Null(WeaponVisibilityEdit.Edit(State("{\"FileVersion\":1}"), Json, false, out var refusal));
        Assert.Equal("the stored state has no Equipment.Weapon object", refusal);
    }

    [Fact]
    public void TheSelfCheckRefusesAnyOtherDifference()
    {
        var original = Encoding.UTF8.GetBytes(Json);
        Assert.Null(WeaponVisibilityEdit.SelfCheck(original, Encoding.UTF8.GetBytes(Hidden(Json)), false));

        string Check(string edited) => WeaponVisibilityEdit.SelfCheck(original, Encoding.UTF8.GetBytes(edited), false) ?? "passed";

        Assert.Equal("fails its self-check: Equipment.Weapon is not the new value", Check(Json));
        Assert.Equal("fails its self-check: Equipment.Weapon is not the new value",
            Check(Json.Replace("\"Weapon\":{\"Show\":true,\"Apply\":true}", "\"Weapon\":{ \"Show\":false,\"Apply\":true}", StringComparison.Ordinal)));
        Assert.Equal("fails its self-check: Equipment.Head differs", Check(Hidden(Json).Replace("\"Stain\":12", "\"Stain\":13", StringComparison.Ordinal)));
        Assert.Equal("fails its self-check: Parameters differs", Check(Hidden(Json).Replace("1.50", "1.5", StringComparison.Ordinal)));
        Assert.Equal("fails its self-check: an Equipment member differs in name or order",
            Check(Hidden(Json).Replace("\"Hat\":", "\"Hats\":", StringComparison.Ordinal)));
        Assert.Equal("fails its self-check: a top-level member differs in name or order",
            Check(Hidden(Json).Replace("\"Customize\":", "\"Customise\":", StringComparison.Ordinal)));
        Assert.Equal("fails its self-check: the copy has a different number of top-level members",
            Check(Hidden(Json)[..^1] + ",\"Extra\":1}"));
        Assert.Equal("fails its self-check: Equipment has a different number of members",
            Check(Hidden(Json).Replace("\"Hat\":{\"Show\":true,\"Apply\":true},", string.Empty, StringComparison.Ordinal)));
        Assert.Equal("fails its self-check: the copy has an Identifier, so it is not a plain state",
            Check(Hidden(Json).Replace("{\"FileVersion\":1,", "{\"FileVersion\":1,\"Identifier\":\"x\",", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheWeaponSpanIsEquipmentWeaponOnly()
    {
        var json = Encoding.UTF8.GetBytes(Json);

        Assert.Null(WeaponVisibilityEdit.WeaponSpan(json, out var start, out var end));

        var target = Encoding.UTF8.GetBytes("\"Weapon\":{\"Show\":true,\"Apply\":true}");
        var at = json.AsSpan().IndexOf(target) + "\"Weapon\":".Length;
        Assert.Equal(at, start);
        Assert.Equal("{\"Show\":true,\"Apply\":true}", Encoding.UTF8.GetString(json, start, end - start));
    }

    [Fact]
    public void TheNewValueIsExactlyGlamourersForm()
    {
        Assert.Equal("{\"Show\":false,\"Apply\":true}", Encoding.UTF8.GetString(WeaponVisibilityEdit.WeaponValue(false)));
        Assert.Equal("{\"Show\":true,\"Apply\":true}", Encoding.UTF8.GetString(WeaponVisibilityEdit.WeaponValue(true)));
    }

    [Fact]
    public void TheStoredWeaponIsReadForTheUnchangedDraw()
    {
        Assert.Equal<(bool?, bool)?>((true, true), WeaponVisibilityEdit.StoredWeapon(Json));
        Assert.Equal<(bool?, bool)?>((false, true), WeaponVisibilityEdit.StoredWeapon(Hidden(Json)));
        Assert.Equal<(bool?, bool)?>((true, false),
            WeaponVisibilityEdit.StoredWeapon("{\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":true,\"Apply\":false}}}"));
        Assert.Equal<(bool?, bool)?>((null, true),
            WeaponVisibilityEdit.StoredWeapon("{\"FileVersion\":1,\"Equipment\":{\"Weapon\":{\"Show\":1,\"Apply\":true}}}"));
        Assert.Null(WeaponVisibilityEdit.StoredWeapon(null));
        Assert.Null(WeaponVisibilityEdit.StoredWeapon("{\"FileVersion\":1}"));
    }

    [Fact]
    public void TheComparisonRulesAreUnchangedAndStrictOnTheWeaponSetting()
    {
        // The edited reference against a readback that holds the edit: equal. Against one that does not: Equipment differs.
        var reference = WeaponVisibilityEdit.Edit(State(Json), Json, false, out _)!.Reference;

        Assert.Empty(HumanGlamourerComparison.Compare(reference, Hidden(Json))!.Differing);
        Assert.Equal(new[] { "Equipment" }, HumanGlamourerComparison.Compare(reference, Json)!.Differing);
        // The weapon slots stay out of the comparison, as before.
        Assert.Empty(HumanGlamourerComparison.Compare(reference,
            Hidden(Json).Replace("18446744073709551615", "1", StringComparison.Ordinal))!.Differing);
    }

    private static readonly string Reference = Json;

    [Fact]
    public void AsSavedLookAppliesTheStoredStateAndReferenceUnchanged()
    {
        var state = State(Json);
        var payload = HumanWeaponDisplay.Payload(state, Reference, HumanWeaponVisibility.AsSavedLook, out var refusal);
        Assert.Null(refusal);
        Assert.Equal(new HumanGlamourerPayload(state, HumanActorGlamourerStage.EquipmentAndCustomization, Reference), payload);
        // Even a state the visibility edit would refuse is applied unchanged: As saved look never edits.
        var plain = Convert.ToBase64String(Encoding.UTF8.GetBytes("not an export"));
        Assert.Equal(plain, HumanWeaponDisplay.Payload(plain, "{}", HumanWeaponVisibility.AsSavedLook, out _)!.State);
    }

    [Theory]
    [InlineData(HumanWeaponVisibility.Hidden, false)]
    [InlineData(HumanWeaponVisibility.Shown, true)]
    public void HiddenAndShownApplyM1asCopyWithTheEditedReference(HumanWeaponVisibility value, bool show)
    {
        var saved = show ? Hidden(Json) : Json;
        var payload = HumanWeaponDisplay.Payload(State(saved), saved, value, out var refusal);
        Assert.Null(refusal);
        Assert.NotNull(payload);
        Assert.Equal(HumanActorGlamourerStage.EquipmentAndCustomization, payload!.Flags);
        var expected = show ? Json : Hidden(Json);
        Assert.Equal(expected, payload.Reference);
        // The copy is plain JSON (base64 of UTF-8 text, not a Glamourer export), edited at Equipment.Weapon only.
        Assert.Equal(expected, Decoded(payload.State));
    }

    [Fact]
    public void ARefusedEditAppliesNothingAndNamesTheWeaponSetting()
    {
        var plain = Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic glamourer state"));
        Assert.Null(HumanWeaponDisplay.Payload(plain, Reference, HumanWeaponVisibility.Hidden, out var refusal));
        Assert.Equal("its weapon setting could not be applied: the stored state has version byte 115, not 6", refusal);
        Assert.Null(HumanWeaponDisplay.Payload(State(Json), "{\"FileVersion\":1}", HumanWeaponVisibility.Shown, out refusal));
        Assert.StartsWith("its weapon setting could not be applied: the stored reference ", refusal);
        Assert.Null(HumanWeaponDisplay.Payload(State(Json), Reference, default, out refusal));
        Assert.Equal("its weapon setting is not known", refusal);
    }

    [Fact]
    public void TheSavedLooksOwnSettingIsReadFromItsReference()
    {
        Assert.Equal(HumanSavedWeapon.Shown, HumanWeaponDisplay.SavedOf(Json));
        Assert.Equal(HumanSavedWeapon.Hidden, HumanWeaponDisplay.SavedOf(Hidden(Json)));
        Assert.Equal(HumanSavedWeapon.AsTheGameDrawsIt, HumanWeaponDisplay.SavedOf(
            Json.Replace("\"Weapon\":{\"Show\":true,\"Apply\":true}", "\"Weapon\":{\"Show\":true,\"Apply\":false}", StringComparison.Ordinal)));
        Assert.Equal(HumanSavedWeapon.NotYetKnown, HumanWeaponDisplay.SavedOf(null));
        Assert.Equal(HumanSavedWeapon.NotYetKnown, HumanWeaponDisplay.SavedOf("{\"FileVersion\":1}"));
    }

    [Theory]
    [InlineData(HumanWeaponVisibility.Shown, HumanSavedWeapon.Hidden, true, null)]
    [InlineData(HumanWeaponVisibility.Hidden, HumanSavedWeapon.Shown, false, null)]
    [InlineData(HumanWeaponVisibility.AsSavedLook, HumanSavedWeapon.Shown, true, HumanWeaponDisplay.AsSavedLook)]
    [InlineData(HumanWeaponVisibility.AsSavedLook, HumanSavedWeapon.Hidden, false, HumanWeaponDisplay.AsSavedLook)]
    [InlineData(HumanWeaponVisibility.AsSavedLook, HumanSavedWeapon.NotYetKnown, false, HumanWeaponDisplay.AsSavedLookNotYetKnown)]
    [InlineData(HumanWeaponVisibility.AsSavedLook, HumanSavedWeapon.AsTheGameDrawsIt, false, HumanWeaponDisplay.AsTheGameDrawsIt)]
    public void TheCheckboxShowsTheSettingAndOnAsSavedLookTheSavedLooksValue(HumanWeaponVisibility value, HumanSavedWeapon saved, bool ticked,
        string? note)
    {
        Assert.Equal(ticked, HumanWeaponDisplay.Ticked(value, saved));
        Assert.Equal(note, HumanWeaponDisplay.Note(value, saved));
        // A click sends the opposite of what the checkbox shows.
        Assert.Equal(ticked ? HumanWeaponVisibility.Hidden : HumanWeaponVisibility.Shown, HumanWeaponDisplay.Toggled(ticked));
        Assert.StartsWith("Sheathed weapon: ", HumanWeaponDisplay.Describe(value, saved));
    }

    [Fact]
    public void ThePostApplyWeaponReadBackNamesOnlyEquipmentWeaponsShowAndApply()
    {
        var hidden = Hidden(Json);
        Assert.Equal("hidden, applied, as the reference applies it", HumanGlamourerComparison.WeaponReadback(hidden, hidden));
        Assert.Equal("shown, applied, as the reference applies it", HumanGlamourerComparison.WeaponReadback(Json, Json));
        Assert.Equal("shown, applied, but the reference applies hidden, applied", HumanGlamourerComparison.WeaponReadback(hidden, Json));
        var unapplied = Json.Replace("\"Weapon\":{\"Show\":true,\"Apply\":true}", "\"Weapon\":{\"Show\":true}", StringComparison.Ordinal);
        Assert.Equal("not applied by the reference (the game draws it); the readback shown, applied",
            HumanGlamourerComparison.WeaponReadback(unapplied, Json));
        Assert.Equal("the reference shown, applied, the readback has no Equipment.Weapon",
            HumanGlamourerComparison.WeaponReadback(Json, "{\"Equipment\":{}}"));
        Assert.Equal("the reference has no Equipment.Weapon, the readback has no Equipment.Weapon",
            HumanGlamourerComparison.WeaponReadback("not json", "[]"));
        // Scoped: no other member's name or value reaches the text.
        foreach (var text in new[] { HumanGlamourerComparison.WeaponReadback(hidden, Json), HumanGlamourerComparison.WeaponReadback(Json, Json) })
        {
            Assert.DoesNotContain("ItemId", text, StringComparison.Ordinal);
            Assert.DoesNotContain("10032", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Hat", text, StringComparison.Ordinal);
        }
    }
}
