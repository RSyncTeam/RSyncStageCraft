using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Phase 1's base-only scope, the readback's
/// applied-field comparison, the deformer re-check before the show
/// (U-5), the spawn steps (U-6) and the same-process marker (item 7).
/// Synthetic data only: no game, no IPC, no owner data.
/// </summary>
public sealed class HumanCatalogueRevisionTests : IDisposable
{
    private readonly List<string> folders = [];

    public void Dispose()
    {
        foreach (var folder in folders)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task PhaseOneRequiresTheBaseSkeletonAndTheDeformerButNotTheHair()
    {
        var fixture = HumanCatalogueFixture.Create(hair: true);
        folders.Add(fixture.Folder);
        var (ready, refusal) = await HumanCatalogueSpawnPreparation.PrepareAsync(HumanCatalogueFixture.Label, false, new HumanCatalogueStore(fixture.Root),
            fixture.Current(), default);
        Assert.True(ready is not null, refusal);
        try
        {
            Assert.Contains(HumanCatalogueFixture.HairSkeleton, ready!.Entry.Skeleton!.Members);
            Assert.Equal(2, ready.PhaseOneRequired.Count);
            Assert.Contains(FakeHumanActorPenumbra.Skeleton, ready.PhaseOneRequired);
            Assert.Contains(SkeletonResourcePaths.DeformerGamePath, ready.PhaseOneRequired);
            Assert.DoesNotContain(HumanCatalogueFixture.HairSkeleton, ready.PhaseOneRequired);
            // The hair redirect is still packaged, so phase 2 requires it.
            Assert.True(ready.Package.Paths.ContainsKey(HumanCatalogueFixture.HairSkeleton));
        }
        finally
        {
            ready?.Abandon();
        }
    }

    private static readonly IReadOnlyList<string> Stored =
    [
        "skeleton partials: 3",
        "skeleton 0: bones 100, names 0a, parents 0b, reference pose 0c",
        "skeleton 1: bones 40, names 1a, parents 1b, reference pose 1c",
        "skeleton 2: bones 12, names 2a, parents 2b, reference pose 2c",
    ];

    [Fact]
    public void ThePhaseOneSkeletonCheckIsTheBasePartialOnly()
    {
        // The player's current face and hair differ from the saved ones, and there is one partial fewer.
        IReadOnlyList<string> current =
        [
            "skeleton partials: 2",
            "skeleton 0: bones 100, names 0a, parents 0b, reference pose 0c",
            "skeleton 1: bones 41, names 1d, parents 1e, reference pose 1f",
        ];
        Assert.Null(HumanCatalogueSkeletonSummary.BaseMismatch(Stored, current));
        Assert.NotNull(HumanCatalogueSkeletonSummary.Mismatch(Stored, current));
        Assert.Null(HumanCatalogueSkeletonSummary.Mismatch(Stored, Stored));

        var otherBase = current.Select(line => line.Replace("names 0a", "names 0d", StringComparison.Ordinal)).ToList();
        var why = HumanCatalogueSkeletonSummary.BaseMismatch(Stored, otherBase);
        Assert.StartsWith("the actor's base skeleton differs from the entry's (", why, StringComparison.Ordinal);
        Assert.Contains("partial 0 differs in names", why, StringComparison.Ordinal);
        Assert.DoesNotContain("0d", why, StringComparison.Ordinal);
        Assert.Equal("the actor's base skeleton is not read yet", HumanCatalogueSkeletonSummary.BaseMismatch(Stored, ["skeleton partials: 0"]));
    }

    private const string Reference =
        "{\"FileVersion\":1," +
        "\"Equipment\":{\"Head\":{\"ItemId\":7,\"Crest\":true,\"Apply\":true,\"ApplyStain\":true,\"ApplyCrest\":true,\"Stain\":3,\"Stain2\":0}," +
        "\"Hands\":{\"ItemId\":8,\"Apply\":true,\"ApplyStain\":true,\"Stain\":0,\"Stain2\":0}," +
        "\"Hat\":{\"Show\":true,\"Apply\":true}}," +
        "\"Bonus\":{\"Glasses\":{\"BonusId\":0,\"Apply\":true}}," +
        "\"Customize\":{\"Race\":{\"Value\":1},\"Clan\":{\"Value\":1,\"Apply\":true},\"Hairstyle\":{\"Value\":5,\"Apply\":true}," +
        "\"Wetness\":{\"Value\":false,\"Apply\":true}}," +
        "\"Parameters\":{\"SkinDiffuse\":{\"Red\":1,\"Green\":0.5,\"Blue\":0.25,\"Apply\":true}}," +
        "\"Materials\":{\"00010203\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":1},\"00010204\":{\"Mode\":\"Legacy\",\"DiffuseR\":0}}}";

    private static string With(string from, string to)
    {
        Assert.Contains(from, Reference, StringComparison.Ordinal);
        return Reference.Replace(from, to, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIdenticalReadbackIsEqualAndCountsTheUnappliedFields()
    {
        var result = HumanGlamourerComparison.Compare(Reference, Reference)!;
        Assert.Empty(result.Differing);
        // Race's value (no Apply marker) and the disabled material.
        Assert.Equal(2, result.Unapplied);
    }

    public static TheoryData<string, string> Unapplied => new()
    {
        // The race's value is not applied (the match covers it).
        { "\"Race\":{\"Value\":1}", "\"Race\":{\"Value\":2}" },
        // A crest the slot does not apply (no ApplyCrest marker).
        { "\"Hands\":{\"ItemId\":8,\"Apply\":true", "\"Hands\":{\"ItemId\":8,\"Crest\":true,\"Apply\":true" },
        // A material the entry does not enable.
        { "\"00010204\":{\"Mode\":\"Legacy\",\"DiffuseR\":0}", "\"00010204\":{\"Mode\":\"Legacy\",\"DiffuseR\":0.75}" },
    };

    [Theory]
    [MemberData(nameof(Unapplied))]
    public void AFieldTheEntryDoesNotApplyNeedNotBeEqual(string from, string to)
    {
        var result = HumanGlamourerComparison.Compare(Reference, With(from, to))!;
        Assert.Empty(result.Differing);
    }

    public static TheoryData<string, string, string> Applied => new()
    {
        { "\"ItemId\":7", "\"ItemId\":9", "Equipment" },
        { "\"Stain\":3", "\"Stain\":4", "Equipment" },
        { "\"Crest\":true,\"Apply\":true,\"ApplyStain\":true,\"ApplyCrest\":true", "\"Apply\":true,\"ApplyStain\":true,\"ApplyCrest\":true", "Equipment" },
        { "\"Hat\":{\"Show\":true", "\"Hat\":{\"Show\":false", "Equipment" },
        { "\"Hairstyle\":{\"Value\":5", "\"Hairstyle\":{\"Value\":6", "Customize" },
        { "\"Wetness\":{\"Value\":false", "\"Wetness\":{\"Value\":true", "Customize" },
        { "\"BonusId\":0", "\"BonusId\":4", "Bonus" },
        { "\"Green\":0.5", "\"Green\":0.6", "Parameters" },
        { "\"DiffuseR\":1}", "\"DiffuseR\":0.5}", "Materials" },
        // An application marker that differs: the readback applies something else.
        { "\"Clan\":{\"Value\":1,\"Apply\":true}", "\"Clan\":{\"Value\":1}", "Customize" },
        // A material the readback enables that the entry does not.
        { "\"00010204\":{\"Mode\"", "\"00010204\":{\"Enabled\":true,\"Mode\"", "Materials" },
        { "\"FileVersion\":1", "\"FileVersion\":2", "FileVersion" },
        // An entry present on one side only.
        { "\"Glasses\":{\"BonusId\":0,\"Apply\":true}", "\"Glasses\":{\"BonusId\":0,\"Apply\":true},\"Mask\":{\"BonusId\":0,\"Apply\":true}", "Bonus" },
    };

    [Theory]
    [MemberData(nameof(Applied))]
    public void AnAppliedFieldThatDiffersNamesItsComponent(string from, string to, string component)
    {
        var result = HumanGlamourerComparison.Compare(Reference, With(from, to))!;
        Assert.Equal([component], result.Differing);
    }

    /// <summary>The reference with both weapon slots, as Glamourer exports a human's.</summary>
    private static readonly string Weapons = With("\"Equipment\":{", "\"Equipment\":{" +
        "\"MainHand\":{\"ItemId\":101,\"Apply\":true,\"ApplyStain\":true,\"Stain\":2,\"Stain2\":0}," +
        "\"OffHand\":{\"ItemId\":102,\"Crest\":true,\"Apply\":true,\"ApplyStain\":true,\"ApplyCrest\":true,\"Stain\":0,\"Stain2\":0},");

    public static TheoryData<string, string> WeaponOmissions => new()
    {
        // Glamourer leaves the receiver's main hand: another item.
        { "\"ItemId\":101", "\"ItemId\":201" },
        { "\"ItemId\":101,\"Apply\":true,\"ApplyStain\":true,\"Stain\":2", "\"ItemId\":201,\"Apply\":true,\"ApplyStain\":true,\"Stain\":5" },
        // The off hand: another item, no crest.
        { "\"ItemId\":102,\"Crest\":true", "\"ItemId\":0" },
        // Different application markers on a weapon slot.
        { "\"ItemId\":102,\"Crest\":true,\"Apply\":true,\"ApplyStain\":true,\"ApplyCrest\":true", "\"ItemId\":102" },
        // A weapon slot missing from the readback.
        { "\"OffHand\":{\"ItemId\":102,\"Crest\":true,\"Apply\":true,\"ApplyStain\":true,\"ApplyCrest\":true,\"Stain\":0,\"Stain2\":0},", "" },
    };

    [Theory]
    [MemberData(nameof(WeaponOmissions))]
    public void AnIntentionalWeaponOmissionIsToleratedUnderPolicyW1(string from, string to)
    {
        Assert.Contains(from, Weapons, StringComparison.Ordinal);
        var result = HumanGlamourerComparison.Compare(Weapons, Weapons.Replace(from, to, StringComparison.Ordinal))!;
        Assert.Empty(result.Differing);
        Assert.Empty(result.Fields);
        Assert.Equal(2, result.ExcludedWeaponSlots);
        Assert.Equal("W-1", HumanGlamourerComparison.WeaponPolicy);
        Assert.Equal(["MainHand", "OffHand"], HumanGlamourerComparison.WeaponSlots);
    }

    public static TheoryData<string, string, string, string> StrictFields => new()
    {
        // Hands is an armour slot, not a weapon: strict.
        { "\"Hands\":{\"ItemId\":8", "\"Hands\":{\"ItemId\":9", "Equipment", "Equipment.Hands.ItemId" },
        { "\"Stain\":3", "\"Stain\":4", "Equipment", "Equipment.Head.Stain" },
        { "\"Crest\":true,\"Apply\":true,\"ApplyStain\":true,\"ApplyCrest\":true,\"Stain\":3",
          "\"Apply\":true,\"ApplyStain\":true,\"ApplyCrest\":true,\"Stain\":3", "Equipment", "Equipment.Head.Crest" },
        { "\"Hat\":{\"Show\":true", "\"Hat\":{\"Show\":false", "Equipment", "Equipment.Hat.Show" },
        // The weapon visibility meta state is not a weapon slot: strict.
        { "\"Hat\":{\"Show\":true,\"Apply\":true}", "\"Hat\":{\"Show\":true,\"Apply\":true},\"Weapon\":{\"Show\":false,\"Apply\":true}", "Equipment", "Equipment.Weapon" },
        { "\"Clan\":{\"Value\":1,\"Apply\":true}", "\"Clan\":{\"Value\":1}", "Customize", "Customize.Clan.Apply" },
        { "\"Hairstyle\":{\"Value\":5", "\"Hairstyle\":{\"Value\":6", "Customize", "Customize.Hairstyle.Value" },
        { "\"BonusId\":0", "\"BonusId\":4", "Bonus", "Bonus.Glasses.BonusId" },
        { "\"DiffuseR\":1}", "\"DiffuseR\":0.5}", "Materials", "Materials.00010203" },
        { "\"FileVersion\":1", "\"FileVersion\":2", "FileVersion", "FileVersion" },
    };

    [Theory]
    [MemberData(nameof(StrictFields))]
    public void ANonWeaponMismatchStillDiffersAndNamesOnlyItsField(string from, string to, string component, string field)
    {
        // The weapons differ too, and are left out; the other field is still named, and only by name.
        Assert.Contains(from, Weapons, StringComparison.Ordinal);
        var readback = Weapons.Replace("\"ItemId\":101", "\"ItemId\":201", StringComparison.Ordinal).Replace(from, to, StringComparison.Ordinal);
        var result = HumanGlamourerComparison.Compare(Weapons, readback)!;
        Assert.Equal([component], result.Differing);
        Assert.Equal([field], result.Fields);
        Assert.Equal(0, result.MoreFields);
        Assert.Equal(field, result.FieldList());
        Assert.DoesNotContain(result.Fields, name => name.Contains("MainHand", StringComparison.Ordinal) || name.Contains("201", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFieldNamesAreBoundedAndCarryNoValueOrUnexpectedText()
    {
        // Ten differing armour slots: eight are named, the rest counted.
        var slots = Enumerable.Range(0, 10).Select(index => $"Slot{index}").ToArray();
        string Equipment(int item) => "{\"FileVersion\":1,\"Equipment\":{" +
            string.Join(",", slots.Select(slot => $"\"{slot}\":{{\"ItemId\":{item},\"Apply\":true}}")) + "}}";
        var result = HumanGlamourerComparison.Compare(Equipment(1), Equipment(2))!;
        Assert.Equal(["Equipment"], result.Differing);
        Assert.Equal(HumanGlamourerComparison.MaxFields, result.Fields.Count);
        Assert.Equal(2, result.MoreFields);
        Assert.EndsWith(", and 2 more", result.FieldList(), StringComparison.Ordinal);
        // A member name that is not a plain identifier is never echoed.
        var odd = HumanGlamourerComparison.Compare("{\"Equipment\":{\"a b\":{\"ItemId\":1,\"Apply\":true}}}",
            "{\"Equipment\":{\"a b\":{\"ItemId\":2,\"Apply\":true}}}")!;
        Assert.Equal(["Equipment.?.ItemId"], odd.Fields);
        // A component only on one side is named by itself.
        Assert.Equal(["Unknown"], HumanGlamourerComparison.Compare(Reference, With("\"FileVersion\":1,", "\"FileVersion\":1,\"Unknown\":{},"))!.Fields);
    }

    // ---------- Weapon material keys under W-1, and folder counts ----------

    [Theory]
    // Main hand and off hand, slot 0, material below 10, row below 32: Glamourer's own validity rules.
    [InlineData("02000000", true)]
    [InlineData("03000000", true)]
    [InlineData("02000900", true)]
    [InlineData("0200091F", true)]
    [InlineData("0300091F", true)]
    [InlineData("03000415", true)]
    // Just outside each rule: material 10, material 32, row 32, slot 1, type 4, types 0 and 1.
    [InlineData("02000A00", false)]
    [InlineData("02002000", false)]
    [InlineData("02000020", false)]
    [InlineData("02010000", false)]
    [InlineData("03010000", false)]
    [InlineData("04000000", false)]
    [InlineData("00000000", false)]
    [InlineData("01000000", false)]
    [InlineData("01000203", false)]
    // Not as Glamourer writes a key ({key:X8}): lower case, too short or long, not hexadecimal, signed or spaced.
    [InlineData("0200091f", false)]
    [InlineData("0200000", false)]
    [InlineData("020000000", false)]
    [InlineData("", false)]
    [InlineData("0G000000", false)]
    [InlineData("+2000000", false)]
    [InlineData(" 2000000", false)]
    [InlineData("0x020000", false)]
    public void AWeaponMaterialKeyIsExactlyAValidMainOrOffHandKey(string key, bool weapon)
    {
        Assert.Equal(weapon, HumanGlamourerComparison.IsWeaponMaterialKey(key));
    }

    /// <summary>The reference with a human material and two enabled weapon materials.</summary>
    private static readonly string WeaponMaterials = With("\"Materials\":{", "\"Materials\":{" +
        "\"01000203\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":1}," +
        "\"02000000\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":1}," +
        "\"03000105\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":1},");

    public static TheoryData<string, string, int> WeaponMaterialOmissions => new()
    {
        // Glamourer leaves the receiver's weapon: its material values differ.
        { "\"02000000\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":1}", "\"02000000\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":0.5}", 2 },
        // A weapon material missing from the readback.
        { "\"03000105\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":1},", "", 2 },
        // A weapon material disabled in the readback.
        { "\"02000000\":{\"Enabled\":true,", "\"02000000\":{", 2 },
        // A weapon material enabled only in the readback, at the boundary of the rules.
        { "\"Materials\":{", "\"Materials\":{\"0200091F\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":1},", 3 },
    };

    [Theory]
    [MemberData(nameof(WeaponMaterialOmissions))]
    public void AValidWeaponMaterialEntryIsToleratedUnderPolicyW1AndCounted(string from, string to, int excluded)
    {
        Assert.Contains(from, WeaponMaterials, StringComparison.Ordinal);
        var result = HumanGlamourerComparison.Compare(WeaponMaterials, WeaponMaterials.Replace(from, to, StringComparison.Ordinal))!;
        Assert.Empty(result.Differing);
        Assert.Empty(result.Fields);
        Assert.Equal(excluded, result.ExcludedWeaponMaterials);
        // The weapon materials are neither compared nor counted as unapplied: race and the disabled 00010204 only.
        Assert.Equal(2, result.Unapplied);
    }

    public static TheoryData<string, string, string> StrictMaterials => new()
    {
        // The human's material: strict, even while the weapon materials differ.
        { "\"01000203\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":1}", "\"01000203\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":0.5}", "Materials.01000203" },
        { "\"01000203\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":1},", "", "Materials.01000203" },
        // A readback-only enabled entry whose key is outside the weapon rules.
        { "\"Materials\":{", "\"Materials\":{\"02000A00\":{\"Enabled\":true},", "Materials.02000A00" },
        { "\"Materials\":{", "\"Materials\":{\"02000020\":{\"Enabled\":true},", "Materials.02000020" },
        { "\"Materials\":{", "\"Materials\":{\"02010000\":{\"Enabled\":true},", "Materials.02010000" },
        { "\"Materials\":{", "\"Materials\":{\"04000000\":{\"Enabled\":true},", "Materials.04000000" },
        { "\"Materials\":{", "\"Materials\":{\"0200001f\":{\"Enabled\":true},", "Materials.0200001f" },
        { "\"Materials\":{", "\"Materials\":{\"01000300\":{\"Enabled\":true},", "Materials.01000300" },
        // A malformed key is never echoed and never exempt.
        { "\"Materials\":{", "\"Materials\":{\"02 00 00 00\":{\"Enabled\":true},", "Materials.?" },
    };

    [Theory]
    [MemberData(nameof(StrictMaterials))]
    public void AHumanOrInvalidMaterialKeyStaysStrictWhileTheWeaponMaterialsDiffer(string from, string to, string field)
    {
        Assert.Contains(from, WeaponMaterials, StringComparison.Ordinal);
        var readback = WeaponMaterials.Replace("\"03000105\":{\"Enabled\":true,\"Mode\":\"Legacy\",\"DiffuseR\":1},", "", StringComparison.Ordinal)
            .Replace(from, to, StringComparison.Ordinal);
        var result = HumanGlamourerComparison.Compare(WeaponMaterials, readback)!;
        Assert.Equal(["Materials"], result.Differing);
        Assert.Equal([field], result.Fields);
        Assert.Equal(2, result.ExcludedWeaponMaterials);
    }

    [Fact]
    public void AReferenceEnabledInvalidKeyStaysStrictToo()
    {
        // The reference enables a key just outside the rules; the readback leaves it out.
        var reference = With("\"Materials\":{", "\"Materials\":{\"02000A00\":{\"Enabled\":true,\"DiffuseR\":1},");
        var result = HumanGlamourerComparison.Compare(reference, Reference)!;
        Assert.Equal(["Materials"], result.Differing);
        Assert.Equal(["Materials.02000A00"], result.Fields);
        Assert.Equal(0, result.ExcludedWeaponMaterials);
    }

    [Fact]
    public void TheFolderCountsNameOnlyAFolderClassAndACount()
    {
        Assert.Equal("none", HumanActorPenumbraStage.FolderCounts(Array.Empty<string>()));
        string[] paths =
        [
            "chara/xls/bonedeformer/human.pbd",
            "chara/weapon/w0101/obj/body/b0001/model/w0101b0001.mdl",
            "chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb",
            "Chara/Equipment/e0002/texture/v01_c0101e0002_top_n.tex",
            "chara/equipment/e0001/model/c0101e0001_top.mdl",
            "chara/accessory/a0001/model/c0101a0001_ear.mdl",
            "chara/common/texture/skin_m.tex",
            "chara/weaponx/w0101/a.tex",
            "chara/weapon",
            "vfx/common/eff/a.avfx",
        ];
        var counts = HumanActorPenumbraStage.FolderCounts(paths);
        Assert.Equal("human 1, equipment 2, accessory 1, weapon 1, common 1, other 4", counts);
        Assert.DoesNotContain("/", counts, StringComparison.Ordinal);
        Assert.DoesNotContain("w0101", counts, StringComparison.Ordinal);
        Assert.Equal(new[] { "human", "equipment", "accessory", "weapon", "common" }, HumanActorPenumbraStage.Folders.Select(folder => folder.Name).ToArray());
    }

    [Fact]
    public void AComponentOnOneSideOnlyDiffersExceptMaterialsWithNothingEnabled()
    {
        Assert.Equal(["Unknown"], HumanGlamourerComparison.Compare(Reference, With("\"FileVersion\":1,", "\"FileVersion\":1,\"Unknown\":{},"))!.Differing);
        var noMaterials = Reference[..Reference.IndexOf(",\"Materials\"", StringComparison.Ordinal)] + "}";
        Assert.Equal(["Materials"], HumanGlamourerComparison.Compare(Reference, noMaterials)!.Differing);
        var disabledOnly = With("\"00010203\":{\"Enabled\":true,", "\"00010203\":{");
        Assert.Empty(HumanGlamourerComparison.Compare(disabledOnly, noMaterials)!.Differing);
        Assert.Null(HumanGlamourerComparison.Compare("[]", Reference));
        Assert.Null(HumanGlamourerComparison.Compare(Reference, "not json"));
    }

    [Fact]
    public void AnEntryIsAppliedOnlyWithTheVerifiedFlags()
    {
        var stage = new HumanActorGlamourerStage(new FakeHumanActorGlamourer(new FakeHumanActorScene()), _ => { }, "RSC HV-5 ");
        Assert.Equal("glamourer: an entry is applied with flags 0x06 only, not 0x02", stage.UseEntry(new HumanGlamourerPayload("c3RhdGU=", 0x02, "{}")));
        Assert.Null(stage.UseEntry(new HumanGlamourerPayload("c3RhdGU=", 0x06, "{}")));
    }

    private static string? Answer(HumanCatalogueDeformerRecheck check)
    {
        string? answer = null;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            answer = check.Poll(out var pending);
            return !pending;
        }, TimeSpan.FromSeconds(10)));
        return answer;
    }

    private HumanCatalogueFixture Fixture()
    {
        var fixture = HumanCatalogueFixture.Create();
        folders.Add(fixture.Folder);
        return fixture;
    }

    private static HumanCatalogueEntry EntryOf(HumanCatalogueFixture fixture) =>
        new HumanCatalogueStore(fixture.Root).FindEntry(HumanCatalogueFixture.Label, out _)!;

    private static string DeformerFile(HumanCatalogueFixture fixture) =>
        fixture.Resources.Single(resource => resource.GamePaths.Contains(FakeHumanActorPenumbra.Deformer)).ActualPath;

    // ---------- The entry's identity, which the actor is initialized from ----------

    [Fact]
    public void ThePlayableEntryIdentityWithItsOwnSkeletonGroupPasses()
    {
        var entry = EntryOf(Fixture());
        Assert.Equal((ushort)101, entry.Skeleton!.RaceCode);
        Assert.Null(HumanCatalogueSpawnPreparation.IdentityRefusal(entry));
    }

    [Theory]
    [InlineData(9, 17, 0, 1)]
    [InlineData(1, 3, 0, 1)]
    [InlineData(1, 1, 2, 1)]
    [InlineData(1, 1, 0, 4)]
    public void AnEntryIdentityThatIsNotPlayableIsRefused(byte race, byte tribe, byte sex, byte body)
    {
        var entry = EntryOf(Fixture()) with { Race = race, Tribe = tribe, Sex = sex, BodyType = body };
        Assert.Equal($"the entry's identity (race {race} clan {tribe} gender {sex} body {body}) is not a playable race, clan, gender and adult body type",
            HumanCatalogueSpawnPreparation.IdentityRefusal(entry));
    }

    [Fact]
    public void AnEntryWhoseSkeletonGroupIsForAnotherRaceIsRefused()
    {
        // A playable Au Ra / Raen / female identity over the fixture's c0101 group: phase 1 could never see that group.
        var entry = EntryOf(Fixture()) with { Race = 6, Tribe = 11, Sex = 1, BodyType = 1 };
        Assert.Equal("the entry's skeleton group is for c0101, not its identity's c1401 (race 6 clan 11 gender 1 body 1)",
            HumanCatalogueSpawnPreparation.IdentityRefusal(entry));
    }

    [Fact]
    public void AnUnchangedDeformerPassesTheReCheck()
    {
        var fixture = Fixture();
        var check = new HumanCatalogueDeformerRecheck(EntryOf(fixture), () => fixture.Current(), default);
        Assert.Equal("the deformer re-check was not begun", check.Poll(out _));
        check.Begin();
        Assert.Null(Answer(check));
    }

    [Fact]
    public void ADeformerWhoseContentChangedBeforeTheReCheckIsRefused()
    {
        var fixture = Fixture();
        File.WriteAllBytes(DeformerFile(fixture), HumanCatalogueFixture.Pbd([101, 1801, 201]));
        var check = new HumanCatalogueDeformerRecheck(EntryOf(fixture), () => fixture.Current(), default);
        check.Begin();
        Assert.Equal("deformer differs from the current one (GAP-K4)", Answer(check));
    }

    [Fact]
    public void ADeformerThatChangesDuringTheReCheckIsRefused()
    {
        var fixture = Fixture();
        var file = DeformerFile(fixture);
        var reads = 0;
        var check = new HumanCatalogueDeformerRecheck(EntryOf(fixture), () =>
        {
            // The second read (after the comparison) sees a newer file.
            if (++reads == 2)
            {
                File.WriteAllBytes(file, HumanCatalogueFixture.Pbd([101, 1801, 201]));
                File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddMinutes(1));
            }
            return fixture.Current();
        }, default);
        check.Begin();
        Assert.Equal("the player's deformer changed after the re-check began (GAP-K4)", Answer(check));
    }

    [Fact]
    public void EachBeginStartsANewReCheckAndThePollAnswersTheLatest()
    {
        var fixture = Fixture();
        var check = new HumanCatalogueDeformerRecheck(EntryOf(fixture), () => fixture.Current(), default);
        check.Begin();
        Assert.Null(Answer(check));
        // After a redraw the check is begun again, on the deformer as it is then.
        File.WriteAllBytes(DeformerFile(fixture), HumanCatalogueFixture.Pbd([101, 1801, 201]));
        check.Begin();
        Assert.Equal("deformer differs from the current one (GAP-K4)", Answer(check));
    }

    [Fact]
    public void AResourceReadThatFailsRefusesTheReCheck()
    {
        var fixture = Fixture();
        var check = new HumanCatalogueDeformerRecheck(EntryOf(fixture), () => null, default);
        check.Begin();
        Assert.Equal("the player's resources could not be read again, so the deformer cannot be compared (GAP-K4)", Answer(check));
    }

    [Fact]
    public void TheMarkerNamesOnlyThisGameProcessAndNeverAPath()
    {
        var earlier = Environment.GetEnvironmentVariable(HumanCatalogueRetentionMarker.Variable);
        try
        {
            var game = new HumanCatalogueProcess(91_001, 638_000_000_000_000_123);
            Environment.SetEnvironmentVariable(HumanCatalogueRetentionMarker.Variable, null);
            Assert.False(HumanCatalogueRetentionMarker.IsSet(game, out _));
            Assert.True(HumanCatalogueRetentionMarker.TrySet(game, 3));
            Assert.True(HumanCatalogueRetentionMarker.IsSet(game, out var count));
            Assert.Equal(3, count);
            Assert.Equal("hv5-retained-1 91001 638000000000000123 3", Environment.GetEnvironmentVariable(HumanCatalogueRetentionMarker.Variable));
            // A later, smaller retention keeps the larger count.
            Assert.True(HumanCatalogueRetentionMarker.TrySet(game, 1));
            Assert.True(HumanCatalogueRetentionMarker.IsSet(game, out count));
            Assert.Equal(3, count);
            // Another process (an inherited environment) is not this one.
            Assert.False(HumanCatalogueRetentionMarker.IsSet(game with { Id = 91_002 }, out _));
            Assert.False(HumanCatalogueRetentionMarker.IsSet(game with { StartTicksUtc = 1 }, out _));
            // A marker that cannot be read fails closed.
            Environment.SetEnvironmentVariable(HumanCatalogueRetentionMarker.Variable, "something else");
            Assert.True(HumanCatalogueRetentionMarker.IsSet(game, out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable(HumanCatalogueRetentionMarker.Variable, earlier);
        }
    }
}
