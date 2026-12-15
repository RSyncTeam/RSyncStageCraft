using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// BC7 eligibility and admission
/// eligibility, TEX validation, the lease and its cleanup, and the save's
/// conversion with a fake converter. Synthetic files only: no game, no IPC,
/// no Penumbra and no real texture. The lease-lock checks open real files with
/// real sharing; Windows enforces the sharing (the CI test job runs on
/// windows-2022), so the checks that need Windows' refusals return early elsewhere.
/// One class, so the process-wide one-BC7-save gate is never shared between
/// tests running in parallel.
/// </summary>
public sealed class HumanBc7Tests : IDisposable
{
    private const string Base = "chara/equipment/e0001/texture/v01_c0101e0001_top_base.tex";
    private const string Diffuse = "chara/accessory/a0001/texture/v01_c0101a0001_ear_d.tex";
    private const string Normal = "chara/equipment/e0001/texture/v01_c0101e0001_top_norm.tex";
    private const string Model = "chara/equipment/e0001/model/c0101e0001_top.mdl";
    private const string IndexMap = "chara/equipment/e0001/texture/v01_c0101e0001_top_id.tex";
    private const string CatalogueId = "0123456789abcdef0123456789abcdef";

    private static readonly HumanCatalogueProcess ThisProcess = new(Environment.ProcessId, 638_000_000_000_000_000);
    private static readonly HumanCatalogueVersions Versions = new("2026.01.01.0000.0000", "1.0.0.0", "1.0.0.0", null);
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-bc7", Guid.NewGuid().ToString("N"));
    private readonly string mods;
    private readonly string catalogue;
    private readonly string convert;
    private readonly List<FileStream> kept = [];

    public HumanBc7Tests()
    {
        HumanBc7Gate.ResetForTests();
        mods = Path.Combine(root, "mods");
        catalogue = Path.Combine(root, "catalogue");
        convert = HumanBc7Workspaces.Folder(catalogue);
        Directory.CreateDirectory(mods);
        Directory.CreateDirectory(catalogue);
    }

    public void Dispose()
    {
        foreach (var stream in kept)
            stream.Dispose();
        HumanBc7Gate.ResetForTests();
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // Accept every texture path,
    // whatever its folder, category or name (gear, accessory, human body and hair, weapons, creator subfolders, upper case);
    // only the index map is ruled out by its use. The format and structure are then the file's own header's.
    [Theory]
    [InlineData(Base, true, false)]
    [InlineData(Diffuse, true, false)]
    [InlineData(Normal, true, false)]
    [InlineData("chara/equipment/e0001/texture/v01_c0101e0001_top_mask.tex", true, false)]
    [InlineData("chara/equipment/e0001/texture/v01_c0101e0001_top_s.tex", true, false)]
    [InlineData(IndexMap, true, true)]
    [InlineData("chara/equipment/e0001/texture/creator/sub/top_id.tex", true, true)]
    [InlineData("chara/human/c0101/obj/body/b0001/texture/c0101b0001_base.tex", true, false)]
    [InlineData("chara/human/c0101/obj/hair/h0001/texture/c0101h0001_hir_norm.tex", true, false)]
    [InlineData("chara/weapon/w0101/obj/body/b0001/texture/v01_w0101b0001_d.tex", true, false)]
    [InlineData("chara/equipment/e0001/texture/V01_C0101E0001_TOP_BASE.TEX", true, false)]
    [InlineData("chara/equipment/e001/texture/v01_c0101e0001_top_base.tex", true, false)]
    [InlineData("chara/equipment/e0001/texture/sub/v01_top_base.tex", true, false)]
    [InlineData("chara/equipment/e0001/texture/v01_top_identity.tex", true, false)]
    [InlineData("chara/equipment/e0001/texture/v01_c0101e0001_top_base.tex.bak", false, false)]
    [InlineData(Model, false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void EveryTexturePathIsATextureUseAndOnlyTheIndexMapIsRuledOutByName(string? gamePath, bool texture, bool indexMap)
    {
        Assert.Equal(texture, HumanBc7Eligibility.IsTextureGamePath(gamePath));
        Assert.Equal(indexMap, HumanBc7Eligibility.IsIndexMapGamePath(gamePath));
    }

    [Fact]
    public void AFileSharedByTextureUsesConvertsAndOnlyAConflictingUseKeepsIt()
    {
        // A file mapped to a colour map and a normal or mask path is no longer kept for that.
        var shared = new string('a', 64);
        var alone = new string('b', 64);
        var withIndex = new string('c', 64);
        var withModel = new string('d', 64);
        var index = new string('e', 64);
        var paths = new List<HumanCataloguePath>
        {
            new(Base, shared, null),
            new(Normal, shared, null),
            new(Diffuse, alone, null),
            new("chara/equipment/e0002/texture/v01_c0101e0002_top_d.tex", withIndex, null),
            new("chara/equipment/e0002/texture/v01_c0101e0002_top_id.tex", withIndex, null),
            new("chara/equipment/e0003/texture/v01_c0101e0003_top_d.tex", withModel, null),
            new("chara/equipment/e0003/model/c0101e0003_top.mdl", withModel, null),
            new(IndexMap, index, null),
            new(Model, null, "chara/equipment/e0002/model/c0101e0002_top.mdl"),
            new("chara/equipment/e0004/model/c0101e0004_top.mdl", new string('f', 64), null),
        };

        var uses = HumanBc7Eligibility.TextureUses(paths).ToDictionary(pair => pair.Key.Value, pair => pair.Value);

        Assert.Equal(new[] { shared, alone, withIndex, withModel, index }.Order(StringComparer.Ordinal), uses.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new HumanBc7Use("v01_c0101e0001_top_base.tex", null), uses[shared]);
        Assert.Equal(new HumanBc7Use("v01_c0101a0001_ear_d.tex", null), uses[alone]);
        Assert.Equal(HumanBc7Eligibility.SharedWithIndexMap, uses[withIndex].UseProblem);
        Assert.Equal(HumanBc7Eligibility.NotOnlyTexture, uses[withModel].UseProblem);
        Assert.Equal(HumanBc7Eligibility.IndexMap, uses[index].UseProblem);
    }

    [Theory]
    [InlineData(HumanTexFile.FormatB8G8R8A8, 256, 256, 9)]
    [InlineData(HumanTexFile.FormatB8G8R8X8, 512, 128, 1)]
    [InlineData(HumanTexFile.FormatB8G8R8A8, 4096, 4096, 13)]
    [InlineData(HumanTexFile.FormatB8G8R8A8, 4, 4, 3)]
    // Sides in whole 4 x 4 blocks, not only powers of two, up to 16384 (Direct3D 11's largest texture).
    [InlineData(HumanTexFile.FormatB8G8R8A8, 96, 64, 7)]
    [InlineData(HumanTexFile.FormatB8G8R8X8, 1000, 12, 1)]
    [InlineData(HumanTexFile.FormatB8G8R8A8, 8192, 4, 1)]
    [InlineData(HumanTexFile.FormatB8G8R8A8, 16384, 4, 1)]
    public void AnUncompressedPlain2DTextureIsAnEligibleSource(uint format, int width, int height, int mips)
    {
        var bytes = Tex(format, width, height, mips);
        Assert.Null(HumanTexFile.SourceProblem(HumanTexFile.ReadHeader(bytes)!, bytes.LongLength));
    }

    // One reason for every kept format became a group and a reason naming the format.
    [Theory]
    [InlineData(0x3420u, HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC1)")]
    [InlineData(0x3430u, HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC2)")]
    [InlineData(0x3431u, HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC3)")]
    [InlineData(0x6120u, HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC4)")]
    [InlineData(0x6230u, HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC5)")]
    [InlineData(0x6330u, HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC6H)")]
    [InlineData(HumanTexFile.FormatBc7, HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC7)")]
    [InlineData(0x2460u, HumanBc7SkipKind.Unsupported,
        "a floating-point format (R16G16B16A16F) for high-range or data values, which BC7 cannot hold; it would need a different target")]
    [InlineData(0x2150u, HumanBc7SkipKind.Unsupported,
        "a floating-point format (R32F) for high-range or data values, which BC7 cannot hold; it would need a different target")]
    [InlineData(0x1130u, HumanBc7SkipKind.Unsupported, "one byte per pixel already (L8), so BC7 would not make it smaller")]
    [InlineData(0x1131u, HumanBc7SkipKind.Unsupported, "one byte per pixel already (A8), so BC7 would not make it smaller")]
    [InlineData(0x1440u, HumanBc7SkipKind.Unsupported, "16-bit colour (B4G4R4A4), which this revision does not convert")]
    [InlineData(0x1441u, HumanBc7SkipKind.Unsupported, "16-bit colour (B5G5R5A1), which this revision does not convert")]
    [InlineData(0x1452u, HumanBc7SkipKind.Unsupported, "a format this revision does not convert (0x1452)")]
    [InlineData(0x4250u, HumanBc7SkipKind.Unsupported, "a format this revision does not convert (0x4250)")]
    [InlineData(0x0u, HumanBc7SkipKind.Unsupported, "a format this revision does not convert (0x0000)")]
    public void ABlockCompressedOrUnsupportedFormatIsKeptWithItsGroupAndReason(uint format, HumanBc7SkipKind kind, string reason)
    {
        var header = Header(HumanTexFile.TextureType2D, format, 64, 64, 1, 1, 0, [0, 0, 0], [80]);
        Assert.Equal(((HumanBc7SkipKind, string)?)(kind, reason), HumanTexFile.Classify(HumanTexFile.ReadHeader(header)!, 80 + 64 * 64 * 4));
        Assert.Equal(reason, HumanTexFile.SourceProblem(HumanTexFile.ReadHeader(header)!, 80 + 64 * 64 * 4));
    }

    [Fact]
    public void TheMipBytesTopBitIsAFlagNotACount()
    {
        var bytes = Tex(HumanTexFile.FormatB8G8R8A8, 16, 16, 2);
        bytes[14] |= 0x80;
        var header = HumanTexFile.ReadHeader(bytes)!;
        Assert.Equal(2, header.MipCount);
        Assert.True(header.MipUnknownFlag);
        Assert.Null(HumanTexFile.SourceProblem(header, bytes.LongLength));
    }

    [Theory]
    [InlineData("type")]
    [InlineData("cube")]
    [InlineData("array")]
    [InlineData("depth")]
    [InlineData("not-power")]
    [InlineData("too-large")]
    [InlineData("too-small")]
    [InlineData("no-mips")]
    [InlineData("too-many-mips")]
    [InlineData("lod")]
    [InlineData("first-offset")]
    [InlineData("gap")]
    [InlineData("unused-offset")]
    [InlineData("short")]
    [InlineData("long")]
    public void AMalformedSourceIsNotEligible(string flaw)
    {
        var (width, height, mips) = flaw switch
        {
            // 96 x 64 and 16384 x 4 are converted now; the flaws are a side that is not a
            // whole block, a side over the 16384 bound, and a side smaller than one block.
            "not-power" => (98, 64, 1),
            "too-large" => (16388, 4, 1),
            "too-small" => (2, 2, 1),
            "too-many-mips" => (16, 16, 6),
            _ => (16, 16, 2),
        };
        var bytes = Tex(HumanTexFile.FormatB8G8R8A8, width, height, mips);
        var length = bytes.LongLength;
        switch (flaw)
        {
            case "type":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x1000000); // 3D
                break;
            case "cube":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, HumanTexFile.TextureType2D | 0x2000000);
                break;
            case "array":
                bytes[15] = 2;
                break;
            case "depth":
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 2);
                break;
            case "no-mips":
                bytes[14] = 0;
                break;
            case "lod":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 2);
                break;
            case "first-offset":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 96);
                break;
            case "gap":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32), 80 + 16 * 16 * 4 + 16);
                break;
            case "unused-offset":
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), 4);
                break;
            case "short":
                length--;
                break;
            case "long":
                length++;
                break;
        }
        Assert.NotNull(HumanTexFile.SourceProblem(HumanTexFile.ReadHeader(bytes)!, length));
    }

    [Fact]
    public void AHeaderShorterThan80BytesIsNotRead() => Assert.Null(HumanTexFile.ReadHeader(new byte[79]));

    [Theory]
    [InlineData(1, 9)]
    [InlineData(9, 1)]
    public void AValidBc7OutputMayHaveItsOwnMipCount(int sourceMips, int outputMips)
    {
        // The mip count checked is the one the output actually has (within bounds), whatever the source had.
        var source = HumanTexFile.ReadHeader(Tex(HumanTexFile.FormatB8G8R8A8, 256, 64, sourceMips))!;
        var output = Tex(HumanTexFile.FormatBc7, 256, 64, outputMips);
        Assert.Null(HumanTexFile.OutputProblem(source, HumanTexFile.ReadHeader(output)!, output.LongLength));
    }

    [Theory]
    [InlineData("format")]
    [InlineData("size")]
    [InlineData("length")]
    [InlineData("layout")]
    public void AnInvalidOutputIsReported(string flaw)
    {
        var source = HumanTexFile.ReadHeader(Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1))!;
        var output = flaw switch
        {
            "format" => Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1),
            "size" => Tex(HumanTexFile.FormatBc7, 64, 32, 1),
            _ => Tex(HumanTexFile.FormatBc7, 64, 64, 2),
        };
        var length = flaw == "length" ? output.LongLength - 16 : output.LongLength;
        if (flaw == "layout")
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(32), 0);
        Assert.NotNull(HumanTexFile.OutputProblem(source, HumanTexFile.ReadHeader(output)!, length));
    }

    [Fact]
    public void TheSizeBoundsAreP256AndEachTexturesOwnOutputBound()
    {
        // Direct3D 11 allows up to 16,384 pixels per side.
        // Check the source size and workspace budget separately for each texture.
        Assert.Equal(268_435_456L, HumanTexFile.MaximumSourceBytes);
        Assert.Equal(AppearanceLimits.MaximumBlobBytes, HumanTexFile.MaximumSourceBytes);
        Assert.Equal(16384, HumanTexFile.MaximumSide);
        // Check every block-aligned width at the largest allowed height for a single-mip 32-bit source.
        // The copy (up to 256 MiB) and its output bound must fit in the 512 MiB workspace. The largest bound is
        // 4244 x 15812's 89,516,192 bytes, a little over 8192 x 8192's 89,478,576 (tail mips round up to whole blocks).
        long largest = 0;
        for (var width = HumanTexFile.BlockSide; width <= HumanTexFile.MaximumSide; width += HumanTexFile.BlockSide)
        {
            var height = (int)Math.Min(HumanTexFile.MaximumSide, (HumanTexFile.MaximumSourceBytes - HumanTexFile.HeaderBytes) / (4L * width) / 4 * 4);
            if (height >= HumanTexFile.BlockSide)
                largest = Math.Max(largest, HumanTexFile.OutputBytesBound(width, height));
        }
        Assert.Equal(89_516_192L, largest);
        Assert.Equal(89_478_576L, HumanTexFile.OutputBytesBound(8192, 8192));
        Assert.True(HumanTexFile.MaximumSourceBytes + largest <= HumanBc7Conversion.DefaultBudgetBytes);
    }

    [Fact]
    public void ALongRectangleIsAdmittedByItsBytesAndOnlyASideOverDirect3D11sLargestIsBound()
    {
        // 16384 x 2048, one mip, 32-bit. Header and length arithmetic only (no 128 MiB buffer).
        static HumanTexHeader Header2D(int width, int height) =>
            HumanTexFile.ReadHeader(Header(HumanTexFile.TextureType2D, HumanTexFile.FormatB8G8R8A8, width, height, 1, 1, 0, [0, 0, 0], [80]))!;
        var length = 80 + 16384 * 2048 * 4L;
        Assert.Equal(134_217_808L, length);
        Assert.True(length <= HumanTexFile.MaximumSourceBytes);
        Assert.Null(HumanTexFile.Classify(Header2D(16384, 2048), length));
        // Its 13-mip BC7 output bound, and the next file's reservation: well inside the unchanged 512 MiB budget.
        Assert.Equal(44_739_392L, HumanTexFile.OutputBytesBound(16384, 2048));
        Assert.Equal(178_957_200L, length + HumanTexFile.OutputBytesBound(16384, 2048));
        Assert.True(length + HumanTexFile.OutputBytesBound(16384, 2048) <= HumanBc7Conversion.DefaultBudgetBytes);
        // The side bound alone: one block wider is kept as over a resource bound, whatever its bytes.
        Assert.Equal((HumanBc7SkipKind.ResourceBound, "a side is larger than 16384 pixels, Direct3D 11's largest texture"),
            HumanTexFile.Classify(Header2D(16388, 4), 80 + 16388 * 4 * 4L));
        Assert.Equal((HumanBc7SkipKind.ResourceBound, "a side is larger than 16384 pixels, Direct3D 11's largest texture"),
            HumanTexFile.Classify(Header2D(4, 16388), 80 + 16388 * 4 * 4L));
    }

    // ---------- the lease lock: real files, real sharing ----------

    [Fact]
    public void CreateNewNeverOpensAnExistingLock()
    {
        Directory.CreateDirectory(convert);
        var path = HumanBc7Workspaces.LockPath(convert, Id(1));
        using (var first = FileStorageLocks.TryCreateNewShared(path))
            Assert.NotNull(first);
        Assert.Null(FileStorageLocks.TryCreateNewShared(path));
    }

    [Fact]
    public void CleanupNeverCreatesALock()
    {
        Directory.CreateDirectory(convert);
        var path = HumanBc7Workspaces.LockPath(convert, Id(2));
        Assert.Null(FileStorageLocks.TryOpenExistingExclusive(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AnExclusiveOpenIsRefusedWhileTheSharedHoldIsOpenAndTheLockCannotBeDeleted()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (hold, id) = Leased(Id(3));
        var path = HumanBc7Workspaces.LockPath(convert, id);

        Assert.Null(FileStorageLocks.TryOpenExistingExclusive(path));
        Assert.ThrowsAny<IOException>(() => File.Delete(path));
        Assert.Equal(HumanBc7CleanupOutcome.Held, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));
        Assert.True(Directory.Exists(HumanBc7Workspaces.WorkspacePath(convert, id)));

        hold.Dispose();
        using (var exclusive = FileStorageLocks.TryOpenExistingExclusive(path))
            Assert.NotNull(exclusive);
    }

    [Fact]
    public void ASettledLeaseIsDeletedWorkspaceFirstThenItsLock()
    {
        var (hold, id) = Leased(Id(4));
        hold.Dispose();

        Assert.Equal(HumanBc7CleanupOutcome.Deleted, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));

        Assert.False(Directory.Exists(HumanBc7Workspaces.WorkspacePath(convert, id)));
        Assert.False(File.Exists(HumanBc7Workspaces.LockPath(convert, id)));
    }

    [Theory]
    [InlineData("catalogue")]
    [InlineData("unexpected-file")]
    [InlineData("subfolder")]
    [InlineData("owner-disagrees")]
    [InlineData("owner-unreadable")]
    [InlineData("record-unreadable")]
    [InlineData("empty-record-with-folder")]
    public void AnUnprovenOwnerIsKeptUntouched(string flaw)
    {
        var (hold, id) = Leased(Id(5));
        var workspace = HumanBc7Workspaces.WorkspacePath(convert, id);
        var lockPath = HumanBc7Workspaces.LockPath(convert, id);
        hold.Dispose();
        var catalogueId = CatalogueId;
        switch (flaw)
        {
            case "catalogue":
                catalogueId = new string('f', 32);
                break;
            case "unexpected-file":
                File.WriteAllBytes(Path.Combine(workspace, "notes.txt"), [1]);
                break;
            case "subfolder":
                Directory.CreateDirectory(Path.Combine(workspace, "in-0.tex.d"));
                break;
            case "owner-disagrees":
                HumanBc7Workspaces.WriteOwnerState(workspace, Owner(id, "Converting") with { ProcessId = 1 });
                break;
            case "owner-unreadable":
                File.WriteAllText(Path.Combine(workspace, HumanBc7Workspaces.OwnerFile), "{");
                break;
            case "record-unreadable":
                File.WriteAllText(lockPath, "not a record");
                break;
            case "empty-record-with-folder":
                File.WriteAllBytes(lockPath, []);
                break;
        }
        var before = Snapshot();

        Assert.Equal(HumanBc7CleanupOutcome.Unproven, HumanBc7Workspaces.Cleanup(convert, id, catalogueId));

        Assert.Equal(before, Snapshot());
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("owner-gone")]
    [InlineData("empty")]
    [InlineData("folder-gone")]
    public void AnInterruptedCleanupIsProvenByItsLockAndFinished(string state)
    {
        var (hold, id) = Leased(Id(6));
        hold.Dispose();
        var workspace = HumanBc7Workspaces.WorkspacePath(convert, id);
        switch (state)
        {
            case "partial":
                File.Delete(HumanBc7Workspaces.InputPath(workspace, 0));
                break;
            case "owner-gone":
                foreach (var file in Directory.GetFiles(workspace))
                    File.Delete(file);
                File.WriteAllBytes(HumanBc7Workspaces.OutputPath(workspace, 0), [1, 2]);
                break;
            case "empty":
                foreach (var file in Directory.GetFiles(workspace))
                    File.Delete(file);
                break;
            case "folder-gone":
                Directory.Delete(workspace, recursive: true);
                break;
        }

        Assert.Equal(HumanBc7CleanupOutcome.Deleted, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));

        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public void ALockWithAnEmptyRecordAndNoFolderIsACrashRightAfterCreateNewAndIsRemoved()
    {
        Directory.CreateDirectory(convert);
        var id = Id(7);
        File.WriteAllBytes(HumanBc7Workspaces.LockPath(convert, id), []);

        Assert.Equal(HumanBc7CleanupOutcome.Deleted, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public void AFolderWithNoLockIsNeverDeleted()
    {
        Directory.CreateDirectory(convert);
        var id = Id(8);
        var workspace = HumanBc7Workspaces.WorkspacePath(convert, id);
        Directory.CreateDirectory(workspace);
        HumanBc7Workspaces.WriteOwnerState(workspace, Owner(id, "Ready"));

        Assert.Equal(HumanBc7CleanupOutcome.Unproven, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));
        var swept = HumanBc7Workspaces.Sweep(convert, CatalogueId, ThisProcess);

        Assert.Equal(1, swept.Unproven);
        Assert.True(File.Exists(Path.Combine(workspace, HumanBc7Workspaces.OwnerFile)));
        Assert.True(swept.KeptBytes > 0);
    }

    [Fact]
    public void TheSweepFinishesSettledLeasesKeepsHeldOnesAndNamesThisProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (settledHold, settled) = Leased(Id(9));
        settledHold.Dispose();
        var (held, heldId) = Leased(Id(10));
        var (foreign, foreignId) = Leased(Id(11), new HumanCatalogueProcess(ThisProcess.Id + 1, ThisProcess.StartTicksUtc));

        var swept = HumanBc7Workspaces.Sweep(convert, CatalogueId, ThisProcess);

        Assert.Equal((1, 2, 0, 0), (swept.Deleted, swept.Held, swept.Unproven, swept.Failed));
        Assert.True(swept.HeldByThisProcess);
        Assert.False(File.Exists(HumanBc7Workspaces.LockPath(convert, settled)));
        Assert.True(Directory.Exists(HumanBc7Workspaces.WorkspacePath(convert, heldId)));
        Assert.True(Directory.Exists(HumanBc7Workspaces.WorkspacePath(convert, foreignId)));

        held.Dispose();
        var again = HumanBc7Workspaces.Sweep(convert, CatalogueId, ThisProcess);
        Assert.Equal((1, 1), (again.Deleted, again.Held));
        // Another process's live lease is never this process's: BC7 is not refused for it.
        Assert.False(again.HeldByThisProcess);
        foreign.Dispose();
    }

    [Fact]
    public void TheConsumerReleasingLastSettlesTheLeaseOnce()
    {
        var settled = 0;
        var lease = NewLease(Id(12), _ => settled++);
        var native = lease.TryAddNative()!;
        native.Dispose();
        Assert.False(lease.IsSettled);
        Assert.True(Directory.Exists(lease.Workspace));

        lease.Consumer.Dispose();
        lease.Consumer.Dispose();
        native.Dispose();

        Assert.True(lease.IsSettled);
        Assert.Equal(1, settled);
        Assert.Equal(HumanBc7CleanupOutcome.Deleted, lease.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
        Assert.Null(lease.TryAddNative());
    }

    [Fact]
    public void ANativeWriterReleasingLastSettlesTheLease()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var lease = NewLease(Id(13));
        var native = lease.TryAddNative()!;
        lease.Consumer.Dispose();

        // The consumer is gone, but Penumbra may still write: a sweep must keep the workspace.
        Assert.Equal(HumanBc7CleanupOutcome.Held, HumanBc7Workspaces.Cleanup(convert, lease.Id, CatalogueId));
        Assert.True(File.Exists(HumanBc7Workspaces.InputPath(lease.Workspace, 0)));

        native.Dispose();

        Assert.True(lease.IsSettled);
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public void ADetachWinsOverEveryLaterRelease()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var detached = new List<FileStream>();
        var settled = 0;
        var lease = NewLease(Id(14), _ => settled++, stream =>
        {
            detached.Add(stream);
            return true;
        });
        var native = lease.TryAddNative()!;

        Assert.Equal(HumanBc7DetachResult.Detached, lease.Detach());
        Assert.Null(lease.TryAddNative());
        native.Dispose();
        lease.Consumer.Dispose();

        Assert.False(lease.IsSettled);
        Assert.Equal(0, settled);
        Assert.Single(detached);
        // The handle stays open: no cleanup can touch the workspace until the game exits.
        Assert.Equal(HumanBc7CleanupOutcome.Held, HumanBc7Workspaces.Cleanup(convert, lease.Id, CatalogueId));
        Assert.True(HumanBc7Workspaces.Sweep(convert, CatalogueId, ThisProcess).HeldByThisProcess);
        kept.AddRange(detached);
    }

    [Fact]
    public async Task WithNothingEligibleThePlanIsUnchangedAndTheConverterIsNeverAsked()
    {
        // Uncompressed normal maps qualify for conversion. Use an index map to exercise the skipped path.
        var plan = await Plan(Local(Write("top.mdl", Bytes(64)), Model), Local(Write("id.tex", Tex(HumanTexFile.FormatB8G8R8A8, 16, 16, 1)), IndexMap),
            Local(Write("bc5.tex", Tex(0x6230, 16, 16, 1)), Base));
        var converter = new FakeConverter { Refusal = "must not be asked" };

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter), CancellationToken.None);

        Assert.Same(plan, result.Plan);
        Assert.Null(result.Lease);
        Assert.Equal((0, 3), (result.Converted, result.Kept));
        Assert.Equal(1, result.OtherFiles);
        Assert.Equal(new[] { HumanBc7SkipKind.AlreadyCompressed, HumanBc7SkipKind.Unsupported },
            result.Skipped!.Select(skip => skip.Kind).Order().ToArray());
        Assert.Equal(0, converter.Asked + converter.Started);
        Assert.False(Directory.Exists(convert));
    }

    [Fact]
    public async Task CustomFoldersHumanTexturesSharedMapsAndAnyFileNameAreConvertedAndEveryPathNamesTheResult()
    {
        // Creator subfolders, body and hair textures, a colour map also used as a mask, and a mod file named
        // unlike its game path are all converted; every game path of a shared file names the one converted blob.
        const string creator = "chara/equipment/e0001/texture/creator/caramel/v2/top_base.tex";
        const string body = "chara/human/c0101/obj/body/b0001/texture/c0101b0001_base.tex";
        const string hair = "chara/human/c0101/obj/hair/h0001/texture/c0101h0001_hir_norm.tex";
        const string mask = "chara/equipment/e0001/texture/creator/caramel/v2/top_mask.tex";
        var sources = new[]
        {
            Write("final colour (2).tex", Tex(HumanTexFile.FormatB8G8R8A8, 96, 64, 7)),
            Write("skin.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 7)),
            Write("hair.tex", Tex(HumanTexFile.FormatB8G8R8X8, 32, 64, 1)),
            Write("shared.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 32, 7)),
        };
        var originals = sources.Select(File.ReadAllBytes).ToList();
        var plan = await Plan(Local(sources[0], creator), Local(sources[1], body), Local(sources[2], hair), Local(sources[3], Base, mask),
            Local(Write("top.mdl", Bytes(64)), Model));
        var converter = new FakeConverter();

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter), CancellationToken.None);

        Assert.Null(result.Refusal);
        Assert.Equal((4, 1, 1), (result.Converted, result.Kept, result.OtherFiles));
        Assert.Empty(result.Skipped!);
        Assert.Equal(4, converter.Started);
        var stored = result.Plan!.Paths.ToDictionary(path => path.GamePath, path => path.Blob);
        Assert.Equal(stored[Base], stored[mask]);
        foreach (var (gamePath, source) in new[] { (creator, 0), (body, 1), (hair, 2), (Base, 3) })
        {
            Assert.NotEqual(Hash(originals[source]), stored[gamePath]);
            var file = result.Plan.Files.Single(file => file.Blob.Hash.Value == stored[gamePath]);
            var output = HumanTexFile.ReadHeader(File.ReadAllBytes(file.Source))!;
            Assert.Equal(HumanTexFile.FormatBc7, output.Format);
            Assert.Equal(HumanTexFile.ReadHeader(originals[source])!.Width, output.Width);
        }
        Assert.Equal(stored[Model], plan.Paths.Single(path => path.GamePath == Model).Blob);
        Assert.Equal(originals, sources.Select(File.ReadAllBytes).ToList());
        Assert.Equal(result.Plan.Files.Sum(file => file.Blob.Size), result.Plan.Counts.Bytes);
        result.Lease!.Consumer.Dispose();
    }

    [Fact]
    public async Task EveryKeptTextureHasItsGroupAndReasonAndTheConverterIsNeverAsked()
    {
        const string folder = "chara/equipment/e0005/texture/creator/";
        var tooLong = Tex(HumanTexFile.FormatB8G8R8A8, 16, 16, 1);
        var plan = await Plan(
            Local(Write("bc4.tex", Tex(0x6120, 64, 64, 1)), folder + "a_mask.tex"),
            Local(Write("bc6h.tex", Tex(0x6330, 32, 32, 1)), folder + "b_base.tex"),
            Local(Write("bc5-index.tex", Tex(0x6230, 16, 16, 1)), folder + "c_id.tex"),
            Local(Write("float.tex", Tex(0x2460, 16, 16, 1)), folder + "d_base.tex"),
            Local(Write("index.tex", Tex(HumanTexFile.FormatB8G8R8A8, 32, 16, 1)), folder + "e_id.tex"),
            // Sizes differ, so no two files here have the same bytes (one file would then carry both names).
            Local(Write("shared-index.tex", Tex(HumanTexFile.FormatB8G8R8A8, 16, 16, 1)), folder + "f_d.tex", folder + "f_id.tex"),
            Local(Write("odd.tex", Tex(HumanTexFile.FormatB8G8R8A8, 98, 64, 1)), folder + "g_base.tex"),
            Local(Write("wide.tex", Tex(HumanTexFile.FormatB8G8R8A8, 16388, 4, 1)), folder + "h_base.tex"),
            Local(Write("long.tex", [.. tooLong, 0]), folder + "i_base.tex"),
            Local(Write("short.tex", Bytes(40)), folder + "j_base.tex"),
            Local(Write("top.mdl", Bytes(64)), Model));
        var converter = new FakeConverter { Refusal = "must not be asked" };

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter), CancellationToken.None);

        Assert.Same(plan, result.Plan);
        Assert.Equal((0, 11, 1), (result.Converted, result.Kept, result.OtherFiles));
        Assert.Equal(0, converter.Asked + converter.Started);
        Assert.False(Directory.Exists(convert));
        var reasons = result.Skipped!.ToDictionary(skip => skip.Name, skip => (skip.Kind, skip.Reason));
        Assert.Equal((HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC4)"), reasons["a_mask.tex"]);
        Assert.Equal((HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC6H)"), reasons["b_base.tex"]);
        // An already compressed texture says so, whatever its use.
        Assert.Equal((HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC5)"), reasons["c_id.tex"]);
        Assert.Equal(HumanBc7SkipKind.Unsupported, reasons["d_base.tex"].Kind);
        Assert.StartsWith("a floating-point format (R16G16B16A16F)", reasons["d_base.tex"].Reason, StringComparison.Ordinal);
        Assert.Equal((HumanBc7SkipKind.Unsupported, HumanBc7Eligibility.IndexMap), reasons["e_id.tex"]);
        Assert.Equal((HumanBc7SkipKind.Unsupported, HumanBc7Eligibility.SharedWithIndexMap), reasons["f_d.tex"]);
        Assert.Equal((HumanBc7SkipKind.Unsupported, "its sides are not whole 4 x 4 blocks, which a BC7 texture's top level needs"), reasons["g_base.tex"]);
        Assert.Equal((HumanBc7SkipKind.ResourceBound, "a side is larger than 16384 pixels, Direct3D 11's largest texture"), reasons["h_base.tex"]);
        Assert.Equal((HumanBc7SkipKind.Invalid, "the file's length does not match its mips"), reasons["i_base.tex"]);
        Assert.Equal((HumanBc7SkipKind.Invalid, "its header could not be read, or its length is not the captured file's"), reasons["j_base.tex"]);
        Assert.Equal("BC7: 0 texture(s) converted; 10 texture(s) kept as they are (3 already compressed, 4 unsupported format or use, " +
            "2 invalid, 1 over a resource bound); 1 other file(s) unchanged", HumanBc7Conversion.Summary(result));
        // The compact result for the Saved looks panel counts the kept textures only (not the other files).
        Assert.Equal("BC7: 0 texture(s) converted, 10 kept", HumanBc7Conversion.Compact(result));
        Assert.Equal(reasons.Keys.Order(StringComparer.Ordinal).Select(name => $"BC7 kept {name}: {reasons[name].Reason}"),
            HumanBc7Conversion.Details(result));
    }

    [Fact]
    public async Task EachTextureReservesItsOwnOutputBoundAndAFinishedCopyIsRemovedBeforeTheNext()
    {
        // Retaining completed copies and reserving the largest output for every input would
        // otherwise make a save of several large textures refuse well inside the 512 MiB budget.
        var first = Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1));
        var second = Write("ear.tex", Tex(HumanTexFile.FormatB8G8R8X8, 64, 64, 1));
        var plan = await Plan(Local(first, Base), Local(second, Diffuse));
        var size = plan.Files[0].Blob.Size;
        Assert.Equal(80 + 64 * 64 * 4L, size);
        // 64 x 64 in BC7 with 7 mips: 4,096 + 1,024 + 256 + 64 + 16 + 16 + 16 bytes, plus the header.
        Assert.Equal(80 + 5_488L, HumanTexFile.OutputBytesBound(64, 64));
        // Fits the second texture beside the first's output (4,176 bytes) and the lease's own small records, but not beside
        // the first's 16,464-byte copy as well.
        var budget = size + HumanTexFile.OutputBytesBound(64, 64) + (80 + 4_096) + 8 * 1024;
        var seen = new List<string>();
        var converter = new FakeConverter { OnStart = () => seen.AddRange(Directory.EnumerateFiles(convert, "in-*.tex", SearchOption.AllDirectories)) };

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter) with { BudgetBytes = budget }, CancellationToken.None);

        Assert.Null(result.Refusal);
        Assert.Equal(2, result.Converted);
        // At each start only that texture's own copy existed; afterwards only the outputs the import reads remain.
        Assert.Equal(new[] { "in-0.tex", "in-1.tex" }, seen.Select(Path.GetFileName));
        var lease = result.Lease!;
        Assert.Empty(Directory.EnumerateFiles(lease.Workspace, "in-*.tex"));
        // The two inputs differ only in format, so the fake's two
        // outputs have the same bytes, and the plan rightly holds one deduplicated blob. Both physical outputs were written.
        Assert.Equal(new[] { "out-0.tex", "out-1.tex" }, Directory.EnumerateFiles(lease.Workspace, "out-*.tex").Select(Path.GetFileName).Order(StringComparer.Ordinal));
        var planned = Assert.Single(result.Plan!.Files, file => file.Source.StartsWith(lease.Workspace, StringComparison.Ordinal));
        Assert.True(File.Exists(planned.Source));
        lease.Consumer.Dispose();
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public void TheDetailsAreBoundedAndPathFree()
    {
        var skipped = Enumerable.Range(0, HumanBc7Conversion.MaximumDetailLines + 8)
            .Select(index => new HumanBc7Skip($"t{index:D2}_base.tex", HumanBc7SkipKind.AlreadyCompressed, "already block-compressed (BC7)"))
            .Reverse().ToList();
        var result = new HumanBc7Result(null, null, 0, skipped.Count, null, Skipped: skipped);

        var details = HumanBc7Conversion.Details(result);

        Assert.Equal(HumanBc7Conversion.MaximumDetailLines + 1, details.Count);
        Assert.Equal("BC7 kept t00_base.tex: already block-compressed (BC7)", details[0]);
        Assert.Equal("BC7 kept 8 more texture(s), not listed", details[^1]);
        Assert.All(details, line => Assert.DoesNotContain('/', line));
        Assert.Empty(HumanBc7Conversion.Details(new HumanBc7Result(null, "refused", 0, 0, null)));
    }

    [Theory]
    [InlineData(96, 64, 7)]
    [InlineData(1000, 12, 3)]
    [InlineData(8192, 4, 1)]
    [InlineData(16384, 4, 1)]
    public void ABlockSizedOutputOfANewlyConvertedLayoutIsValidAndItsFlawsAreReported(int width, int height, int mips)
    {
        var source = HumanTexFile.ReadHeader(Tex(HumanTexFile.FormatB8G8R8A8, width, height, 1))!;
        var output = Tex(HumanTexFile.FormatBc7, width, height, mips);
        Assert.Null(HumanTexFile.OutputProblem(source, HumanTexFile.ReadHeader(output)!, output.LongLength));
        Assert.Equal("the file's length does not match its mips", HumanTexFile.OutputProblem(source, HumanTexFile.ReadHeader(output)!, output.LongLength + 16));
        var cube = (byte[])output.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(cube, HumanTexFile.TextureType2D | 0x2000000);
        Assert.Equal("not a plain 2D texture (a cube, volume, array or 1D texture)", HumanTexFile.OutputProblem(source, HumanTexFile.ReadHeader(cube)!, cube.LongLength));
    }

    [Fact]
    public async Task AnUnavailableConverterRefusesTheSaveWhenATextureIsEligible()
    {
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter { Refusal = "Penumbra is not loaded" }), CancellationToken.None);

        Assert.Equal("Penumbra is not loaded", result.Refusal);
        Assert.Null(result.Plan);
        Assert.False(Directory.Exists(convert));
        Assert.True(HumanBc7Gate.TryReserve());
    }

    [Fact]
    public async Task AConvertedTextureIsProtectedFromNativeCompletionUntilTheConsumerReleases()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var source = Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1));
        var original = File.ReadAllBytes(source);
        var plan = await Plan(Local(source, Base), Local(Write("top.mdl", Bytes(64)), Model));
        var sweeps = new List<HumanBc7SweepResult>();
        var converter = new FakeConverter();
        // As Penumbra's task completes (the output written, both holders still held): a sweep must not touch the output.
        converter.Completed += () => sweeps.Add(HumanBc7Workspaces.Sweep(convert, CatalogueId, Other));
        // After the native hold ended and the output was validated and hashed (the report after each file), before
        // the next file or the re-hash: the consumer alone holds the lease, and the same holds.
        var progress = new Inline(report =>
        {
            if (report.Completed == report.Total)
                sweeps.Add(HumanBc7Workspaces.Sweep(convert, CatalogueId, Other));
        });

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter, progress), CancellationToken.None);

        Assert.Null(result.Refusal);
        Assert.Equal((1, 1), (result.Converted, result.Kept));
        var lease = result.Lease!;
        // Before import: the consumer still holds the lease.
        sweeps.Add(HumanBc7Workspaces.Sweep(convert, CatalogueId, Other));
        Assert.Equal(3, sweeps.Count);
        Assert.All(sweeps, swept => Assert.Equal((0, 1), (swept.Deleted, swept.Held)));
        var output = result.Plan!.Files.Single(file => file.Source.StartsWith(lease.Workspace, StringComparison.Ordinal));
        Assert.True(File.Exists(output.Source));
        Assert.Equal(HumanTexFile.FormatBc7, HumanTexFile.ReadHeader(File.ReadAllBytes(output.Source))!.Format);
        Assert.Equal(output.Blob.Hash.Value, result.Plan.Paths.Single(path => path.GamePath == Base).Blob);
        Assert.Equal(result.Plan.Files.Sum(file => file.Blob.Size), result.Plan.Counts.Bytes);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(1, converter.Started);
        Assert.False(HumanBc7Gate.TryReserve());

        lease.Consumer.Dispose();

        Assert.True(lease.IsSettled);
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
        Assert.True(HumanBc7Gate.TryReserve());
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("fault")]
    [InlineData("null-task")]
    [InlineData("invalid-output")]
    [InlineData("no-output")]
    [InlineData("source-changed")]
    public async Task AFailedConversionRefusesTheSaveAndCleansUp(string failure)
    {
        var source = Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1));
        var plan = await Plan(Local(source, Base));
        var converter = new FakeConverter
        {
            Throw = failure == "throw",
            Fault = failure == "fault",
            NullTask = failure == "null-task",
            Output = failure switch
            {
                "invalid-output" => Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1),
                "no-output" => [],
                _ => null,
            },
            AfterConvert = failure == "source-changed" ? () => File.WriteAllBytes(source, Tex(HumanTexFile.FormatB8G8R8X8, 64, 64, 1)) : null,
        };

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter), CancellationToken.None);

        Assert.NotNull(result.Refusal);
        Assert.Null(result.Plan);
        Assert.Null(result.Lease);
        // A refusal is never a disguised skip, and nothing of the save's workspace stays behind.
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
        Assert.True(HumanBc7Gate.TryReserve());
    }

    [Fact]
    public async Task ACancelledSaveKeepsTheWorkspaceUntilPenumbrasTaskEndsAndImportsNothing()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base),
            Local(Write("ear.tex", Tex(HumanTexFile.FormatB8G8R8A8, 32, 32, 1)), Diffuse));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var converter = new FakeConverter { Pending = pending };
        using var cancel = new CancellationTokenSource();
        converter.OnStart = () => cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HumanBc7Conversion.ConvertAsync(plan, Context(converter), cancel.Token));

        // The consumer is gone; Penumbra's task still runs: kept, and the next file was never started.
        Assert.Equal(1, converter.Started);
        var swept = HumanBc7Workspaces.Sweep(convert, CatalogueId, Other);
        Assert.Equal((0, 1), (swept.Deleted, swept.Held));
        Assert.False(HumanBc7Gate.TryReserve());

        pending.SetResult();
        await converter.LastTask!;
        await WaitUntil(() => !Directory.EnumerateFileSystemEntries(convert).Any());

        // The late result was deleted with the workspace, never validated or imported, and the settled lease frees the gate
        // (its settlement runs on the task's continuation, so it is waited for).
        await WaitUntil(HumanBc7Gate.TryReserve);
    }

    [Fact]
    public async Task ASecondBc7SaveIsRefusedWhileTheFirstLeaseIsHeld()
    {
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var first = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()), CancellationToken.None);

        var second = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()), CancellationToken.None);

        Assert.Equal(HumanBc7Conversion.BusyRefusal, second.Refusal);
        first.Lease!.Consumer.Dispose();
        var third = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()), CancellationToken.None);
        Assert.Null(third.Refusal);
        third.Lease!.Consumer.Dispose();
    }

    [Fact]
    public async Task ALeaseThisProcessKeptFromAnEarlierLoadRefusesBc7()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (hold, _) = Leased(Id(15));
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()), CancellationToken.None);

        Assert.Equal(HumanBc7Conversion.ReloadRefusal, result.Refusal);
        hold.Dispose();
    }

    [Fact]
    public async Task TheBudgetIsCheckedBeforeTheNextCopyKeptWorkspacesIncluded()
    {
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        // A budget that fits one file's copy and output with 64 KiB to spare: enough with nothing kept...
        // Admission reserves this texture's own output bound, not a bound for the largest side.
        var budget = plan.Files.Single().Blob.Size + HumanTexFile.OutputBytesBound(64, 64) + 64 * 1024;
        var fits = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()) with { BudgetBytes = budget }, CancellationToken.None);
        Assert.Null(fits.Refusal);
        fits.Lease!.Consumer.Dispose();
        // ...but not with a kept (unproven, never deleted) workspace of 1 MiB beside it.
        var keptWorkspace = HumanBc7Workspaces.WorkspacePath(convert, Id(16));
        Directory.CreateDirectory(keptWorkspace);
        File.WriteAllBytes(Path.Combine(keptWorkspace, "in-0.tex"), new byte[1024 * 1024]);
        var full = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()) with { BudgetBytes = budget }, CancellationToken.None);
        // The refusal names the kept bytes and no longer promises a restart clears them.
        // (The kept bytes also count this save's own lock and owner record, which are removed after the refusal.)
        Assert.StartsWith($"the conversion workspace's budget ({budget} bytes) does not fit the next texture: ", full.Refusal, StringComparison.Ordinal);
        Assert.EndsWith("not proven RSC's own and never deleted automatically)", full.Refusal, StringComparison.Ordinal);
        Assert.Equal(1024 * 1024, HumanBc7Workspaces.BytesIn(convert));
        Directory.Delete(keptWorkspace, recursive: true);

        var result = await HumanBc7Conversion.ConvertAsync(plan,
            Context(new FakeConverter()) with { BudgetBytes = plan.Files.Single().Blob.Size + HumanTexFile.OutputBytesBound(64, 64) - 1 },
            CancellationToken.None);
        var noSpace = await HumanBc7Conversion.ConvertAsync(plan, Context(new FakeConverter()) with { FreeBytes = _ => 1 }, CancellationToken.None);

        Assert.StartsWith("the conversion workspace's budget (", result.Refusal, StringComparison.Ordinal);
        Assert.Equal("there is not enough free disk space for the conversion", noSpace.Refusal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public async Task AnUnloadBeforeTheLeaseIsAttachedKeepsTheReservationUntilTheLateLeaseHasSettled()
    {
        // A lease attached during unload still owns its reservation.
        // Keep the root protected until the save releases that lease.
        // The lease must skip conversion and finish cleanup before the reservation ends.
        var settled = 0;
        Assert.True(HumanBc7Gate.TryReserve());
        Assert.Equal(HumanBc7DetachResult.Reserving, HumanBc7Gate.DetachAtUnload());
        var keeper = HumanBc7Gate.UnloadKeeper;
        Assert.NotNull(keeper);
        var lease = NewLease(Id(17), _ => settled++, Keep);

        HumanBc7Gate.Attach(lease);

        Assert.False(lease.IsDetached);
        Assert.Null(lease.TryAddNative());
        Assert.False(keeper!.IsCompleted);
        lease.Consumer.Dispose();
        Assert.True(lease.IsSettled);
        Assert.Equal(1, settled);
        await keeper.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(HumanBc7Gate.UnloadKeeper);
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
        Assert.False(HumanBc7Gate.DetachedInThisProcess);
        Assert.False(HumanBc7Gate.TryReserve());
    }

    [Fact]
    public async Task ASaveWithoutBc7ProceedsWhileADetachedLeaseIsKept()
    {
        var lease = NewLease(Id(18), detacher: Keep);
        HumanBc7Gate.Attach(lease);
        Assert.Equal(HumanBc7DetachResult.Detached, HumanBc7Gate.DetachAtUnload());
        Assert.True(HumanBc7Gate.DetachedInThisProcess);
        var read = Read(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));

        var result = await HumanCatalogueCapture.CaptureAsync("Plain", new HumanCatalogueStore(catalogue),
            _ => Task.FromResult(new HumanCatalogueReadResult(read, null)), () => Now, CancellationToken.None);

        Assert.Null(result.Refusal);
        Assert.DoesNotContain(result.Lines, line => line.StartsWith("BC7", StringComparison.Ordinal));
        Assert.True(Directory.Exists(lease.Workspace));
        // Another root (as a later load would use): the process-wide record refuses BC7 first, before the gate or any folder work.
        var otherRoot = Path.Combine(root, "other-catalogue");
        Directory.CreateDirectory(otherRoot);
        var plan = await Plan(Local(Write("other.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var converter = new FakeConverter();
        var refused = await HumanBc7Conversion.ConvertAsync(plan, Context(converter) with { CatalogueRoot = otherRoot }, CancellationToken.None);
        Assert.Equal(HumanBc7Conversion.ReloadRefusal, refused.Refusal);
        Assert.Equal(0, converter.Started);
        Assert.False(Directory.Exists(HumanBc7Workspaces.Folder(otherRoot)));
    }

    [Fact]
    public void ALockHeldAtThePublicationBoundaryIsKept()
    {
        if (!OperatingSystem.IsWindows())
            return;
        // Right after create-new: the lock is held with no record and no folder yet.
        Directory.CreateDirectory(convert);
        var id = Id(19);
        var hold = FileStorageLocks.TryCreateNewShared(HumanBc7Workspaces.LockPath(convert, id))!;
        Assert.Equal(HumanBc7CleanupOutcome.Held, HumanBc7Workspaces.Cleanup(convert, id, CatalogueId));
        // The record written and the folder made, before owner.json is published: still held, still kept.
        Assert.True(HumanBc7Workspaces.WriteOwnership(hold,
            new HumanBc7Ownership(HumanBc7Ownership.CurrentFormat, id, CatalogueId, ThisProcess.Id, ThisProcess.StartTicksUtc)));
        Directory.CreateDirectory(HumanBc7Workspaces.WorkspacePath(convert, id));
        var swept = HumanBc7Workspaces.Sweep(convert, CatalogueId, Other);
        Assert.Equal((0, 1, 0), (swept.Deleted, swept.Held, swept.Unproven));
        Assert.True(Directory.Exists(HumanBc7Workspaces.WorkspacePath(convert, id)));
        hold.Dispose();
    }

    [Theory]
    [InlineData("nested-counted")]
    [InlineData("too-deep")]
    [InlineData("too-many")]
    [InlineData("free-unknown")]
    [InlineData("free-reader-missing")]
    [InlineData("free-reader-throws")]
    public async Task AnIncompleteAdmissionRefusesBeforeAnyCopyOrConversionAndChangesNothingKept(string kind)
    {
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        // Admission reserves this texture's own output bound, not a bound for the largest side.
        var budget = plan.Files.Single().Blob.Size + HumanTexFile.OutputBytesBound(64, 64) + 64 * 1024;
        // A kept workspace (no lock: never proven, never deleted) with content below its top level.
        var keptWorkspace = HumanBc7Workspaces.WorkspacePath(convert, Id(21));
        var nested = keptWorkspace;
        var depth = kind == "too-deep" ? HumanBc7Workspaces.MeasureDepth + 1 : 2;
        for (var level = 0; level < depth; level++)
            nested = Path.Combine(nested, "sub");
        Directory.CreateDirectory(nested);
        File.WriteAllBytes(Path.Combine(nested, "data.bin"), new byte[kind == "nested-counted" ? 1024 * 1024 : 16]);
        if (kind == "too-many")
        {
            for (var index = 0; index < HumanBc7Workspaces.MeasureEntries; index++)
                File.WriteAllBytes(Path.Combine(keptWorkspace, $"f{index}"), []);
        }
        var before = Snapshot();
        var converter = new FakeConverter();
        var context = (Context(converter) with { BudgetBytes = budget }) with
        {
            FreeBytes = kind switch
            {
                "free-unknown" => _ => null,
                "free-reader-missing" => null,
                "free-reader-throws" => _ => throw new IOException("no volume"),
                _ => _ => long.MaxValue,
            },
        };

        var result = await HumanBc7Conversion.ConvertAsync(plan, context, CancellationToken.None);

        var expected = kind switch
        {
            "nested-counted" => $"the conversion workspace's budget ({budget} bytes) does not fit the next texture: ",
            "too-deep" => "the conversion workspace could not be measured in full (the conversion folder is nested too deeply to measure)",
            "too-many" => "the conversion workspace could not be measured in full (the conversion folder holds too many entries to measure)",
            _ => HumanBc7Conversion.FreeSpaceUnknown,
        };
        Assert.StartsWith(expected, result.Refusal, StringComparison.Ordinal);
        // No converter call and no input copy: the refusal came first. The kept workspace is untouched, and the save's
        // own (empty) workspace and lock are gone.
        Assert.Equal(0, converter.Started);
        Assert.Equal(before, Snapshot());
        Assert.Equal(HumanBc7CleanupOutcome.Deleted, result.Cleanup);
        Assert.Contains(HumanBc7Conversion.Report(result), line => line.Contains("1 not proven RSC's own", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HumanBc7CleanupOutcome.Deleted, null)]
    [InlineData(HumanBc7CleanupOutcome.Held, "a later BC7 save removes them once released")]
    [InlineData(HumanBc7CleanupOutcome.Failed, "the next BC7 save tries again")]
    [InlineData(HumanBc7CleanupOutcome.Unproven, "never deleted automatically")]
    public void AnUnprovenWorkspaceIsNeverSaidToClearItself(HumanBc7CleanupOutcome outcome, string? promise)
    {
        // Only a held or failed cleanup is tried again.
        var line = HumanBc7Conversion.OwnCleanupLine(outcome);
        if (promise is null)
        {
            Assert.Null(line);
            return;
        }
        Assert.EndsWith(promise, line, StringComparison.Ordinal);
        if (outcome == HumanBc7CleanupOutcome.Unproven)
            Assert.DoesNotContain("again", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASaveUnloadedBeforeItsFirstConversionIsRefusedAndReportsItsFilesKeptUntilExit()
    {
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var converter = new FakeConverter();
        // Unload arrives while the save reports its first file, before the native hold is taken.
        var progress = new Inline(report =>
        {
            if (report.Completed == 0)
                Assert.Equal(HumanBc7DetachResult.Detached, HumanBc7Gate.DetachAtUnload());
        });

        var result = await HumanBc7Conversion.ConvertAsync(plan, Context(converter, progress) with { Detacher = Keep }, CancellationToken.None);

        Assert.Equal("the conversion was stopped", result.Refusal);
        Assert.Equal(0, converter.Started);
        Assert.True(result.KeptUntilExit);
        Assert.False(result.StillHeld);
        Assert.Contains(HumanBc7Conversion.Report(result), line => line.Contains("kept until the game exits", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASettlementClaimedBeforeUnloadKeepsTheRootUntilItsCleanupHasFinished()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (a, dataA) = RealSession("a");
        var source = new StorageSessionSource();
        source.MakeCurrent(a);
        using var claimed = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var context = SessionContext(a, new FakeConverter()) with
        {
            SettleStep = (_, step) =>
            {
                if (step != HumanBc7SettleStep.Claimed)
                    return;
                claimed.Set();
                Assert.True(resume.Wait(TimeSpan.FromSeconds(10)));
            },
        };
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var lease = (await HumanBc7Conversion.ConvertAsync(plan, context, CancellationToken.None)).Lease!;
        Assert.Equal(1, a.Uses);

        // The last holder releases on another thread; its settlement is claimed, then paused before Ready and cleanup.
        var releasing = Task.Run(() => lease.Consumer.Dispose());
        Assert.True(claimed.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(lease.IsSettling);
        Assert.False(lease.IsSettled);

        // Unload now: nothing is detached, and the real deferred release (with the gate's keeper, as the storage run passes it)
        // waits instead of closing the root hold under the settlement.
        Assert.Equal(HumanBc7DetachResult.Settling, HumanBc7Gate.DetachAtUnload());
        Assert.False(lease.IsDetached);
        Assert.False(HumanBc7Gate.DetachedInThisProcess);
        var keeper = HumanBc7Gate.UnloadKeeper;
        Assert.NotNull(keeper);
        Assert.True(StorageDeferredRelease.After([keeper], () => ReleaseSessions(source)));
        Assert.False(a.Disposed);
        Assert.False(RootFree(dataA));
        // A sweep meanwhile finds the lease's lock still held: it removes nothing.
        var swept = HumanBc7Workspaces.Sweep(HumanBc7Workspaces.Folder(a.CatalogueRoot), CatalogueId, Other);
        Assert.Equal((0, 1), (swept.Deleted, swept.Held));
        Assert.True(Directory.Exists(lease.Workspace));

        resume.Set();
        await releasing;
        await lease.Settlement;
        await WaitUntil(() => a.Disposed);

        // Settled once, under the protected root; only then were the holds released.
        Assert.Equal(HumanBc7CleanupOutcome.Deleted, lease.Outcome);
        Assert.Equal(HumanBc7DetachResult.Settled, lease.Detach());
        Assert.Empty(Directory.EnumerateFileSystemEntries(HumanBc7Workspaces.Folder(a.CatalogueRoot)));
        Assert.True(RootFree(dataA));
        Assert.Null(HumanBc7Gate.UnloadKeeper);
    }

    [Fact]
    public async Task AnUnloadBeforeTheClaimDetachesTheLeaseAndKeepsTheRealRootHoldPastSessionDisposal()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (a, dataA) = RealSession("a");
        var source = new StorageSessionSource();
        source.MakeCurrent(a);
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var context = SessionContext(a, new FakeConverter()) with { Detacher = Keep };
        var lease = (await HumanBc7Conversion.ConvertAsync(plan, context, CancellationToken.None)).Lease!;

        Assert.Equal(HumanBc7DetachResult.Detached, HumanBc7Gate.DetachAtUnload());
        Assert.Null(HumanBc7Gate.UnloadKeeper);
        Assert.False(StorageDeferredRelease.After([HumanBc7Gate.UnloadKeeper], () => ReleaseSessions(source)));
        lease.Consumer.Dispose();

        // The session is disposed, but its root hold was taken out and kept open (as until the game exits); nothing settled.
        Assert.True(a.Disposed);
        Assert.False(RootFree(dataA));
        Assert.False(lease.IsSettled);
        Assert.True(Directory.Exists(lease.Workspace));
        Assert.Equal(HumanBc7CleanupOutcome.Held, HumanBc7Workspaces.Cleanup(lease.ConvertFolder, lease.Id, CatalogueId));
    }

    [Fact]
    public async Task ARefusedConversionStaysBoundToRootAAfterASwitchToBAndBIsUntouched()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (a, dataA) = RealSession("a");
        var (b, dataB) = RealSession("b");
        var source = new StorageSessionSource();
        source.MakeCurrent(a);
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var converter = new FakeConverter { Pending = pending };
        using var cancel = new CancellationTokenSource();
        converter.OnStart = () => cancel.Cancel();

        // On A: the save is cancelled while Penumbra's task runs; the lease (and its use of A) stays.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HumanBc7Conversion.ConvertAsync(plan, SessionContext(a, converter), cancel.Token));
        Assert.Equal(1, a.Uses);

        // The switch makes B current; A drains, and the real sweep of the sessions keeps it while the lease uses it.
        source.MakeCurrent(b);
        Assert.Equal(0, source.Sweep(_ => false));
        Assert.False(a.Disposed);
        Assert.False(RootFree(dataA));
        // One BC7 save at a time in the process: a save on B is refused, and B's folder is never touched.
        var onB = await HumanBc7Conversion.ConvertAsync(plan, SessionContext(b, new FakeConverter()), CancellationToken.None);
        Assert.Equal(HumanBc7Conversion.BusyRefusal, onB.Refusal);
        Assert.False(Directory.Exists(HumanBc7Workspaces.Folder(b.CatalogueRoot)));

        // Penumbra's task ends: the lease settles against A's root, and only then is A released.
        pending.SetResult();
        await converter.LastTask!;
        await WaitUntil(() => a.Uses == 0);
        Assert.Empty(Directory.EnumerateFileSystemEntries(HumanBc7Workspaces.Folder(a.CatalogueRoot)));
        Assert.False(Directory.Exists(HumanBc7Workspaces.Folder(b.CatalogueRoot)));
        Assert.Equal(1, source.Sweep(_ => false));
        Assert.True(a.Disposed);
        Assert.True(RootFree(dataA));
        Assert.False(RootFree(dataB));
        ReleaseSessions(source);
        Assert.True(RootFree(dataB));
    }

    [Fact]
    public async Task ASweepThatWinsAfterTheLockClosesFinishesTheCleanupAndTheSettlementReportsItDone()
    {
        var sweeps = new List<HumanBc7SweepResult>();
        var context = Context(new FakeConverter()) with
        {
            SettleStep = (_, step) =>
            {
                if (step == HumanBc7SettleStep.LockClosed)
                    sweeps.Add(HumanBc7Workspaces.Sweep(convert, CatalogueId, Other));
            },
        };
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var lease = (await HumanBc7Conversion.ConvertAsync(plan, context, CancellationToken.None)).Lease!;

        lease.Consumer.Dispose();

        // Between the lock's close and the settlement's own cleanup, a sweep proves and removes the workspace; the settlement
        // then finds nothing left and reports it removed, not unproven. Exactly one removal.
        Assert.Equal((1, 0, 0), (Assert.Single(sweeps).Deleted, sweeps[0].Held, sweeps[0].Unproven));
        Assert.Equal(HumanBc7CleanupOutcome.Deleted, lease.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Theory]
    [InlineData(HumanBc7ConstructionStep.Reserved, null)]
    [InlineData(HumanBc7ConstructionStep.WorkspaceCreating, null)]
    [InlineData(HumanBc7ConstructionStep.BeforeAttach, null)]
    [InlineData(HumanBc7ConstructionStep.BeforeAttach, "not-cancelled")]
    [InlineData(HumanBc7ConstructionStep.Reserved, "convert-blocked")]
    [InlineData(HumanBc7ConstructionStep.WorkspaceCreating, "workspace-blocked")]
    public async Task AnUnloadDuringConstructionKeepsTheRealRootUntilTheReservationHasEnded(HumanBc7ConstructionStep pauseAt, string? failure)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (a, dataA) = RealSession("a");
        var source = new StorageSessionSource();
        source.MakeCurrent(a);
        var folder = HumanBc7Workspaces.Folder(a.CatalogueRoot);
        // "convert-blocked": a file stands where convert/ goes, so its creation throws and the save refuses before any lease.
        if (failure == "convert-blocked")
            File.WriteAllBytes(folder, [9]);
        string? blocker = null;
        using var paused = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var converter = new FakeConverter();
        var context = SessionContext(a, converter) with
        {
            ConstructionStep = step =>
            {
                if (step != pauseAt)
                    return;
                // "workspace-blocked": the lease's lock and session use are taken; its workspace's creation then throws.
                if (failure == "workspace-blocked")
                {
                    blocker = Path.Combine(folder, Path.GetFileNameWithoutExtension(Assert.Single(Directory.EnumerateFiles(folder, "*.lock"))));
                    File.WriteAllBytes(blocker, [9]);
                }
                paused.Set();
                Assert.True(resume.Wait(TimeSpan.FromSeconds(10)));
            },
        };
        var plan = await Plan(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        using var cancel = new CancellationTokenSource();
        var saving = Task.Run(() => HumanBc7Conversion.ConvertAsync(plan, context, cancel.Token));
        Assert.True(paused.Wait(TimeSpan.FromSeconds(10)));

        // Unload while the save is constructing (no lease attached yet): the save is cancelled, and the reservation is the
        // keeper; the real deferred release waits, so the session is not disposed and its root hold stays.
        // "not-cancelled": the unload alone (no cancellation) must stop the late lease before any copy or conversion.
        if (failure != "not-cancelled")
            cancel.Cancel();
        Assert.Equal(HumanBc7DetachResult.Reserving, HumanBc7Gate.DetachAtUnload());
        var keeper = HumanBc7Gate.UnloadKeeper;
        Assert.NotNull(keeper);
        Assert.True(StorageDeferredRelease.After([keeper], () => ReleaseSessions(source)));
        Assert.False(a.Disposed);
        Assert.False(RootFree(dataA));

        resume.Set();
        if (failure is null)
        {
            // The lease is attached after unload: no copy and no conversion start, and it settles (cleanup under the kept root).
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => saving);
        }
        else if (failure == "not-cancelled")
        {
            var stopped = await saving;
            Assert.Equal(HumanBc7Conversion.StoppedRefusal, stopped.Refusal);
            Assert.Null(stopped.Lease);
            Assert.Equal(HumanBc7CleanupOutcome.Deleted, stopped.Cleanup);
        }
        else
        {
            // The construction refusal ends the reservation: its protection does not leak, and nothing unproven is removed.
            var refused = await saving;
            Assert.Equal(failure == "convert-blocked" ? "the conversion workspace could not be used (IOException)"
                : "the conversion workspace could not be created", refused.Refusal);
            Assert.Null(refused.Lease);
            Assert.True(File.Exists(failure == "convert-blocked" ? folder : blocker));
        }
        await keeper!.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitUntil(() => a.Disposed);
        if (failure is null or "not-cancelled")
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        Assert.Equal(0, converter.Started);
        Assert.Equal(0, a.Uses);
        Assert.True(RootFree(dataA));
        Assert.Null(HumanBc7Gate.UnloadKeeper);
        Assert.False(HumanBc7Gate.DetachedInThisProcess);
        Assert.False(HumanBc7Gate.TryReserve());
    }

    [Fact]
    public async Task ASaveWithBc7ReportsWhatItsSweepKept()
    {
        // A folder with no lock is never proven RSC's own: kept, and reported in the save's lines (no path shown).
        Directory.CreateDirectory(convert);
        var unproven = HumanBc7Workspaces.WorkspacePath(convert, Id(20));
        Directory.CreateDirectory(unproven);
        File.WriteAllBytes(Path.Combine(unproven, "in-0.tex"), [1, 2, 3]);
        var read = Read(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", new HumanCatalogueStore(catalogue),
            _ => Task.FromResult(new HumanCatalogueReadResult(read, null)), () => Now, CancellationToken.None, bc7: Context(new FakeConverter()));

        Assert.Null(result.Refusal);
        var line = Assert.Single(result.Lines, text => text.StartsWith("BC7 workspace:", StringComparison.Ordinal));
        Assert.Contains("1 not proven RSC's own", line, StringComparison.Ordinal);
        Assert.DoesNotContain(root, line, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(unproven, "in-0.tex")));
        // A written entry's lines are all shown by its caller: no separate refusal lines.
        Assert.Empty(result.RefusalDiagnostics);
    }

    [Fact]
    public async Task ARefusedBc7SaveCarriesItsWorkspaceLinesForTheCallerToShowOnce()
    {
        // The plugin shows a refused save's BC7 workspace lines (RefusalDiagnostics) once.
        Directory.CreateDirectory(convert);
        var unproven = HumanBc7Workspaces.WorkspacePath(convert, Id(21));
        Directory.CreateDirectory(unproven);
        File.WriteAllBytes(Path.Combine(unproven, "in-0.tex"), [1, 2, 3]);
        var read = Read(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", new HumanCatalogueStore(catalogue),
            _ => Task.FromResult(new HumanCatalogueReadResult(read, null)), () => Now, CancellationToken.None,
            bc7: Context(new FakeConverter { Fault = true }));

        Assert.Null(result.Entry);
        Assert.StartsWith("BC7 conversion: Penumbra could not convert a texture", result.Refusal, StringComparison.Ordinal);
        // The sweep's finding, once; this save's own workspace was removed at once, so it adds no line. No path is shown.
        var line = Assert.Single(result.RefusalDiagnostics);
        Assert.StartsWith(HumanBc7Conversion.WorkspaceLinePrefix, line, StringComparison.Ordinal);
        Assert.Contains("1 not proven RSC's own", line, StringComparison.Ordinal);
        Assert.DoesNotContain(root, line, StringComparison.Ordinal);
        Assert.Equal(result.RefusalDiagnostics, result.Lines.Where(text => text.StartsWith("BC7 workspace:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ASaveWithBc7StoresTheConvertedTextureKeepsTheOriginalAndCleansUp()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var source = Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1));
        var original = File.ReadAllBytes(source);
        var read = Read(Local(source, Base), Local(Write("top.mdl", Bytes(64)), Model));
        var store = new HumanCatalogueStore(catalogue);
        var reads = 0;
        HumanBc7SweepResult? duringSecondRead = null;
        Task<HumanCatalogueReadResult> Reading(CancellationToken _)
        {
            // The second read runs after every import and before the entry write: the consumer still holds the lease.
            if (++reads == 2)
                duringSecondRead = HumanBc7Workspaces.Sweep(convert, CatalogueId, Other);
            return Task.FromResult(new HumanCatalogueReadResult(read, null));
        }

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, Reading, () => Now, CancellationToken.None,
            bc7: Context(new FakeConverter()));

        Assert.Null(result.Refusal);
        Assert.Equal((0, 1), (duringSecondRead!.Deleted, duringSecondRead.Held));
        var entry = result.Entry!;
        var stored = entry.Paths.Single(path => path.GamePath == Base).Blob!;
        Assert.NotEqual(Hash(original), stored);
        Assert.True(File.Exists(Path.Combine(catalogue, "blobs", stored + ".blob")));
        // The summary groups retained textures by reason and counts other files separately.
        Assert.Contains("BC7: 1 texture(s) converted; 0 texture(s) kept as they are (0 already compressed, 0 unsupported format or use, " +
            "0 invalid, 0 over a resource bound); 1 other file(s) unchanged", result.Lines);
        Assert.Empty(result.Bc7Details);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Empty(Directory.EnumerateFileSystemEntries(convert));
    }

    [Fact]
    public async Task ASaveWithBc7AndNothingEligibleStoresWhatASaveWithoutItStores()
    {
        // Uncompressed normal maps qualify for conversion. Use an index map to exercise the skipped path.
        var read = Read(Local(Write("top.mdl", Bytes(64)), Model), Local(Write("id.tex", Tex(HumanTexFile.FormatB8G8R8A8, 16, 16, 1)), IndexMap));
        var converter = new FakeConverter();

        var with = await HumanCatalogueCapture.CaptureAsync("With", new HumanCatalogueStore(catalogue), _ => Task.FromResult(new HumanCatalogueReadResult(read, null)),
            () => Now, CancellationToken.None, bc7: Context(converter));
        var without = await HumanCatalogueCapture.CaptureAsync("Without", new HumanCatalogueStore(catalogue),
            _ => Task.FromResult(new HumanCatalogueReadResult(read, null)), () => Now, CancellationToken.None);

        Assert.Equal(0, converter.Asked + converter.Started);
        Assert.Equal(without.Entry!.Paths, with.Entry!.Paths);
        Assert.Equal(without.Entry.Blobs, with.Entry.Blobs);
        Assert.Equal(without.Entry.Counts, with.Entry.Counts);
        Assert.Contains(with.Lines, line => line.StartsWith("BC7: 0 texture(s) converted; 1 texture(s) kept as they are (0 already compressed, 1 unsupported", StringComparison.Ordinal));
        Assert.Equal(new[] { "BC7 kept v01_c0101e0001_top_id.tex: " + HumanBc7Eligibility.IndexMap }, with.Bc7Details);
        Assert.Empty(without.Bc7Details);
    }

    [Fact]
    public async Task ARefusedConversionWritesNoEntry()
    {
        var read = Read(Local(Write("base.tex", Tex(HumanTexFile.FormatB8G8R8A8, 64, 64, 1)), Base));
        var store = new HumanCatalogueStore(catalogue);

        var result = await HumanCatalogueCapture.CaptureAsync("Rsc One", store, _ => Task.FromResult(new HumanCatalogueReadResult(read, null)),
            () => Now, CancellationToken.None, bc7: Context(new FakeConverter { Fault = true }));

        Assert.StartsWith("BC7 conversion: Penumbra could not convert a texture", result.Refusal, StringComparison.Ordinal);
        Assert.Null(result.Entry);
        Assert.False(store.HasLabel("Rsc One"));
    }

    [Theory]
    [InlineData("capture Rsc One bc7+ current-customize+", true, "Rsc One", true)]
    [InlineData("capture Rsc One current-customize+", true, "Rsc One", false)]
    [InlineData("capture Rsc One bc7+", true, "Rsc One", true)]
    public void TheSaveStepCarriesTheBc7Option(string step, bool parsed, string label, bool bc7)
    {
        Assert.Equal(parsed, HumanCatalogueCaptureCommand.TryParse(step, out var foundLabel, out HumanCatalogueProfileMode _, out var foundBc7));
        Assert.Equal((label, bc7), (foundLabel, foundBc7));
        // The older parse never takes a BC7 step as a plain capture.
        Assert.Equal(!bc7, HumanCatalogueCaptureCommand.TryParse(step, out _, out HumanCatalogueProfileMode _));
    }

    private static readonly HumanCatalogueProcess Other = new(ThisProcess.Id + 7, 1);

    private static string Id(int n) => n.ToString("x32");

    /// <summary>
    /// A real storage session for a data root under this test's folder: its catalogue, cache and transfer client, and a real
    /// shared <c>rsc-root.lock</c> hold taken through <see cref="FileStorageLocks.TryRoot"/>.
    /// </summary>
    private (StorageSession Session, string Data) RealSession(string name)
    {
        var data = Path.Combine(root, "roots", name);
        var catalogueRoot = Path.Combine(data, StorageLayout.CatalogueFolder);
        Directory.CreateDirectory(catalogueRoot);
        var hold = Locks().TryRoot(data, exclusive: false);
        Assert.NotNull(hold);
        var cache = new AppearanceBlobCache(Path.Combine(data, StorageLayout.CacheFolder), AppearanceBlobCache.DefaultLimitBytes, AppearanceCacheMode.Managed);
        var transfer = new AppearanceTransferClient(() => throw new InvalidOperationException("no server in this test"), cache);
        var commit = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, 1, data, CatalogueId);
        return (new StorageSession(commit, catalogueRoot, StorageRootMode.Managed, owned: true, cache, transfer, StorageSessionRefusals.None, hold), data);
    }

    private FileStorageLocks Locks() => new(new StorageLayout(Path.Combine(root, "config")));

    /// <summary>True when the root's lock can be taken exclusively now (no session or kept handle holds it); released at once.</summary>
    private bool RootFree(string data)
    {
        using var exclusive = Locks().TryRoot(data, exclusive: true);
        return exclusive is not null;
    }

    /// <summary>The session part of the storage run's final release (ReleaseHolds): every session closed and disposed.</summary>
    private static void ReleaseSessions(StorageSessionSource source)
    {
        foreach (var session in source.Close())
            session.Dispose();
    }

    private HumanBc7Context SessionContext(StorageSession session, IHumanTextureConverter converter) =>
        Context(converter) with { Session = session, CatalogueRoot = session.CatalogueRoot };

    /// <summary>A detacher that keeps the handle open until the test ends (as the game's exit would).</summary>
    private bool Keep(FileStream stream)
    {
        kept.Add(stream);
        return true;
    }

    /// <summary>A test context: no session, and an explicit free-space reading (a production reading that is unknown refuses).</summary>
    private HumanBc7Context Context(IHumanTextureConverter converter, IProgress<HumanBc7Progress>? progress = null) =>
        new(converter, null, catalogue, CatalogueId, ThisProcess, _ => true, progress, FreeBytes: _ => long.MaxValue);

    /// <summary>A lease lock created and held shared, with its record, and a published workspace holding one input.</summary>
    private (StorageLockHold Hold, string Id) Leased(string id, HumanCatalogueProcess? process = null)
    {
        Directory.CreateDirectory(convert);
        var owner = process ?? ThisProcess;
        var hold = FileStorageLocks.TryCreateNewShared(HumanBc7Workspaces.LockPath(convert, id))!;
        Assert.True(HumanBc7Workspaces.WriteOwnership(hold,
            new HumanBc7Ownership(HumanBc7Ownership.CurrentFormat, id, CatalogueId, owner.Id, owner.StartTicksUtc)));
        var workspace = HumanBc7Workspaces.WorkspacePath(convert, id);
        Directory.CreateDirectory(workspace);
        File.WriteAllBytes(HumanBc7Workspaces.InputPath(workspace, 0), [1, 2, 3]);
        HumanBc7Workspaces.WriteOwnerState(workspace, Owner(id, "Converting", owner));
        return (hold, id);
    }

    private HumanBc7Lease NewLease(string id, Action<HumanBc7Lease>? settled = null, Func<FileStream, bool>? detacher = null)
    {
        var (hold, _) = Leased(id);
        return new HumanBc7Lease(hold, null, convert,
            new HumanBc7Ownership(HumanBc7Ownership.CurrentFormat, id, CatalogueId, ThisProcess.Id, ThisProcess.StartTicksUtc),
            detacher ?? (_ => true), settled ?? (_ => { }));
    }

    private static HumanBc7OwnerState Owner(string id, string state, HumanCatalogueProcess? process = null)
    {
        var owner = process ?? ThisProcess;
        return new HumanBc7OwnerState(HumanBc7OwnerState.CurrentFormat, id, CatalogueId, owner.Id, owner.StartTicksUtc, state);
    }

    private string Snapshot() =>
        string.Join("|", Directory.EnumerateFileSystemEntries(convert, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => File.Exists(path) ? $"{path}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}" : path));

    private async Task<HumanCataloguePlan> Plan(params AppearanceResourceEntry[] entries)
    {
        var (plan, refusal) = await HumanCataloguePlanner.PlanAsync(Read(entries), CancellationToken.None);
        Assert.Null(refusal);
        return plan!;
    }

    private HumanCatalogueRead Read(params AppearanceResourceEntry[] entries) =>
        new(mods, entries, Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic glamourer state")),
            CustomizeReferences.For(CustomizeReferences.TestPlayer()), "synthetic-manipulations", new AppearanceCharacterRace(1, 1, 0), 1, [],
            Versions, "0:1:2");

    private static AppearanceResourceEntry Local(string file, params string[] gamePaths) => new(file, gamePaths);

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(mods, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Bytes(int length) => Enumerable.Range(0, length).Select(index => (byte)(index * 7 + 3)).ToArray();

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>A structurally valid texture: an 80-byte 2D header, mips laid out one after another, a recognizable payload.</summary>
    internal static byte[] Tex(uint format, int width, int height, int mips)
    {
        var offsets = new List<uint>();
        long size = 80;
        for (var level = 0; level < mips; level++)
        {
            offsets.Add((uint)size);
            size += HumanTexFile.LevelBytes(format == 0x6230 || format == 0x3420 ? HumanTexFile.FormatBc7 : format,
                Math.Max(1, width >> level), Math.Max(1, height >> level)) ?? 16;
        }
        var bytes = new byte[size];
        Header(HumanTexFile.TextureType2D, format, width, height, 1, mips, 0, [0, (uint)Math.Min(1, mips - 1), (uint)Math.Min(2, mips - 1)],
            offsets.ToArray()).CopyTo(bytes, 0);
        for (var index = 80; index < bytes.Length; index++)
            bytes[index] = (byte)(index * 31 + format);
        return bytes;
    }

    private static byte[] Header(uint attributes, uint format, int width, int height, int depth, int mips, int arraySize, uint[] lods, uint[] surfaces)
    {
        var bytes = new byte[80];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, attributes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), format);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), (ushort)depth);
        bytes[14] = (byte)mips;
        bytes[15] = (byte)arraySize;
        for (var i = 0; i < 3; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16 + 4 * i), lods[i]);
        for (var i = 0; i < surfaces.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28 + 4 * i), surfaces[i]);
        return bytes;
    }

    /// <summary>Waits up to about five seconds; <paramref name="condition"/> is evaluated until it first holds, never after.</summary>
    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (condition())
                return;
            await Task.Delay(10);
        }
        Assert.Fail("the condition did not hold in time");
    }

    /// <summary>Reports synchronously, on the converting thread.</summary>
    private sealed class Inline(Action<HumanBc7Progress> report) : IProgress<HumanBc7Progress>
    {
        public void Report(HumanBc7Progress value) => report(value);
    }

    /// <summary>
    /// The fake converter: writes a valid BC7 texture of the input's size (or
    /// <see cref="Output"/>) to the separate output path. It can refuse,
    /// throw, fault, return no task, stay pending, or change a file after converting.
    /// </summary>
    private sealed class FakeConverter : IHumanTextureConverter
    {
        public string? Refusal { get; init; }
        public bool Throw { get; init; }
        public bool Fault { get; init; }
        public bool NullTask { get; init; }
        public byte[]? Output { get; init; }
        public Action? AfterConvert { get; init; }
        public TaskCompletionSource? Pending { get; init; }
        public Action? OnStart { get; set; }
        public int Asked { get; private set; }
        public int Started { get; private set; }
        public Task? LastTask { get; private set; }

        /// <summary>Runs when a conversion's task completes, before the save's own continuation resumes it.</summary>
        public event Action? Completed;

        public string? Unavailable()
        {
            Asked++;
            return Refusal;
        }

        public Task Start(string inputFile, string outputFile)
        {
            Started++;
            Assert.NotEqual(inputFile, outputFile);
            OnStart?.Invoke();
            if (Throw)
                throw new InvalidOperationException("a path C:/x");
            if (NullTask)
                return null!;
            if (Fault)
                return LastTask = Task.FromException(new IOException("a path C:/x"));
            var input = HumanTexFile.ReadHeader(File.ReadAllBytes(inputFile))!;
            Task task = Pending is { } pending ? pending.Task : Task.CompletedTask;
            LastTask = task.ContinueWith(_ =>
            {
                if (Output is not { Length: 0 })
                    File.WriteAllBytes(outputFile, Output ?? Tex(HumanTexFile.FormatBc7, input.Width, input.Height, input.MipCount));
                AfterConvert?.Invoke();
                Completed?.Invoke();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return LastTask;
        }
    }

    [Fact]
    public async Task UnloadSealsCurrentAndDrainingRootsAfterOutstandingSwitch()
    {
        var source = new StorageSessionSource();
        var (old, oldRoot) = RealSession("ordinary-old");
        var (next, nextRoot) = RealSession("ordinary-new");
        source.MakeCurrent(old);
        using var first = source.Capture()!;
        var switching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain = source.DrainForUnloadAsync(switching.Task);
        Assert.False(drain.IsCompleted);
        source.MakeCurrent(next);
        using var last = source.Capture()!;
        switching.SetResult();
        first.Dispose();
        Assert.False(drain.IsCompleted);
        Assert.False(RootFree(oldRoot));
        Assert.False(RootFree(nextRoot));
        last.Dispose();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(source.Capture());
        Assert.Null(old.TryUse());
        ReleaseSessions(source);
        Assert.True(RootFree(oldRoot));
        Assert.True(RootFree(nextRoot));
    }

    [Fact]
    public async Task PermanentCloseRejectsWaitingAndFutureOperationsButDrainsActiveWork()
    {
        var gate = new StorageOperations();
        using var active = gate.TryEnter()!;
        using var latch = gate.TryLatch()!;
        var queued = gate.EnterAsync();
        var drain = gate.CloseAdmission();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(drain.IsCompleted);
        latch.Dispose();
        Assert.Null(gate.TryEnter());
        active.Dispose();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(gate.TryEnter());
    }
}
