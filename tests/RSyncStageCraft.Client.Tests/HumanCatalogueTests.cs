using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The local human catalogue's label rule, entry format, store and
/// capture. Synthetic files, paths and reads only: no game, no IPC, and no
/// real character, mod or profile.
/// </summary>
public sealed class HumanCatalogueTests : IDisposable
{
    private const string BaseSklb = "chara/human/c1801/skeleton/base/b0001/skl_c1801b0001.sklb";
    private const string BasePhyb = "chara/human/c1801/skeleton/base/b0001/phy_c1801b0001.phyb";
    private const string Deformer = SkeletonResourcePaths.DeformerGamePath;
    private const string ReportedDeformer = SkeletonResourcePaths.ReportedDeformerGamePath;
    private const string Skp = "chara/human/c1801/skeleton/base/b0001/skl_c1801b0001.skp";
    private const string Model = "chara/equipment/e0001/model/c1801e0001_top.mdl";
    private const string Effect = "vfx/common/eff/sample_a1.avfx";
    private const string Animation = "chara/human/c1801/animation/a0001/bt_common/idle_sample.pap";
    private const string Hair = "chara/human/c1801/obj/hair/h0003/model/c1801h0003_hir.mdl";
    private const string OtherHair = "chara/human/c1801/obj/hair/h0005/model/c1801h0005_hir.mdl";
    private const ushort Hyur = 101;
    private const ushort Viera = 1801;

    private static readonly AppearanceCharacterRace VieraRava = new(8, 15, 1);
    private static readonly HumanCatalogueVersions Versions = new("2026.01.01.0000.0000", "1.0.0.0", "1.0.0.0", null);
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-hv5-catalogue", Guid.NewGuid().ToString("N"));
    private readonly string mods;
    private readonly string catalogue;

    public HumanCatalogueTests()
    {
        mods = Path.Combine(root, "mods");
        catalogue = Path.Combine(root, "catalogue");
        Directory.CreateDirectory(mods);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("Rsc One", "Rsc One")]
    [InlineData("  Rsc One  ", "Rsc One")]
    [InlineData("a", "a")]
    [InlineData("Outfit-2 test", "Outfit-2 test")]
    public void AValidLabelIsTrimmedAndKept(string text, string expected)
    {
        Assert.Equal(expected, HumanCatalogueLabel.Normalize(text, out var refusal));
        Assert.Null(refusal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdefg")]
    [InlineData("Rsc_One")]
    [InlineData("Rsc One!")]
    [InlineData("Rsc Öne")]
    [InlineData("Rsc\tOne")]
    public void AnInvalidLabelIsRefused(string? text)
    {
        Assert.Null(HumanCatalogueLabel.Normalize(text, out var refusal));
        Assert.NotNull(refusal);
    }

    [Fact]
    public void ALabelInTheSyntheticNameFormIsRefusedButRscOneIsNot()
    {
        var synthetic = HumanPuppetName.Create(new HashSet<char>());
        Assert.True(HumanPuppetName.IsWellFormed(synthetic));
        Assert.Null(HumanCatalogueLabel.Normalize(synthetic, out var refusal));
        Assert.Contains("synthetic actor name", refusal, StringComparison.Ordinal);
        // Rsc One can never be a P2 name: P2 names have exactly 19 characters.
        Assert.False(HumanPuppetName.IsWellFormed("Rsc One"));
        Assert.Equal(19, HumanPuppetName.Length);
    }

    [Fact]
    public void LabelsAreComparedIgnoringCase() => Assert.True(HumanCatalogueLabel.Same("Rsc One", "rsc one"));

    [Fact]
    public async Task TheCompleteSkeletonGroupWithTheDeformerIsPlannedWithEveryOtherFileType()
    {
        var read = Read(
            Local(Write("ivcs/base.sklb", Sklb()), BaseSklb),
            Local(Write("ivcs/base.phyb", Phyb()), BasePhyb),
            Local(Write("ivcs/human.pbd", Pbd()), ReportedDeformer),
            Local(Write("top.mdl", Bytes(400)), Model),
            Local(Write("fx.avfx", Bytes(300)), Effect),
            Local(Write("idle.pap", Bytes(200)), Animation),
            Swap(Hair, OtherHair),
            Vanilla("chara/common/texture/sample_a.tex"));

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Null(refusal);
        Assert.NotNull(plan);
        Assert.Equal(new HumanCatalogueSkeleton(Viera, new[] { BasePhyb, BaseSklb, Deformer }.Order(StringComparer.Ordinal).ToList(), true),
            plan!.Skeleton, new SkeletonComparer());
        Assert.Equal(new[] { Animation, Hair, Model, BasePhyb, BaseSklb, Deformer, Effect }.Order(StringComparer.Ordinal),
            plan.Paths.Select(path => path.GamePath).Order(StringComparer.Ordinal));
        Assert.Equal(OtherHair, Assert.Single(plan.Paths, path => path.Swap is not null).Swap);
        Assert.Equal(6, plan.Counts.Redirects);
        Assert.Equal(1, plan.Counts.Swaps);
        Assert.Equal(1, plan.Counts.Vanilla);
        Assert.Equal((1, 1, 1, 3), (plan.Counts.Skeleton, plan.Counts.Physics, plan.Counts.Deformer, plan.Counts.Other));
        Assert.Equal(6, plan.Files.Count);
        // The deformer's stored content is the file's exact bytes, under the canonical game path.
        var pbd = File.ReadAllBytes(Path.Combine(mods, "ivcs", "human.pbd"));
        Assert.Equal(ContentHash.Of(pbd).Value, plan.Paths.Single(path => path.GamePath == Deformer).Blob);
    }

    [Fact]
    public async Task AFileOutsideTheModFolderIsLeftOutAndCounted()
    {
        var outsideFolder = Path.Combine(root, "elsewhere");
        Directory.CreateDirectory(outsideFolder);
        var outsideFile = Path.Combine(outsideFolder, "top.mdl");
        File.WriteAllBytes(outsideFile, Bytes(50));
        var read = Read(Local(Write("a.mdl", Bytes(60)), Model), Local(outsideFile, "chara/equipment/e0002/model/c1801e0002_top.mdl"));

        var (plan, _) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Equal(1, plan!.Counts.Redirects);
        Assert.Equal(1, plan.Counts.Outside);
        Assert.DoesNotContain(plan.Files, file => file.Source == outsideFile);
    }

    [Fact]
    public async Task AModFileWhoseTypeDoesNotMatchItsGamePathRefusesTheWholeCapture()
    {
        const string mismatched = "chara/equipment/e0003/model/c1801e0003_top.mdl";
        var read = Read(Local(Write("a.mdl", Bytes(60)), Model), Local(Write("b.tex", Bytes(60)), mismatched));

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Null(plan);
        Assert.StartsWith("a mod file's type does not match its game path", refusal, StringComparison.Ordinal);
        Assert.Contains(mismatched, refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoSpellingsOfOneGamePathRefuseTheWholeCapture()
    {
        var bytes = Bytes(60);
        var read = Read(Local(Write("a.mdl", bytes), Model), Local(Write("b.mdl", bytes), Model.ToUpperInvariant()));

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Null(plan);
        Assert.StartsWith("one game path is reported in two spellings", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SkeletonDataThatIsNotAGroupMemberRefusesTheWholeCapture()
    {
        var read = Read(Local(Write("base.sklb", Sklb()), BaseSklb), Local(Write("base.skp", Bytes(40)), Skp), Local(Write("a.mdl", Bytes(9)), Model));

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Null(plan);
        Assert.Contains(Skp, refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGroupTheExistingChecksRefuseRefusesTheCaptureRatherThanDroppingIt()
    {
        // A deformer with no entries is not a valid .pbd: the group checks refuse it, and nothing is dropped.
        var read = Read(Local(Write("base.sklb", Sklb()), BaseSklb), Local(Write("human.pbd", new byte[8]), ReportedDeformer),
            Local(Write("a.mdl", Bytes(9)), Model));

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Null(plan);
        Assert.StartsWith("the skeleton group was refused", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHumanLookCaptureWhoseRacesDisagreeIsRefusedNamingBothCodes()
    {
        // A mod-served base skeleton for c1801 while the customize data reads Viera, Rava, male (c1701).
        var read = Read(Local(Write("base.sklb", Sklb()), BaseSklb), Local(Write("a.mdl", Bytes(9)), Model)) with
        {
            Race = new AppearanceCharacterRace(8, 15, 0),
        };

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Null(plan);
        Assert.StartsWith("the skeleton group was refused: RaceMismatch, the look's identity and Penumbra's base skeleton disagree; capture again after checking the look", refusal, StringComparison.Ordinal);
        Assert.Contains("[codes compared: character c1701 (from the game object's customize data); Penumbra base skeleton c1801. " +
            "The codes show which sources disagree, not why.]", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASwappedGroupMemberRefusesTheCapture()
    {
        var read = Read(Swap(BaseSklb, "chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb"), Local(Write("a.mdl", Bytes(9)), Model));

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Null(plan);
        Assert.Contains(nameof(AppearanceSkeletonGroupReason.SwappedMember), refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoDifferentSourcesForOneGamePathRefuseTheCapture()
    {
        var read = Read(Local(Write("a/top.mdl", Bytes(10)), Model), Local(Write("b/top.mdl", Bytes(11)), Model));

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Null(plan);
        Assert.Contains("two different sources", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARedirectAndAVanillaSourceForOneGamePathRefuseTheCapture()
    {
        var read = Read(Local(Write("top.mdl", Bytes(10)), Model), Vanilla(Model));

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Null(plan);
        Assert.Contains("two different sources", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdenticalCopiesForOneGamePathAreOneFile()
    {
        var bytes = Bytes(32);
        var read = Read(Local(Write("a/top.mdl", bytes), Model), Local(Write("b/top.mdl", bytes), Model));

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(read, CancellationToken.None);

        Assert.Null(refusal);
        Assert.Single(plan!.Files);
        Assert.Single(plan.Paths);
    }

    [Fact]
    public async Task AVanillaOnlyLookIsRefused()
    {
        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(Read(Vanilla(Model), Swap(Hair, OtherHair)), CancellationToken.None);

        Assert.Null(plan);
        Assert.StartsWith("no file beneath the mod folder is redirected", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEmptyModFileRefusesTheCapture()
    {
        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(Read(Local(Write("top.mdl", []), Model)), CancellationToken.None);

        Assert.Null(plan);
        Assert.StartsWith("a mod file could not be stored", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MoreThan1024GamePathsAreRefused()
    {
        var file = Write("shared.mdl", Bytes(16));
        var gamePaths = Enumerable.Range(0, HumanCatalogueEntryCodec.MaximumGamePaths + 1)
            .Select(i => $"chara/equipment/e{i:D4}/model/c1801e{i:D4}_top.mdl").ToArray();

        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(Read(Local(file, gamePaths)), CancellationToken.None);

        Assert.Null(plan);
        Assert.Contains("at most 1024", refusal, StringComparison.Ordinal);

        var (exactly, _) = await HumanCataloguePlanner.PlanAsync(Read(Local(file, gamePaths[..^1])), CancellationToken.None);
        Assert.Equal(HumanCatalogueEntryCodec.MaximumGamePaths, exactly!.Paths.Count);
    }

    [Fact]
    public async Task AFileIsStoredOnceAndVerifiedWhenItIsAlreadyThere()
    {
        var store = new HumanCatalogueStore(catalogue);
        var bytes = Bytes(500);
        var source = Write("top.mdl", bytes);
        var blob = new AppearanceBlobRef(ContentHash.Of(bytes), bytes.Length);

        Assert.Equal(HumanCatalogueImportStatus.Stored, await store.ImportAsync(source, blob, CancellationToken.None));
        Assert.Equal(HumanCatalogueImportStatus.AlreadyStored, await store.ImportAsync(source, blob, CancellationToken.None));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(catalogue, "blobs", blob.Hash.Value + ".blob")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "blobs"), "*.tmp"));
    }

    [Fact]
    public async Task ACopyThatIsNotThePlannedContentIsRemovedAndRefused()
    {
        var store = new HumanCatalogueStore(catalogue);
        var source = Write("top.mdl", Bytes(100));
        var planned = new AppearanceBlobRef(ContentHash.Of(Bytes(100)), 100);

        Assert.Equal(HumanCatalogueImportStatus.SourceChanged, await store.ImportAsync(source, planned, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")));

        var grown = new AppearanceBlobRef(ContentHash.Of(File.ReadAllBytes(source)), 50);
        Assert.Equal(HumanCatalogueImportStatus.SourceChanged, await store.ImportAsync(source, grown, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")));
    }

    [Fact]
    public async Task ADamagedStoredFileIsKeptAndRefusedNeverReplaced()
    {
        var store = new HumanCatalogueStore(catalogue);
        var bytes = Bytes(64);
        var blob = new AppearanceBlobRef(ContentHash.Of(bytes), bytes.Length);
        var stored = Path.Combine(catalogue, "blobs", blob.Hash.Value + ".blob");
        var damaged = Bytes(64);
        File.WriteAllBytes(stored, damaged);

        Assert.Equal(HumanCatalogueImportStatus.StoredFileDamaged, await store.ImportAsync(Write("top.mdl", bytes), blob, CancellationToken.None));
        Assert.Equal(damaged, File.ReadAllBytes(stored));
    }

    [Fact]
    public async Task AFullStoreRefusesAndEvictsNothing()
    {
        var store = new HumanCatalogueStore(catalogue, limitBytes: 1000);
        var first = Bytes(600);
        var second = Bytes(600);
        var firstBlob = new AppearanceBlobRef(ContentHash.Of(first), first.Length);

        Assert.Equal(HumanCatalogueImportStatus.Stored, await store.ImportAsync(Write("a.mdl", first), firstBlob, CancellationToken.None));
        Assert.Equal(HumanCatalogueImportStatus.Full,
            await store.ImportAsync(Write("b.mdl", second), new AppearanceBlobRef(ContentHash.Of(second), second.Length), CancellationToken.None));
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(catalogue, "blobs", firstBlob.Hash.Value + ".blob")));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")));
    }

    [Fact]
    public async Task RoomCountsOnlyFilesNotYetStoredAndTheEntry()
    {
        var store = new HumanCatalogueStore(catalogue, limitBytes: 1000);
        var first = Bytes(600);
        var second = Bytes(300);
        var firstBlob = new AppearanceBlobRef(ContentHash.Of(first), first.Length);
        var secondBlob = new AppearanceBlobRef(ContentHash.Of(second), second.Length);
        Assert.Equal(HumanCatalogueImportStatus.Stored, await store.ImportAsync(Write("a.mdl", first), firstBlob, CancellationToken.None));

        Assert.Equal((true, 300L), store.Room([firstBlob, secondBlob, secondBlob], 100));
        Assert.Equal((false, 300L), store.Room([firstBlob, secondBlob], 101));
        Assert.Equal((true, 0L), store.Room([firstBlob], 400));
    }

    [Fact]
    public void LeftoverTemporaryFilesAreRemovedAtStartAndNothingElse()
    {
        Directory.CreateDirectory(Path.Combine(catalogue, "blobs"));
        Directory.CreateDirectory(Path.Combine(catalogue, "entries"));
        // A temporary name combines the blob hash and a GUID. Preserve unrelated files such as foreign.tmp.
        var leftover = Path.Combine(catalogue, "blobs", new string('b', 64) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        var foreign = Path.Combine(catalogue, "blobs", "x.tmp");
        var kept = Path.Combine(catalogue, "blobs", new string('a', 64) + ".blob");
        File.WriteAllBytes(leftover, [1]);
        File.WriteAllBytes(foreign, [1]);
        File.WriteAllBytes(kept, [1]);

        _ = new HumanCatalogueStore(catalogue);

        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public void TheDefaultLimitIsTwentyGibibytesForTheStoreAndItsReadOnlyListing()
    {
        // Saved looks have a separate limit of 21,474,836,480 bytes, independent of the download cache.
        Assert.Equal(21_474_836_480L, HumanCatalogueStore.DefaultLimitBytes);
        Assert.Equal(20L * 1024 * 1024 * 1024, HumanCatalogueStore.DefaultLimitBytes);
        Assert.Equal(HumanCatalogueStore.DefaultLimitBytes, new HumanCatalogueStore(catalogue).LimitBytes);
        Assert.Equal(HumanCatalogueStore.DefaultLimitBytes, HumanCatalogueStore.ListReadOnly(catalogue).LimitBytes);
        Assert.Empty(Directory.EnumerateFiles(catalogue, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ACaptureTakesItsIdentityFromGlamourersStateNotTheGameObject()
    {
        // The game object still reads Hyur, Midlander, male, body 1; Glamourer's state and Penumbra's base skeleton are Viera (c1801).
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead() with { Race = new AppearanceCharacterRace(1, 1, 0), BodyType = 1 };

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None);

        Assert.Null(result.Refusal);
        var entry = result.Entry!;
        Assert.Equal(((byte)8, (byte)15, (byte)1, (byte)2), (entry.Race, entry.Tribe, entry.Sex, entry.BodyType));
        Assert.Equal(Viera, entry.Skeleton!.RaceCode);
        // The stored reference decodes against the stored identity, as the spawn requires.
        var (initialization, contradiction) = HumanCustomizeInitialization.Decode(entry.GlamourerReference, entry.Race, entry.Tribe, entry.Sex, entry.BodyType);
        Assert.Null(contradiction);
        Assert.NotNull(initialization);
        Assert.Contains(result.Lines, line => line.StartsWith("customize 8/15/1, body 2 (from Glamourer's structured state)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACaptureWhoseGlamourerStateAndPenumbraDisagreeIsStillRefused()
    {
        // Glamourer's state is Viera, Rava, male (c1701); Penumbra's one base skeleton is c1801.
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead() with { GlamourerReference = CustomizeReferences.For(Look(8, 15, 0, 1)) };

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None);

        Assert.Null(result.Entry);
        Assert.StartsWith("the skeleton group was refused: RaceMismatch, ", result.Refusal, StringComparison.Ordinal);
        Assert.Contains("[codes compared: character c1701 (from Glamourer's structured state); Penumbra base skeleton c1801. ", result.Refusal,
            StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
    }

    [Theory]
    [InlineData("{\"FileVersion\":1,\"Equipment\":{}}", "the entry's Glamourer reference has no Customize")]
    [InlineData("not json", "the entry's Glamourer reference is not valid JSON")]
    public async Task ACaptureWithoutACompleteGlamourerIdentityIsRefusedBeforeAnyFileIsStored(string reference, string why)
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead() with { GlamourerReference = reference };

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None);

        Assert.Null(result.Entry);
        Assert.Equal($"Glamourer's structured state gives no complete identity ({why})", result.Refusal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")));
    }

    [Fact]
    public async Task ACaptureWritesOneImmutableEntryWithNoLocalPath()
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead();

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None);

        Assert.Null(result.Refusal);
        var entry = result.Entry!;
        Assert.Equal("Rsc One", entry.Label);
        Assert.Equal(HumanCatalogueEntry.CurrentFormat, entry.Format);
        Assert.Equal(HumanCatalogueEntry.NoProfile, entry.ProfileSource);
        Assert.Equal(Now, entry.CapturedUtc);
        Assert.True(entry.Skeleton!.Deformer);
        Assert.Equal((byte)2, entry.BodyType);
        var file = Assert.Single(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
        Assert.Equal(entry.EntryId.ToString("N") + ".json", Path.GetFileName(file));
        var text = File.ReadAllText(file);
        Assert.DoesNotContain(root, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(root.Replace("\\", "\\\\", StringComparison.Ordinal), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(read.PlayerObject, text, StringComparison.Ordinal);
        // Exactly the entry's own fields: no name, world, index, collection, key or receipt field.
        using var document = JsonDocument.Parse(text);
        Assert.Equal(EntryFields, document.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        // Read back, it is the same entry, and every file it names is stored.
        Assert.Equal(entry.EntryId, HumanCatalogueEntryCodec.TryParse(File.ReadAllBytes(file), out _)!.EntryId);
        var listing = Assert.Single(store.List().Entries);
        Assert.True(listing.Complete);
        Assert.Equal("Rsc One", listing.Label);
        Assert.Contains(result.Lines, line => line.Contains("deformer included", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALabelAlreadyUsedIsRefusedIgnoringCase()
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead();
        Assert.NotNull((await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None)).Entry);

        var again = await HumanCatalogueCapture.CaptureAsync("rsc one", store, Reads(read, read), () => Now, CancellationToken.None);

        Assert.Null(again.Entry);
        Assert.Equal("that label is already used", again.Refusal);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
    }

    [Theory]
    [InlineData("state")]
    [InlineData("reference")]
    [InlineData("manipulations")]
    [InlineData("resources")]
    [InlineData("summary")]
    [InlineData("body")]
    [InlineData("player")]
    public async Task AnyChangeBetweenTheTwoReadsRefusesTheEntry(string what)
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead();
        var changed = what switch
        {
            "state" => read with { GlamourerState = Convert.ToBase64String(Bytes(12)) },
            "reference" => read with { GlamourerReference = "{\"Equipment\":{}}" },
            "manipulations" => read with { Manipulations = "other" },
            "resources" => read with { Resources = read.Resources.Skip(1).ToList() },
            "summary" => read with { SkeletonSummary = ["skeleton partials: 2"] },
            "body" => read with { BodyType = 3 },
            _ => read with { PlayerObject = "0:2:3" },
        };

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, changed), () => Now, CancellationToken.None);

        Assert.Null(result.Entry);
        Assert.Equal("the appearance changed during the capture", result.Refusal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
        // Copied files stay as unreferenced files; nothing is deleted.
        Assert.True(store.List().OrphanFiles > 0);
    }

    [Fact]
    public async Task AReadRefusalWritesNothing()
    {
        var store = new HumanCatalogueStore(catalogue);

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store,
            _ => Task.FromResult(HumanCatalogueReadResult.Refused("Glamourer is not available")), () => Now, CancellationToken.None);

        Assert.Equal("Glamourer is not available", result.Refusal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
    }

    [Fact]
    public async Task ACaptureThatDoesNotFitIsRefused()
    {
        var store = new HumanCatalogueStore(catalogue, limitBytes: 100);
        var read = FullRead();

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None);

        Assert.Null(result.Entry);
        Assert.StartsWith("the catalogue is full", result.Refusal, StringComparison.Ordinal);
        // Checked before any copy: nothing was stored, so nothing needs removing.
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
    }

    [Theory]
    [InlineData("file 0123456789abcdef, bones 12, names 1111111111111111", "bones 12, names 1111111111111111")]
    [InlineData("bones 12, names 1111111111111111", "bones 12, names 1111111111111111")]
    [InlineData("file 0123456789ABCDEF, bones 12", "file 0123456789ABCDEF, bones 12")]
    [InlineData("no skeleton", "no skeleton")]
    public void TheSkeletonSummaryLeavesOutOnlyTheFileNameHash(string fact, string kept) =>
        Assert.Equal(kept, HumanCatalogueEntryCodec.WithoutFileHash(fact));

    [Fact]
    public void ALocalPathIsFoundAsWrittenOrEscaped()
    {
        const string local = @"C:\Mods\Sample\top.mdl";
        Assert.True(HumanCatalogueCapture.HoldsLocalText(Encoding.UTF8.GetBytes("{\"a\":\"C:\\\\Mods\\\\Sample\\\\top.mdl\"}"), [local]));
        Assert.True(HumanCatalogueCapture.HoldsLocalText(Encoding.UTF8.GetBytes("x C:/Mods/Sample/top.mdl"), [local]));
        Assert.False(HumanCatalogueCapture.HoldsLocalText(Encoding.UTF8.GetBytes("chara/equipment/e0001/model/top.mdl"), [local]));
    }

    [Fact]
    public async Task AnEntryWithAChangedFieldIsRefusedOnRead()
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead();
        var entry = (await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None)).Entry!;
        var bytes = HumanCatalogueEntryCodec.Serialize(entry);
        Assert.NotNull(HumanCatalogueEntryCodec.TryParse(bytes, out _));

        foreach (var tampered in new[]
        {
            entry with { Format = "hv5-local-2" },
            entry with { ProfileSource = "owner-approved" },
            entry with { GlamourerStateHash = new string('0', 64) },
            entry with { Manipulations = entry.Manipulations + "x" },
            entry with { Label = "Rsc_One" },
            entry with { Counts = entry.Counts with { Redirects = entry.Counts.Redirects + 1 } },
            entry with { Skeleton = entry.Skeleton! with { Deformer = false } },
            entry with { Paths = entry.Paths.Append(new HumanCataloguePath("C:/x.mdl", entry.Blobs[0].Hash, null)).ToList() },
        })
        {
            Assert.NotNull(HumanCatalogueEntryCodec.Problem(tampered));
            Assert.Throws<ArgumentException>(() => HumanCatalogueEntryCodec.Serialize(tampered));
        }
        // An unknown field is refused on read.
        var withExtra = Encoding.UTF8.GetString(bytes).Replace("\"format\":", "\"playerName\": \"x\", \"format\":", StringComparison.Ordinal);
        Assert.Null(HumanCatalogueEntryCodec.TryParse(Encoding.UTF8.GetBytes(withExtra), out var problem));
        Assert.Equal("not an entry", problem);
    }

    [Fact]
    public async Task AnEntryFileNotNamedByItsOwnIdIsNotListed()
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead();
        Assert.NotNull((await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None)).Entry);
        var file = Assert.Single(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
        File.Move(file, Path.Combine(catalogue, "entries", Guid.NewGuid().ToString("N") + ".json"));

        var list = store.List();

        Assert.Empty(list.Entries);
        Assert.Equal(1, list.UnreadableEntries);
    }

    [Fact]
    public void StoredGamePathsAreRelativeAndPrintable()
    {
        Assert.True(HumanCatalogueEntryCodec.IsStoredGamePath(Model));
        Assert.True(HumanCatalogueEntryCodec.IsStoredGamePath(ReportedDeformer));
        foreach (var bad in new[] { "", "/chara/a.mdl", "C:/a.mdl", "chara\\a.mdl", "chara//a.mdl", "chara/../a.mdl", "chara/a b.mdl", new string('a', 261) })
            Assert.False(HumanCatalogueEntryCodec.IsStoredGamePath(bad), bad);
    }

    /// <summary>The read with a comparable skeleton summary and the synthetic profile, as the flag's read gives it.</summary>
    private static HumanCatalogueRead WithProfile(HumanCatalogueRead read, string json = ProfileSample.Json) =>
        read with
        {
            SkeletonSummary = HumanCatalogueFixture.Summary, Profile = ProfileSample.Read(json),
            Versions = read.Versions with { CustomizePlus = HumanActorCustomizePlusStage.RequiredVersion },
        };

    [Fact]
    public async Task ACaptureWithTheFlagStoresTheCanonicalProfileInANewEntryBesideAnUnchangedOne()
    {
        var store = new HumanCatalogueStore(catalogue);
        var plain = FullRead();
        var first = (await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(plain, plain), () => Now, CancellationToken.None)).Entry!;
        var firstFile = Path.Combine(catalogue, "entries", first.EntryId.ToString("N") + ".json");
        var firstBytes = File.ReadAllBytes(firstFile);
        var read = WithProfile(plain);

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One CP", store, Reads(read, read), () => Now, CancellationToken.None, withProfile: true);

        Assert.Null(result.Refusal);
        var entry = result.Entry!;
        Assert.Equal(HumanCatalogueEntry.ProfileFormat, entry.Format);
        Assert.Equal(HumanCatalogueEntry.OwnerApproved, entry.ProfileSource);
        Assert.Equal(read.Profile!.Profile, entry.Profile);
        Assert.Equal(HumanCatalogueEntry.HashOf(entry.Profile!), entry.ProfileHash);
        Assert.Equal(ProfileSample.Counts, entry.ProfileCounts);
        // The same files: shared, none stored again.
        Assert.Contains(result.Lines, line => line.StartsWith($"files {entry.Counts.Files} (0 new, {entry.Counts.Files} already stored)", StringComparison.Ordinal));
        Assert.Equal("profile: owner-approved (active), id 5a17c0de, 3 bone(s) (2 base, 0 other partial, 1 absent); stored, no name " +
            "(temporary profiles, the editor and the global default profile cannot be read)", result.Lines[^1]);
        Assert.DoesNotContain(result.Lines, line => line.Contains("j_kosi", StringComparison.Ordinal));
        // The entry without a profile is byte-identical.
        Assert.Equal(firstBytes, File.ReadAllBytes(firstFile));

        // Store the base fields and three profile fields. Exclude the ID, its hash, the name, world and priority.
        var text = File.ReadAllText(Path.Combine(catalogue, "entries", entry.EntryId.ToString("N") + ".json"));
        using var document = JsonDocument.Parse(text);
        Assert.Equal(EntryFields.Concat(new[] { "profile", "profileCounts", "profileHash" }).Order(StringComparer.Ordinal),
            document.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "absent", "base", "bones", "other" },
            document.RootElement.GetProperty("profileCounts").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        using var profile = JsonDocument.Parse(document.RootElement.GetProperty("profile").GetString()!);
        Assert.Equal("Bones", Assert.Single(profile.RootElement.EnumerateObject()).Name);
        Assert.DoesNotContain(FakeProfileReads.Tag, text, StringComparison.Ordinal);
        foreach (var never in new[] { "Name\"", "Character", "World", "Priority", "Template", "UniqueId", "Guid" })
            Assert.DoesNotContain(never, text, StringComparison.OrdinalIgnoreCase);

        // Read back exactly, and listed with its bone count; the entry without a profile lists none.
        var parsed = HumanCatalogueEntryCodec.TryParse(File.ReadAllBytes(Path.Combine(catalogue, "entries", entry.EntryId.ToString("N") + ".json")), out var problem);
        Assert.True(parsed is not null, problem);
        Assert.Equal(entry.Profile, parsed!.Profile);
        Assert.Equal(entry.ProfileCounts, parsed.ProfileCounts);
        Assert.Equal(HumanCatalogueEntryCodec.Serialize(entry), HumanCatalogueEntryCodec.Serialize(parsed));
        var list = store.List();
        Assert.Equal(0, list.UnreadableEntries);
        Assert.Null(list.Entries.Single(listing => listing.Label == "Rsc One").ProfileBones);
        Assert.Equal(3, list.Entries.Single(listing => listing.Label == "Rsc One CP").ProfileBones);
    }

    [Fact]
    public async Task AnEntryWithoutAProfileIsWrittenAndReadExactlyAsBefore()
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead();
        var entry = (await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None)).Entry!;
        var bytes = File.ReadAllBytes(Assert.Single(Directory.EnumerateFiles(Path.Combine(catalogue, "entries"))));

        var parsed = HumanCatalogueEntryCodec.TryParse(bytes, out var problem);

        Assert.True(parsed is not null, problem);
        Assert.Equal(HumanCatalogueEntry.CurrentFormat, parsed!.Format);
        Assert.Null(parsed.Profile);
        Assert.Null(parsed.ProfileHash);
        Assert.Null(parsed.ProfileCounts);
        Assert.Equal(bytes, HumanCatalogueEntryCodec.Serialize(parsed));
        Assert.Equal(bytes, HumanCatalogueEntryCodec.Serialize(entry));
        Assert.DoesNotContain("\"profile\"", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.Null(Assert.Single(store.List().Entries).ProfileBones);
    }

    [Fact]
    public async Task TheFlagWithoutAProfileReadAndAProfileReadWithoutTheFlagAreBothRefusedBeforeAnyCopy()
    {
        var store = new HumanCatalogueStore(catalogue);
        var plain = FullRead();
        var read = WithProfile(plain);

        var missing = await HumanCatalogueCapture.CaptureAsync("Rsc One CP", store, Reads(plain, plain), () => Now, CancellationToken.None, withProfile: true);
        var unasked = await HumanCatalogueCapture.CaptureAsync("Rsc One CP", store, Reads(read, read), () => Now, CancellationToken.None);

        Assert.Equal("the Customize+ profile was not read", missing.Refusal);
        Assert.Equal("a Customize+ profile was read without the flag", unasked.Refusal);
        Assert.False(Directory.Exists(Path.Combine(catalogue, "blobs")) && Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")).Any());
        Assert.False(Directory.Exists(Path.Combine(catalogue, "entries")) && Directory.EnumerateFiles(Path.Combine(catalogue, "entries")).Any());
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("lost")]
    public async Task AProfileThatChangesOrIsLostBetweenTheTwoReadsRefusesTheEntry(string how)
    {
        var store = new HumanCatalogueStore(catalogue);
        var plain = FullRead();
        var read = WithProfile(plain);
        var again = how == "changed"
            ? WithProfile(plain, ProfileSample.Json.Replace("1.05", "1.06", StringComparison.Ordinal))
            : read with { Profile = null };

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One CP", store, Reads(read, again), () => Now, CancellationToken.None, withProfile: true);

        Assert.Null(result.Entry);
        Assert.Equal(how == "changed" ? "the appearance changed during the capture" : "the Customize+ profile was not read", result.Refusal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
    }

    [Fact]
    public async Task AProfileNeedsAComparableSkeletonSummaryAndAConsistentRead()
    {
        var store = new HumanCatalogueStore(catalogue);
        var plain = FullRead();
        var uncomparable = WithProfile(plain) with { SkeletonSummary = plain.SkeletonSummary };
        var good = WithProfile(plain);
        var inconsistent = good with { Profile = good.Profile! with { ProfileHash = new string('0', 64) } };
        var unversioned = good with { Versions = good.Versions with { CustomizePlus = null } };

        Assert.Equal("the Customize+ profile needs a skeleton summary the spawn can compare",
            (await HumanCatalogueCapture.CaptureAsync("Rsc One CP", store, Reads(uncomparable), () => Now, CancellationToken.None, withProfile: true)).Refusal);
        Assert.Equal("the Customize+ profile read is not consistent",
            (await HumanCatalogueCapture.CaptureAsync("Rsc One CP", store, Reads(inconsistent), () => Now, CancellationToken.None, withProfile: true)).Refusal);
        Assert.Equal("the Customize+ profile needs Customize+ 2.2.1.3 recorded",
            (await HumanCatalogueCapture.CaptureAsync("Rsc One CP", store, Reads(unversioned), () => Now, CancellationToken.None, withProfile: true)).Refusal);
    }

    [Fact]
    public async Task AProfileEntryWithAChangedFieldIsRefusedOnRead()
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = WithProfile(FullRead());
        var entry = (await HumanCatalogueCapture.CaptureAsync("Rsc One CP", store, Reads(read, read), () => Now, CancellationToken.None, withProfile: true)).Entry!;
        Assert.Null(HumanCatalogueEntryCodec.Problem(entry));

        foreach (var (tampered, why) in new[]
        {
            (entry with { Format = "hv5-local-3" }, "unknown format"),
            (entry with { Versions = entry.Versions with { CustomizePlus = null } }, "a profile needs Customize+ 2.2.1.3 recorded"),
            (entry with { Format = HumanCatalogueEntry.CurrentFormat }, "unknown profile source"),
            (entry with { Format = HumanCatalogueEntry.CurrentFormat, ProfileSource = HumanCatalogueEntry.NoProfile }, "a profile in an entry without one"),
            (entry with { ProfileSource = HumanCatalogueEntry.NoProfile }, "unknown profile source"),
            (entry with { Profile = ProfileSample.Json, ProfileHash = HumanCatalogueEntry.HashOf(ProfileSample.Json) }, "invalid profile"),
            (entry with { Profile = null }, "invalid profile"),
            (entry with { ProfileHash = new string('0', 64) }, "invalid profile"),
            (entry with { ProfileCounts = null }, "invalid profile counts"),
            (entry with { ProfileCounts = entry.ProfileCounts! with { Bones = 4 } }, "invalid profile counts"),
            (entry with { ProfileCounts = entry.ProfileCounts! with { Base = 3 } }, "invalid profile counts"),
            (entry with { ProfileCounts = new HumanCatalogueProfileCounts(3, 0, 0, 3) }, "invalid profile counts"),
            (entry with { SkeletonSummary = ["skeleton partials: 1", "skeleton 0: file 0000000000000000, bones 100"] },
                "a profile needs a comparable skeleton summary"),
        })
        {
            Assert.Equal(why, HumanCatalogueEntryCodec.Problem(tampered));
            Assert.Throws<ArgumentException>(() => HumanCatalogueEntryCodec.Serialize(tampered));
        }
    }

    [Fact]
    public async Task AListedFileOfExactlyTheP256LimitIsValidAndOneByteMoreIsAnInvalidFileList()
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead();
        var entry = (await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None)).Entry!;
        Assert.Null(HumanCatalogueEntryCodec.Problem(entry));

        // The first listed file declared at a size, with the byte count kept consistent.
        HumanCatalogueEntry Sized(long size)
        {
            var first = entry.Blobs[0];
            var blobs = entry.Blobs.Select((blob, index) => index == 0 ? blob with { Size = size } : blob).ToArray();
            return entry with { Blobs = blobs, Counts = entry.Counts with { Bytes = entry.Counts.Bytes - first.Size + size } };
        }

        Assert.Null(HumanCatalogueEntryCodec.Problem(Sized(AppearanceLimits.MaximumBlobBytes)));
        Assert.Equal("invalid file list", HumanCatalogueEntryCodec.Problem(Sized(AppearanceLimits.MaximumBlobBytes + 1)));
    }

    [Fact]
    public async Task ASavedLookFileOfExactlyTheP256LimitIsCapturedAndOneByteMoreIsRefusedWhileItIsHashed()
    {
        // This capture reads no length first: only the count of bytes hashed
        // can pass the limit. The files are sized, never written (they read as zeros).
        var (refusedPlan, refusal) = await HumanCataloguePlanner.PlanAsync(
            Read(Local(SizedFile("over.mdl", AppearanceLimits.MaximumBlobBytes + 1), Model)), CancellationToken.None);
        Assert.Null(refusedPlan);
        Assert.Equal($"a mod file could not be stored ({Model}: {AppearanceCaptureExclusion.TooLarge})", refusal);

        // FullRead with its model at exactly the limit.
        var exact = Read(
            Local(Write("ivcs/base.sklb", Sklb()), BaseSklb),
            Local(Write("ivcs/human.pbd", Pbd()), ReportedDeformer),
            Local(SizedFile("exact.mdl", AppearanceLimits.MaximumBlobBytes), Model),
            Local(Write("fx.avfx", Bytes(300)), Effect),
            Swap(Hair, OtherHair),
            Vanilla("chara/common/texture/sample_a.tex"));
        var store = new HumanCatalogueStore(catalogue);
        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(exact, exact), () => Now, CancellationToken.None);
        Assert.Null(result.Refusal);
        var entry = result.Entry!;
        Assert.Contains(entry.Blobs, blob => blob.Size == AppearanceLimits.MaximumBlobBytes);
        Assert.Null(HumanCatalogueEntryCodec.Problem(entry));
        Assert.True(Assert.Single(store.List().Entries).Complete);
    }

    [Theory]
    [InlineData("capture Rsc One", true, "Rsc One", false)]
    [InlineData("capture Rsc One CP with-customize+", true, "Rsc One CP", true)]
    [InlineData("capture Rsc One with-customize", true, "Rsc One with-customize", false)]
    [InlineData("capture with-customize+", true, "with-customize+", false)]
    [InlineData("capture  with-customize+", false, "", true)]
    [InlineData("capture ", false, "", false)]
    [InlineData("capture", false, "", false)]
    [InlineData("list", false, "", false)]
    [InlineData("spawn Rsc One", false, "", false)]
    public void TheCaptureStepTakesTheFlagOnlyAsItsLastWord(string step, bool parsed, string label, bool withProfile)
    {
        Assert.Equal(parsed, HumanCatalogueCaptureCommand.TryParse(step, out var foundLabel, out HumanCatalogueProfileMode foundMode));
        Assert.Equal(label, foundLabel);
        Assert.Equal(withProfile, foundMode == HumanCatalogueProfileMode.Required);
    }

    [Fact]
    public void TheFlagCannotBePartOfALabel() => Assert.Null(HumanCatalogueLabel.Normalize("with-customize+", out _));

    [Theory]
    [InlineData("capture Rsc One CP current-customize+", true, "Rsc One CP", HumanCatalogueProfileMode.Current)]
    [InlineData("capture Rsc One CP with-customize+", true, "Rsc One CP", HumanCatalogueProfileMode.Required)]
    [InlineData("capture Rsc One", true, "Rsc One", HumanCatalogueProfileMode.None)]
    [InlineData("capture Rsc One current-customize", true, "Rsc One current-customize", HumanCatalogueProfileMode.None)]
    [InlineData("capture  current-customize+", false, "", HumanCatalogueProfileMode.Current)]
    public void TheSaveButtonsStepTakesTheCurrentFlagOnlyAsItsLastWord(string step, bool parsed, string label, HumanCatalogueProfileMode mode)
    {
        Assert.Equal(parsed, HumanCatalogueCaptureCommand.TryParse(step, out var foundLabel, out HumanCatalogueProfileMode foundMode));
        Assert.Equal(label, foundLabel);
        Assert.Equal(mode, foundMode);
        Assert.Null(HumanCatalogueLabel.Normalize("current-customize+", out _));
    }

    [Fact]
    public async Task ACurrentCaptureStoresTheActiveProfileExactlyAsTheRequiredOne()
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = WithProfile(FullRead());

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One CP", store, Reads(read, read), () => Now, CancellationToken.None, currentProfile: true);

        Assert.Null(result.Refusal);
        var entry = result.Entry!;
        Assert.Equal(HumanCatalogueEntry.ProfileFormat, entry.Format);
        Assert.Equal(HumanCatalogueEntry.OwnerApproved, entry.ProfileSource);
        Assert.Equal(read.Profile!.Profile, entry.Profile);
        Assert.Equal(ProfileSample.Counts, entry.ProfileCounts);
        Assert.StartsWith("profile: owner-approved (active), id 5a17c0de, 3 bone(s)", result.Lines[^1], StringComparison.Ordinal);
        Assert.Equal(0, store.Uses);
    }

    [Theory]
    [InlineData(HumanCatalogueProfileReader.NotLoaded)]
    [InlineData(HumanCatalogueProfileReader.NoActiveProfile)]
    public async Task ACurrentCaptureWithAConfirmedAbsenceInBothReadsSavesWithoutAProfileAndSaysSo(string absent)
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead() with { ProfileAbsent = absent };

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None, currentProfile: true);

        Assert.Null(result.Refusal);
        var entry = result.Entry!;
        Assert.Equal(HumanCatalogueEntry.CurrentFormat, entry.Format);
        Assert.Equal(HumanCatalogueEntry.NoProfile, entry.ProfileSource);
        Assert.Null(entry.Profile);
        Assert.Equal($"profile: none stored ({absent}, in both reads); temporary profiles, the editor and the global default profile cannot be read",
            result.Lines[^1]);
        var bytes = File.ReadAllBytes(Assert.Single(Directory.EnumerateFiles(Path.Combine(catalogue, "entries"))));
        Assert.DoesNotContain("\"profile\"", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        Assert.DoesNotContain(absent, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACurrentCaptureWhoseProfileReadFailedIsRefusedAndNeverSavedWithoutAProfile()
    {
        var store = new HumanCatalogueStore(catalogue);
        const string failed = "Customize+ profile: a read failed (InvalidOperationException)";
        var refused = await HumanCatalogueCapture.CaptureAsync("Rsc One", store,
            _ => Task.FromResult(HumanCatalogueReadResult.Refused(failed)), () => Now, CancellationToken.None, currentProfile: true);
        var plain = FullRead();
        var neither = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(plain, plain), () => Now, CancellationToken.None, currentProfile: true);
        var both = WithProfile(plain) with { ProfileAbsent = HumanCatalogueProfileReader.NoActiveProfile };
        var inconsistent = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(both, both), () => Now, CancellationToken.None, currentProfile: true);

        Assert.Equal(failed, refused.Refusal);
        Assert.Equal("the Customize+ profile was not read", neither.Refusal);
        Assert.Equal("the Customize+ profile read is not consistent", inconsistent.Refusal);
        Assert.All(new[] { refused, neither, inconsistent }, result => Assert.Null(result.Entry));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
        Assert.Equal(0, store.Uses);
    }

    [Theory]
    [InlineData("present then absent", "your Customize+ profile changed during the capture")]
    [InlineData("absent then present", "your Customize+ profile changed during the capture")]
    [InlineData("absence reason changed", "the appearance changed during the capture")]
    [InlineData("profile changed", "the appearance changed during the capture")]
    public async Task ACurrentCaptureNeedsTheSameProfileOrTheSameAbsenceInBothReads(string how, string why)
    {
        var store = new HumanCatalogueStore(catalogue);
        var plain = FullRead();
        var present = WithProfile(plain);
        var absent = present with { Profile = null, ProfileAbsent = HumanCatalogueProfileReader.NoActiveProfile };
        var (first, second) = how switch
        {
            "present then absent" => (present, absent),
            "absent then present" => (absent, present),
            "absence reason changed" => (absent, absent with { ProfileAbsent = HumanCatalogueProfileReader.NotLoaded }),
            _ => (present, WithProfile(plain, ProfileSample.Json.Replace("1.05", "1.06", StringComparison.Ordinal))),
        };

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One CP", store, Reads(first, second), () => Now, CancellationToken.None, currentProfile: true);

        Assert.Null(result.Entry);
        Assert.Equal(why, result.Refusal);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "entries")));
    }

    [Fact]
    public async Task AnAbsenceIsAcceptedOnlyInTheCurrentMode()
    {
        var store = new HumanCatalogueStore(catalogue);
        var read = FullRead() with { ProfileAbsent = HumanCatalogueProfileReader.NoActiveProfile };

        var required = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None, withProfile: true);
        var none = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read, read), () => Now, CancellationToken.None);

        Assert.Equal("the Customize+ profile was not read", required.Refusal);
        Assert.Equal("a Customize+ profile was read without the flag", none.Refusal);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(read), () => Now, CancellationToken.None, withProfile: true, currentProfile: true));
    }

    [Fact]
    public async Task LibraryDoesNotSilentlySavePartialRedirects()
    {
        Directory.CreateDirectory(catalogue);
        var outside = Path.Combine(root,"outside.mdl");
        File.WriteAllBytes(outside,Bytes(100));
        var read = Read(Local(Write("top.mdl",Bytes(400)),Model),
            Local(outside,"chara/equipment/e0002/model/c1801e0002_top.mdl"))
            with { ProfileAbsent=HumanCatalogueProfileReader.NoActiveProfile };
        var library = new AppearanceLibrary(catalogue);
        await Assert.ThrowsAsync<InvalidDataException>(()=>library.SaveAsync("A","","",Reads(read,read),default));
        Assert.Empty(library.Looks);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue,"library-v2","blobs")));
    }

    [Fact]
    public async Task StockCaptureRequiresAnObservedModelAndNoRedirects()
    {
        var read=Read(Vanilla(Model)) with
            { ProfileAbsent=HumanCatalogueProfileReader.NoActiveProfile,CapturedJob=19 };
        var library=new AppearanceLibrary(catalogue);
        await using var snapshot=await library.CaptureForActorAsync(Reads(read,read),default);
        Assert.Empty(snapshot.Entry.Blobs);
        Assert.Empty(snapshot.Entry.Paths);
        Assert.NotEmpty(HumanCatalogueEntryCodec.Serialize(snapshot.Entry));
        var (plan,_)=await HumanCataloguePlanner.PlanAsync(Read(Vanilla("chara/test.tex")),default);
        Assert.Null(plan);
    }

    [Fact]
    public async Task DirectActorCaptureIsVerifiedWithoutCreatingALibraryRow()
    {
        var read=Read(Local(Write("top.mdl",Bytes(400)),Model)) with
            { ProfileAbsent=HumanCatalogueProfileReader.NoActiveProfile,CapturedJob=19 };
        var library=new AppearanceLibrary(catalogue);
        await using var snapshot=await library.CaptureForActorAsync(Reads(read,read),default);
        Assert.Empty(library.Looks);
        Assert.Empty(new AppearanceLibrary(catalogue).Looks);
        Assert.NotEmpty(snapshot.Entry.Blobs);
        var original=snapshot.Entry;
        var digest=ContentHash.Of(HumanCatalogueEntryCodec.Serialize(original));
        var replacement=Bytes(456);
        var blob=new AppearanceBlobRef(ContentHash.Of(replacement),replacement.Length);
        var converted=AppearanceLibrary.ForTransfer(original,new HumanCataloguePlan(
            original.Paths.Select(path=>path with {Blob=blob.Hash.Value}).ToArray(),
            [(blob,"private-temporary-file")],original.Skeleton,original.Counts with {Bytes=replacement.Length}));
        Assert.Equal(blob.Hash.Value,Assert.Single(converted.Blobs).Hash);
        Assert.NotEqual(Assert.Single(original.Blobs).Hash,blob.Hash.Value);
        Assert.Equal(digest,ContentHash.Of(HumanCatalogueEntryCodec.Serialize(original)));
        var package=HumanSharedPackageBuilder.Build(snapshot.Entry,new("alice"),false,Versions,out var error);
        Assert.True(package!=null,error);
        Assert.Equal(original.EntryId,snapshot.Store.FindEntry(original.Label,out _)?.EntryId);
        var saved=await library.SaveAsync("shared asset","", "",Reads(read,read),default);
        await snapshot.DisposeAsync();
        Assert.Null(snapshot.Store.FindEntry(original.Label,out _));
        await using var held=await library.AcquireAsync(saved,default);
        Assert.Equal(original.Blobs.Single().Hash,held.Entry.Blobs.Single().Hash);
    }

    [Fact]
    public async Task LibraryReopensIndependentlyOfModChangesAndProtectsUsedRevisions()
    {
        var legacy = new HumanCatalogueStore(catalogue);
        var read = Read(Local(Write("top.mdl",Bytes(400)),Model)) with { ProfileAbsent=HumanCatalogueProfileReader.NoActiveProfile,CapturedJob=19 };
        var library = new AppearanceLibrary(catalogue);
        var saved = await library.SaveAsync("Merchant","RP/Shop","private note",Reads(read,read),default);
        Assert.Equal(19u,saved.Job);
        Assert.Empty(legacy.List().Entries);
        File.WriteAllBytes(Path.Combine(mods,"top.mdl"),[1,2,3]);
        var reopened = new AppearanceLibrary(catalogue);
        Assert.Equal(saved,Assert.Single(reopened.Looks));
        using(var held = await reopened.AcquireAsync(saved,default))
        {
            var package = HumanSharedPackageBuilder.Build(held.Entry,new("alice"),false,Versions,out var error);
            Assert.True(package != null,error);
            Assert.DoesNotContain("private note",Encoding.UTF8.GetString(HumanCatalogueEntryCodec.Serialize(held.Entry)));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>reopened.RemoveConfirmedAsync(saved,default));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>reopened.SaveAsync("Merchant","RP/Shop","",Reads(read,read),default,saved));
        }
        await reopened.EditAsync(saved,"Merchant","RP","",true,default,duplicate:true);
        await reopened.RemoveConfirmedAsync(saved,default);
        var finalCopy=Assert.Single(reopened.Looks);
        using (var other = await reopened.AcquireAsync(finalCopy,default))
            Assert.Equal(saved.Revision.ToString("N"),other.Entry.Label);
        await reopened.RemoveConfirmedAsync(finalCopy,default);
        var disk=new HumanCatalogueStore(Path.Combine(catalogue,"library-v2"),HumanCatalogueStore.DefaultLimitBytes,removeLeftovers:false);
        Assert.Null(disk.FindEntry(saved.Revision.ToString("N"),out _));
    }

    [Fact]
    public async Task FolderMovesCommitTogetherWithoutChangingRevisions()
    {
        Directory.CreateDirectory(catalogue);
        var read=FullRead() with { ProfileAbsent=HumanCatalogueProfileReader.NoActiveProfile,CapturedJob=19 };
        var library=new AppearanceLibrary(catalogue);
        var a=await library.SaveAsync("A","Town/Shops","note",Reads(read,read),default);
        var b=await library.EditAsync(a,"B","Town/Shops/Hats","",true,default,true);
        var c=await library.EditAsync(a,"C","Township","",true,default,true);
        var moved=await library.ChangeFolderAsync(b,library.Looks.ToArray(),"town","City",default);
        Assert.Equal(b with { Folder="City/Shops/Hats" },moved);
        var saved=new AppearanceLibrary(catalogue).Looks;
        Assert.Contains(a with { Folder="City/Shops" },saved);
        Assert.Contains(moved,saved);
        Assert.Contains(c,saved);
        await library.ChangeFolderAsync(moved,library.Looks.ToArray(),"City",null,default);
        Assert.Equal(2,new AppearanceLibrary(catalogue).Looks.Count(x=>x.Folder==""));
    }

    [Fact]
    public async Task InvalidOrStaleFolderMoveLeavesDiskAlone()
    {
        Directory.CreateDirectory(catalogue);
        var read=FullRead() with { ProfileAbsent=HumanCatalogueProfileReader.NoActiveProfile,CapturedJob=19 };
        var library=new AppearanceLibrary(catalogue);
        var a=await library.SaveAsync("A","Town/Shop","",Reads(read,read),default);
        var stale=library.Looks.ToArray();
        await library.EditAsync(a,"B","City","",false,default,true);
        var before=library.Looks.ToArray();
        foreach(var target in new[]{"Town/Sub","city",""})
            await Assert.ThrowsAsync<InvalidOperationException>(()=>library.ChangeFolderAsync(a,before,"Town",target,default));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>library.ChangeFolderAsync(a,stale,"Town","X",default));
        await Assert.ThrowsAsync<InvalidDataException>(()=>library.ChangeFolderAsync(a,before,"Town","1/2/3/4/5/6/7/8",default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>library.ChangeFolderAsync(a,before,"Town","X",new CancellationToken(true)));
        Assert.Equal(before,new AppearanceLibrary(catalogue).Looks.ToArray());
    }

    [Fact]
    public async Task CopyNamesAreIndependentAndBounded()
    {
        Directory.CreateDirectory(catalogue);
        var read=FullRead() with { ProfileAbsent=HumanCatalogueProfileReader.NoActiveProfile,CapturedJob=19 };
        var library=new AppearanceLibrary(catalogue);
        var a=await library.SaveAsync("Demo A","Testing","",Reads(read,read),default);
        Assert.True(AppearanceLibrary.NameTaken(library.Looks," demo a ","testing"));
        Assert.False(AppearanceLibrary.NameTaken(library.Looks,"Demo A","Other"));
        Assert.False(AppearanceLibrary.NameTaken(library.Looks,"Demo A","Testing",a.Id));
        var b=await library.EditAsync(a,AppearanceLibrary.CopyName(library.Looks,a.Name,a.Folder),a.Folder,"",false,default,true);
        Assert.Equal("Demo A (Copy)",b.Name);
        Assert.NotEqual(a.Id,b.Id);
        Assert.Equal(a.Digest,b.Digest);
        Assert.Equal("Demo A (Copy 2)",AppearanceLibrary.CopyName(library.Looks,a.Name,"testing"));
        Assert.Equal(new string('x',56)+" (Copy)",AppearanceLibrary.CopyName([],new string('x',56)+char.ConvertFromUtf32(0x1F310)+"abc",""));
        Assert.Contains(a,new AppearanceLibrary(catalogue).Looks);
        var stale=library.Looks.ToArray();
        var root=await library.EditAsync(a,a.Name,"","",true,default,true);
        var nested=await library.EditAsync(a,a.Name,a.Folder+"/Sub","",true,default,true);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>library.RemoveFolderAsync(a,stale,default));
        await library.RemoveFolderAsync(a,library.Looks.ToArray(),default);
        var restored=new AppearanceLibrary(catalogue).Looks;
        Assert.Contains(root,restored);
        Assert.All(restored,x=>Assert.Equal("",x.Folder));
        Assert.Equal("Demo A (2)",restored.Single(x=>x.Id==a.Id).Name);
        Assert.Equal(nested with {Folder="",Name="Demo A (3)"},restored.Single(x=>x.Id==nested.Id));
    }

    [Fact]
    public async Task LibraryRejectsStaleSelectionsFailedCapturesAndFolderConflicts()
    {
        Directory.CreateDirectory(catalogue);
        var read = FullRead() with { ProfileAbsent=HumanCatalogueProfileReader.NoActiveProfile,CapturedJob=19 };
        var library = new AppearanceLibrary(catalogue);
        var saved = await library.SaveAsync("Merchant","RP","",Reads(read,read),default);
        await Assert.ThrowsAsync<InvalidDataException>(()=>library.SaveAsync("merchant","rp","",Reads(read,read),default));
        await Assert.ThrowsAsync<InvalidDataException>(()=>library.SaveAsync("Merchant","../RP","",Reads(read,read),default));
        await Assert.ThrowsAsync<InvalidDataException>(()=>library.SaveAsync("Merchant","RP","",Reads(read,read with { CapturedJob=21 }),default,saved));
        Assert.Equal(saved,Assert.Single(new AppearanceLibrary(catalogue).Looks));
        var next = await library.SaveAsync("Merchant","RP","",Reads(read,read),default,saved);
        Assert.Equal(saved.Id,next.Id);
        Assert.NotEqual(saved.Revision,next.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>library.AcquireAsync(saved,default));
        Assert.Equal(next,Assert.Single(new AppearanceLibrary(catalogue).Looks));
        using var retained = await library.AcquireAsync(next,default);
        Assert.Null(HumanSharedPackageBuilder.Build(retained.Entry,new("alice"),false,Versions,out var reason));
        Assert.Contains("swap",reason);
    }

    private async Task<(HumanCatalogueStore Store, HumanCatalogueEntry One, HumanCatalogueEntry Two)> TwoLooksSharingFiles()
    {
        var store = new HumanCatalogueStore(catalogue);
        // FullRead writes the skeleton and deformer with fixed bytes and the model and effect with random ones:
        // the two looks share two stored files and each has two of its own.
        var one = FullRead();
        var first = (await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reads(one, one), () => Now, CancellationToken.None)).Entry!;
        var two = FullRead();
        var second = (await HumanCatalogueCapture.CaptureAsync("Rsc Two", store, Reads(two, two), () => Now, CancellationToken.None)).Entry!;
        Assert.Equal(2, first.Blobs.Select(blob => blob.Hash).Intersect(second.Blobs.Select(blob => blob.Hash)).Count());
        Assert.Equal(4, first.Blobs.Count);
        return (store, first, second);
    }

    private string EntryFile(HumanCatalogueEntry entry) => Path.Combine(catalogue, "entries", entry.EntryId.ToString("N") + ".json");

    private string BlobFile(string hash) => Path.Combine(catalogue, "blobs", hash + ".blob");

    [Fact]
    public async Task ARenameRewritesOnlyTheLabelAndLeavesEveryOtherEntryAndFileUnchanged()
    {
        var (store, one, two) = await TwoLooksSharingFiles();
        var twoBytes = File.ReadAllBytes(EntryFile(two));
        var blobs = Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")).Order(StringComparer.Ordinal).ToArray();

        var (renamed, refusal) = await store.RenameAsync("rsc one", "  Rsc Prime ", CancellationToken.None);

        Assert.True(renamed, refusal);
        Assert.Equal(HumanCatalogueEntryCodec.Serialize(one with { Label = "Rsc Prime" }), File.ReadAllBytes(EntryFile(one)));
        Assert.Equal(twoBytes, File.ReadAllBytes(EntryFile(two)));
        Assert.Equal(blobs, Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(2, Directory.EnumerateFiles(Path.Combine(catalogue, "entries")).Count());
        Assert.Equal(one.EntryId, store.FindEntry("Rsc Prime", out _)!.EntryId);
        Assert.Null(store.FindEntry("Rsc One", out _));
        Assert.Equal(0, store.List().UnreadableEntries);
    }

    [Theory]
    [InlineData("rsc two", "that name is already used")]
    [InlineData("Rsc One", "the new name is the current name")]
    [InlineData("", "a label is required")]
    [InlineData("Rsc+One", "a label has only ASCII letters, digits, spaces and hyphens")]
    public async Task ARenameToAnInvalidOrUsedNameIsRefusedWithNothingWritten(string name, string why)
    {
        var (store, one, _) = await TwoLooksSharingFiles();
        var bytes = File.ReadAllBytes(EntryFile(one));

        var (renamed, refusal) = await store.RenameAsync("Rsc One", name, CancellationToken.None);

        Assert.False(renamed);
        Assert.Equal(why, refusal);
        Assert.Equal(bytes, File.ReadAllBytes(EntryFile(one)));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(catalogue, "entries"), "*.tmp"));
    }

    [Fact]
    public async Task ARenameMayChangeOnlyTheCaseAndAnUnknownLookIsRefused()
    {
        var (store, one, _) = await TwoLooksSharingFiles();

        Assert.True((await store.RenameAsync("Rsc One", "RSC ONE", CancellationToken.None)).Renamed);
        Assert.Equal("RSC ONE", store.FindEntry("rsc one", out _)!.Label);
        Assert.Equal((false, "no saved look has that name"), await store.RenameAsync("Rsc Three", "Rsc Four", CancellationToken.None));
        Assert.Equal(one.EntryId, store.FindEntry("RSC ONE", out _)!.EntryId);
    }

    [Fact]
    public async Task ACleanDeleteIsRoutineAndItsLineIsUnchanged()
    {
        var (store, one, _) = await TwoLooksSharingFiles();

        var result = await store.DeleteAsync(one.ShortId, "rsc one", CancellationToken.None);

        Assert.Equal(new HumanCatalogueDeleteResult(true, null, 2, 2, 0), result);
        Assert.Equal((HumanCatalogueManageCommand.Deleted("Rsc One", one.ShortId, result), HumanCatalogueManageLog.Routine),
            HumanCatalogueManageCommand.DeleteOutcome(" Rsc One ", one.ShortId, result));
    }

    [WindowsFact]
    public async Task ADeleteThatCouldNotRemoveOneOfItsStoredFilesIsAProblem()
    {
        var (store, one, two) = await TwoLooksSharingFiles();
        var own = one.Blobs.Select(blob => blob.Hash).First(hash => two.Blobs.All(other => other.Hash != hash));
        HumanCatalogueDeleteResult result;

        // Held open without delete sharing, so Windows refuses to delete it; the look itself is still deleted.
        using (new FileStream(BlobFile(own), FileMode.Open, FileAccess.Read, FileShare.Read))
            result = await store.DeleteAsync(one.ShortId, "Rsc One", CancellationToken.None);

        Assert.Equal(new HumanCatalogueDeleteResult(true, null, 1, 2, 1), result);
        Assert.False(File.Exists(EntryFile(one)));
        Assert.True(File.Exists(BlobFile(own)));
        Assert.Equal((HumanCatalogueManageCommand.Deleted("Rsc One", one.ShortId, result), HumanCatalogueManageLog.Problem),
            HumanCatalogueManageCommand.DeleteOutcome("Rsc One", one.ShortId, result));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ADeleteThatLeftFilesItCouldNotRemoveIsAProblemOnAnySystem(int notRemoved)
    {
        var partial = new HumanCatalogueDeleteResult(true, null, 1, 0, notRemoved);

        Assert.Equal((HumanCatalogueManageCommand.Deleted("Rsc One", "0123abcd", partial), HumanCatalogueManageLog.Problem),
            HumanCatalogueManageCommand.DeleteOutcome("Rsc One", "0123abcd", partial));
        Assert.Equal(HumanCatalogueManageLog.Routine,
            HumanCatalogueManageCommand.DeleteOutcome("Rsc One", "0123abcd", partial with { NotRemoved = 0 }).Log);
    }

    [Fact]
    public async Task ARefusedDeleteIsAProblemWithItsLineUnchanged()
    {
        var (store, _, two) = await TwoLooksSharingFiles();

        var refused = await store.DeleteAsync(two.ShortId, "Rsc One", CancellationToken.None);

        Assert.False(refused.Deleted);
        Assert.Equal(("delete refused: no saved look has that name and id (it may have been renamed or deleted); nothing was removed.",
            HumanCatalogueManageLog.Problem), HumanCatalogueManageCommand.DeleteOutcome("Rsc One", two.ShortId, refused));
    }

    [Fact]
    public async Task ARenameThatWasMadeIsRoutineAndARefusedOneIsAProblem()
    {
        var (store, _, _) = await TwoLooksSharingFiles();

        var made = await store.RenameAsync("rsc one", "  Rsc Prime ", CancellationToken.None);
        var refused = await store.RenameAsync("Rsc Prime", "rsc two", CancellationToken.None);

        Assert.True(made.Renamed);
        Assert.Equal(("renamed saved look \"rsc one\" to \"Rsc Prime\" on this PC. Its published copy, My appearances and any placed actor are not changed.",
            HumanCatalogueManageLog.Routine), HumanCatalogueManageCommand.RenameOutcome("rsc one", "  Rsc Prime ", made.Renamed, made.Refusal));
        Assert.False(refused.Renamed);
        Assert.Equal(("rename refused: that name is already used.", HumanCatalogueManageLog.Problem),
            HumanCatalogueManageCommand.RenameOutcome("Rsc Prime", "rsc two", refused.Renamed, refused.Refusal));
    }

    [Fact]
    public async Task ADeleteRemovesTheLookAndOnlyTheFilesNoOtherLookUsesAndLeavesEarlierOrphans()
    {
        var (store, one, two) = await TwoLooksSharingFiles();
        var orphan = BlobFile(new string('e', 64));
        File.WriteAllBytes(orphan, [1, 2, 3]);
        var twoBytes = File.ReadAllBytes(EntryFile(two));

        var result = await store.DeleteAsync(one.ShortId, "rsc one", CancellationToken.None);

        Assert.Equal(new HumanCatalogueDeleteResult(true, null, 2, 2, 0), result);
        Assert.False(File.Exists(EntryFile(one)));
        Assert.Equal(twoBytes, File.ReadAllBytes(EntryFile(two)));
        Assert.All(two.Blobs, blob => Assert.True(File.Exists(BlobFile(blob.Hash))));
        Assert.All(one.Blobs.Where(blob => two.Blobs.All(other => other.Hash != blob.Hash)), blob => Assert.False(File.Exists(BlobFile(blob.Hash))));
        Assert.True(File.Exists(orphan));
        var listed = Assert.Single(store.List().Entries);
        Assert.Equal("Rsc Two", listed.Label);
        Assert.True(listed.Complete);
        Assert.Equal("deleted saved look \"Rsc One\" (" + one.ShortId + ") from this PC: 2 stored file(s) removed, 2 kept for other saved looks, " +
            "0 could not be removed and are counted as unused. Its published copy, if any, and any placed actor are not changed.",
            HumanCatalogueManageCommand.Deleted("Rsc One", one.ShortId, result));
    }

    [Fact]
    public async Task AnUnreadableOtherEntryOrAMismatchedIdRefusesTheDeleteWithNothingRemoved()
    {
        var (store, one, two) = await TwoLooksSharingFiles();
        var blobs = Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")).Order(StringComparer.Ordinal).ToArray();

        var wrongId = await store.DeleteAsync(two.ShortId, "Rsc One", CancellationToken.None);
        File.WriteAllText(Path.Combine(catalogue, "entries", Guid.NewGuid().ToString("N") + ".json"), "{ not an entry");
        var unreadable = await store.DeleteAsync(one.ShortId, "Rsc One", CancellationToken.None);

        Assert.False(wrongId.Deleted);
        Assert.Equal("no saved look has that name and id (it may have been renamed or deleted); nothing was removed", wrongId.Refusal);
        Assert.False(unreadable.Deleted);
        Assert.Equal("1 saved-look file(s) could not be read, and one might use the same files; nothing was removed", unreadable.Refusal);
        Assert.True(File.Exists(EntryFile(one)));
        Assert.True(File.Exists(EntryFile(two)));
        Assert.Equal(blobs, Directory.EnumerateFiles(Path.Combine(catalogue, "blobs")).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task ADeleteIsRefusedWhileAStoredFileIsHeldAndAdmittedOnceTheHoldIsReleased()
    {
        var (store, one, _) = await TwoLooksSharingFiles();
        var (hold, problem) = await store.HoldAsync(one.Blobs[0], CancellationToken.None);
        Assert.True(hold is not null, problem);
        Assert.Equal(1, store.Uses);

        var refused = await store.DeleteAsync(one.ShortId, "Rsc One", CancellationToken.None);
        hold!.Dispose();
        hold.Dispose();

        Assert.Equal("a save, an upload or a held file is using the saved looks; nothing was removed", refused.Refusal);
        Assert.True(File.Exists(EntryFile(one)));
        Assert.Equal(0, store.Uses);
        Assert.True((await store.DeleteAsync(one.ShortId, "Rsc One", CancellationToken.None)).Deleted);
    }

    [Fact]
    public async Task AHoldThatFailsReleasesItsUse()
    {
        var store = new HumanCatalogueStore(catalogue);
        var (hold, problem) = await store.HoldAsync(new HumanCatalogueBlob(new string('a', 64), 3), CancellationToken.None);

        Assert.Null(hold);
        Assert.Equal("is missing", problem);
        Assert.Equal(0, store.Uses);
    }

    [Fact]
    public async Task ADeleteIsRefusedWhileACaptureIsRunning()
    {
        var (store, one, _) = await TwoLooksSharingFiles();
        HumanCatalogueDeleteResult? during = null;
        var uses = -1;
        var read = FullRead();

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc Three", store, async token =>
        {
            uses = store.Uses;
            during ??= await store.DeleteAsync(one.ShortId, "Rsc One", token);
            return new HumanCatalogueReadResult(read, null);
        }, () => Now, CancellationToken.None);

        Assert.Null(result.Refusal);
        Assert.Equal(1, uses);
        Assert.Equal("a save, an upload or a held file is using the saved looks; nothing was removed", during!.Refusal);
        Assert.True(File.Exists(EntryFile(one)));
        Assert.Equal(0, store.Uses);
    }

    [Theory]
    [InlineData("rename Rsc One => Rsc Prime", true, "Rsc One", "Rsc Prime")]
    [InlineData("rename Rsc One => ", false, "Rsc One", "")]
    [InlineData("rename Rsc One => A => B", false, "", "")]
    [InlineData("rename Rsc One", false, "", "")]
    [InlineData("rename  => Rsc Prime", false, "", "Rsc Prime")]
    public void TheRenameStepHasExactlyOneSeparator(string step, bool parsed, string label, string newLabel)
    {
        Assert.Equal(parsed, HumanCatalogueManageCommand.TryParseRename(step, out var foundLabel, out var foundNew));
        Assert.Equal(label, foundLabel);
        Assert.Equal(newLabel, foundNew);
        Assert.Equal(parsed, HumanCatalogueManageCommand.IsManageStep(step));
    }

    [Theory]
    [InlineData("delete-look 0a1b2c3d Rsc One", true, "0a1b2c3d", "Rsc One")]
    [InlineData("delete-look 0A1B2C3D Rsc One", false, "", "")]
    [InlineData("delete-look 0a1b2c3 Rsc One", false, "", "")]
    [InlineData("delete-look 0a1b2c3d ", false, "", "")]
    [InlineData("delete-look Rsc One", false, "", "")]
    public void TheDeleteStepNamesAShortIdAndALabel(string step, bool parsed, string shortId, string label)
    {
        Assert.Equal(parsed, HumanCatalogueManageCommand.TryParseDelete(step, out var foundId, out var foundLabel));
        Assert.Equal(shortId, foundId);
        Assert.Equal(label, foundLabel);
        Assert.True(HumanCatalogueManageCommand.IsManageStep(HumanCatalogueManageCommand.Redraw));
        Assert.False(HumanCatalogueManageCommand.IsManageStep("redraw-self now"));
    }

    [Fact]
    public void RedrawMyCharacterCallsOnceForThePlayerOnly()
    {
        var calls = new List<ushort>();
        Assert.Equal(HumanPlayerRedraw.Requested, HumanPlayerRedraw.Request(() => null, () => 7, calls.Add));
        Assert.Equal(new ushort[] { 7 }, calls);
    }

    [Fact]
    public void RedrawMyCharacterIsRefusedOrReportedWithoutARetry()
    {
        var calls = 0;
        Assert.Equal("redraw refused: Penumbra is not available. Nothing was redrawn.",
            HumanPlayerRedraw.Request(() => "Penumbra is not available", () => 7, _ => calls++));
        Assert.Equal("redraw refused: your character was not found. Nothing was redrawn.",
            HumanPlayerRedraw.Request(() => null, () => null, _ => calls++));
        Assert.Equal(0, calls);
        Assert.Equal("redraw failed (InvalidOperationException); it is not retried.",
            HumanPlayerRedraw.Request(() => null, () => 7, _ =>
            {
                calls++;
                throw new InvalidOperationException("a path C:/x");
            }));
        Assert.Equal(1, calls);
    }

    private static readonly string[] EntryFields =
    [
        "blobs", "bodyType", "capturedUtc", "counts", "entryId", "format", "glamourerReference", "glamourerReferenceHash", "glamourerState",
        "glamourerStateHash", "label", "manipulations", "manipulationsHash", "paths", "profileSource", "race", "sex", "skeleton", "skeletonSummary",
        "tribe", "versions",
    ];

    private HumanCatalogueRead FullRead() => Read(
        Local(Write("ivcs/base.sklb", Sklb()), BaseSklb),
        Local(Write("ivcs/human.pbd", Pbd()), ReportedDeformer),
        Local(Write("top.mdl", Bytes(400)), Model),
        Local(Write("fx.avfx", Bytes(300)), Effect),
        Swap(Hair, OtherHair),
        Vanilla("chara/common/texture/sample_a.tex"));

    /// <summary>Viera, Rava, female, body 2, as Glamourer's structured state writes it (the read's identity).</summary>
    private static readonly string VieraReference = CustomizeReferences.For(Look(8, 15, 1, 2));

    private static byte[] Look(byte race, byte tribe, byte sex, byte body)
    {
        var bytes = CustomizeReferences.Identity(race, tribe, sex);
        bytes[2] = body;
        return bytes;
    }

    private HumanCatalogueRead Read(params AppearanceResourceEntry[] entries) =>
        new(mods, entries, Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic glamourer state")), VieraReference,
            "synthetic-manipulations", VieraRava, 2, ["skeleton partials: 1", "skeleton 0: file 0000000000000000, bones 100"], Versions, "0:1:2");

    /// <summary>Each call returns the next read; the last one repeats.</summary>
    private static Func<CancellationToken, Task<HumanCatalogueReadResult>> Reads(params HumanCatalogueRead[] reads)
    {
        var next = 0;
        return _ => Task.FromResult(new HumanCatalogueReadResult(reads[Math.Min(next++, reads.Length - 1)], null));
    }

    private static AppearanceResourceEntry Local(string file, params string[] gamePaths) => new(file, gamePaths);

    private static AppearanceResourceEntry Vanilla(string gamePath) => new(gamePath, [gamePath]);

    private static AppearanceResourceEntry Swap(string gamePath, string target) => new(target, [gamePath]);

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(mods, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>A file of <paramref name="length"/> bytes, sized but never written.</summary>
    private string SizedFile(string name, long length)
    {
        var path = Path.Combine(mods, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var file = File.Create(path))
            file.SetLength(length);
        return path;
    }

    private static byte[] Bytes(int length) => RandomNumberGenerator.GetBytes(length);

    /// <summary>A synthetic .sklb header (version 1301), as the classifier tests build it.</summary>
    private static byte[] Sklb(int payload = 32)
    {
        var data = new byte[16 + payload];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0x736B6C62);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), BinaryPrimitives.ReadUInt32BigEndian(Encoding.ASCII.GetBytes("1301")));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), 16);
        return data;
    }

    private static byte[] Phyb()
    {
        var data = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), 24);
        return data;
    }

    /// <summary>Entries for the given races; the last has a 4-byte body after the tables.</summary>
    private static byte[] Pbd(ushort[]? races = null)
    {
        races ??= [Hyur, Viera];
        var n = races.Length;
        var tablesEnd = 4 + n * 20;
        var data = new byte[tablesEnd + 4];
        BinaryPrimitives.WriteInt32LittleEndian(data, n);
        for (var i = 0; i < n; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4 + i * 12), races[i]);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4 + i * 12 + 4), i == n - 1 ? tablesEnd : 0);
        }
        return data;
    }

    private sealed class SkeletonComparer : IEqualityComparer<HumanCatalogueSkeleton?>
    {
        public bool Equals(HumanCatalogueSkeleton? x, HumanCatalogueSkeleton? y) =>
            x is not null && y is not null && x.RaceCode == y.RaceCode && x.Deformer == y.Deformer && x.Members.SequenceEqual(y.Members);

        public int GetHashCode(HumanCatalogueSkeleton? obj) => 0;
    }

    [Theory]
    [InlineData("added")]
    [InlineData("renamed")]
    [InlineData("removed")]
    [InlineData("stop")]
    [InlineData("unreadable")]
    [InlineData("session")]
    [InlineData("held")]
    [InlineData("duplicate-label")]
    [InlineData("replacement")]
    [InlineData("confirmed")]
    public Task BulkRemovalRequiresExactFreshConfirmation(string scenario) => ExerciseConfirmation(scenario);

    [WindowsFact]
    public Task BulkRemovalStopsOnLockedEntryAndRetainsStop() => ExerciseConfirmation("locked");

    [WindowsFact]
    public Task BulkRemovalHoldsWhenAnotherLoadCanPublishEntries() => ExerciseConfirmation("second-window");

    [WindowsFact]
    public Task BulkRemovalHoldsDuringMaintenance() => ExerciseConfirmation("maintenance");

    private sealed class SoloSlots : IStorageSlots
    {
        private sealed class Maintenance : StorageLockHold
        {
            public override bool Exclusive => true;
            protected override void Release() { }
        }

        public StorageSlotHold? TryTakeSlot() => throw new NotSupportedException();
        public StorageLockHold TryMaintenance() => new Maintenance();
        public bool OtherSlotsInUse(int ownSlot) => false;
    }

    private async Task ExerciseConfirmation(string scenario)
    {
        var layout = new StorageLayout(Path.Combine(root, "config"));
        var locks = new FileStorageLocks(layout);
        var commit = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, 1, null, Guid.NewGuid().ToString("N"));
        StorageSession Session()
        {
            var cache = new AppearanceBlobCache(layout.DefaultCache, AppearanceBlobCache.DefaultLimitBytes, AppearanceCacheMode.Managed);
            return new(commit, layout.DefaultCatalogue, StorageRootMode.Managed, true, cache,
                new AppearanceTransferClient(() => throw new InvalidOperationException(), cache), StorageSessionRefusals.None, null);
        }
        using var session = Session();
        var store = session.Store();
        var sample = FullRead();
        async Task<HumanCatalogueEntry> Capture(string title) =>
            (await HumanCatalogueCapture.CaptureAsync(title, store, Reads(sample, sample), () => Now, CancellationToken.None)).Entry!;
        var first = await Capture("One");
        var hash = first.Blobs.First().Hash;
        var marker = new StorageStopMarker(StorageStopKind.Interrupt, 1, hash, ["One"], false, "test", DateTime.UtcNow.Ticks);
        void SetMarker(StorageStopMarker value) =>
            Assert.Null(StorageCompressionStates.Change(layout, locks, state => state.With(
                state.LocationOrNew(commit.CatalogueId, commit.Root).WithEntry(hash,
                    new StorageFileEntry(hash, StorageFileOperation.Compress, true, false, 3, true)) with { Stop = value }), out _));
        SetMarker(marker);
        var second = await Capture("Two");
        string EntryPath(Guid id) => Path.Combine(layout.DefaultCatalogue, "entries", id.ToString("N") + ".json");
        if (scenario == "duplicate-label")
            File.WriteAllBytes(EntryPath(second.EntryId), HumanCatalogueEntryCodec.Serialize(second with { Label = first.Label }));
        var preview = store.PreviewRemoval(session, marker)!;
        Assert.Equal(2, preview.Targets.Count);
        using var other = Session();
        using var held = scenario == "held" ? await store.UseAsync(CancellationToken.None) : null;
        switch (scenario)
        {
            case "replacement":
                Assert.True((await store.DeleteAsync(second.ShortId, "Two", CancellationToken.None)).Deleted);
                await Capture("Two");
                break;
            case "added": await Capture("Three"); break;
            case "renamed": Assert.True((await store.RenameAsync("Two", "Another", CancellationToken.None)).Renamed); break;
            case "removed": Assert.True((await store.DeleteAsync(second.ShortId, "Two", CancellationToken.None)).Deleted); break;
            case "stop": SetMarker(marker with { Text = "superseded" }); break;
            case "unreadable":
                File.WriteAllText(Path.Combine(layout.DefaultCatalogue, "entries", Guid.NewGuid().ToString("N") + ".json"), "{");
                Assert.Null(store.PreviewRemoval(session, marker));
                break;
        }
        string[] Inventory() => Directory.GetFiles(layout.DefaultCatalogue, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).ToArray();
        using var locked = scenario == "locked" ? File.Open(EntryPath(preview.Targets.Last().EntryId),
            FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        var prior = Inventory();
        var active = scenario == "session" ? other : session;
        IStorageSlots slots = OperatingSystem.IsWindows() ? new FileStorageSlots(layout) : new SoloSlots();
        using var own = OperatingSystem.IsWindows() ? slots.TryTakeSlot() : null;
        using var peer = scenario == "second-window" ? slots.TryTakeSlot() : null;
        using var maintenance = scenario == "maintenance" ? slots.TryMaintenance() : null;
        if (OperatingSystem.IsWindows())
            Assert.NotNull(own);
        if (scenario == "second-window")
            Assert.NotNull(peer);
        if (scenario == "maintenance")
            Assert.NotNull(maintenance);
        var (complete, lines) = await active.Store().RemoveConfirmedAsync(preview, active, layout, locks,
            slots, own?.Slot ?? 0, CancellationToken.None);
        if (scenario == "locked")
        {
            Assert.False(complete);
            Assert.Equal(2, lines.Count);
            Assert.StartsWith("Removal stopped", lines.Last());
            Assert.Single(HumanCatalogueStore.ListReadOnly(layout.DefaultCatalogue).Entries);
            Assert.NotNull(StorageWork.Location(layout, commit)?.Stop);
        }
        else if (scenario is "confirmed" or "duplicate-label")
        {
            Assert.True(complete);
            Assert.Equal(2, lines.Count);
            Assert.Empty(HumanCatalogueStore.ListReadOnly(layout.DefaultCatalogue).Entries);
        }
        else
        {
            Assert.False(complete);
            Assert.StartsWith("Nothing removed", Assert.Single(lines));
            Assert.Equal(prior, Inventory());
        }
    }

    [Theory]
    [InlineData("multiple", 4)]
    [InlineData("legacy", 1)]
    [InlineData("duplicate", 0)]
    [InlineData("cursor", 0)]
    [InlineData("truncated", 0)]
    [InlineData("failure", 0)]
    [InlineData("oversized", 0)]
    [InlineData("exact", 1)]
    public async Task CataloguePagesAreBoundedAndNeverReturnPartialLists(string scenario, int expected)
    {
        var cache = new AppearanceBlobCache(Path.Combine(root, "cache"), AppearanceBlobCache.DefaultLimitBytes, AppearanceCacheMode.Managed);
        var handler = new PageHandler(scenario);
        using var client = new AppearanceTransferClient(() => new("wss://rsc.example.test/rsc/v1/control",
            "rsc1.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", true),
            cache, null, handler);
        var list = await client.ListBundlesAsync();
        Assert.Equal(expected, list.Bundles.Count);
        Assert.Equal(expected > 0, list.Result == AppearanceTransferResult.Success);
        Assert.Equal(scenario == "multiple" ? 4 : scenario is "legacy" or "cursor" or "oversized" or "exact" ? 1 : 2, handler.Pages);
    }

    private sealed class PageHandler(string scenario) : HttpMessageHandler
    {
        public int Pages { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var cursor = Assert.Single(request.Headers.GetValues("X-RSC-List-After"));
            Assert.Equal(Pages == 0 ? "first" : Pages.ToString("x64"), cursor);
            Pages++;
            if (scenario == "failure" && Pages == 2)
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Conflict));
            var id = scenario == "duplicate" ? 1.ToString("x64") : Pages.ToString("x64");
            var bundles = new[] { new { bundleId = id, owner = "owner", totalBytes = 1, storedBytes = 1,
                createdAt = "2026-01-02T00:00:00Z", published = true, name = "name",
                description = scenario == "multiple" ? new string('a', 1_100_000) : "", folder = "" } };
            string? next = scenario == "cursor" ? "invalid" : Pages == 4 || scenario is "exact" or "oversized" ? null : id;
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            var paged = scenario != "legacy" && (scenario != "truncated" || Pages == 1);
            if (paged)
                response.Headers.Add("X-RSC-List-Page", "1");
            var json = paged ? JsonSerializer.Serialize(new { bundles, next }) : JsonSerializer.Serialize(new { bundles });
            if (scenario is "exact" or "oversized")
                json = json.PadRight(4 * 1024 * 1024 + (scenario == "exact" ? 0 : 1));
            response.Content = new StringContent(json);
            return Task.FromResult(response);
        }
    }
}

/// <summary>Runs only on Windows, where file sharing modes are enforced; reported as skipped elsewhere.</summary>
file sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Windows file sharing modes only; not run on this operating system.";
    }
}
