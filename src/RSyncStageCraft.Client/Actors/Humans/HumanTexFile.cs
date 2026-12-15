using System.Buffers.Binary;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// The game's <c>.tex</c> header, as Lumina 8.0.1 documents it
/// (<c>Lumina.Data.Files.TexFile.TexHeader</c>), read from its 80 bytes. Only
/// the fields BC7 at save needs are kept. Memory only.
/// </summary>
/// <param name="Attributes">The type flags (<c>TexHeader.Type</c>).</param>
/// <param name="Format">The texture format code.</param>
/// <param name="MipCount">The low 7 bits of the mip byte (<c>TexHeader.MipCount</c>); the top bit is Lumina's <c>MipUnknownFlag</c>, not a count.</param>
/// <param name="ArraySize">Lumina: set to 0 unless the type is a 2D array.</param>
/// <param name="LodIndices">The three LoD entries: mip <b>indices</b>, not byte offsets (Lumina).</param>
/// <param name="SurfaceOffsets">The thirteen byte offsets of the mips from the file's start; 0 where no mip exists.</param>
public sealed record HumanTexHeader(
    uint Attributes,
    uint Format,
    int Width,
    int Height,
    int Depth,
    int MipCount,
    bool MipUnknownFlag,
    int ArraySize,
    IReadOnlyList<uint> LodIndices,
    IReadOnlyList<uint> SurfaceOffsets);

/// <summary>
/// Why a texture is kept as it is. The groups are reported as counts,
/// with each texture's own reason in the details.
/// </summary>
public enum HumanBc7SkipKind
{
    /// <summary>Already block-compressed (BC1 to BC7, BC4 and BC6H included): never converted again.</summary>
    AlreadyCompressed,

    /// <summary>A format, layout or use this revision does not convert to BC7 (an index map, a float or 8-bit format, a cube...).</summary>
    Unsupported,

    /// <summary>A malformed texture: its header, mips or length do not agree.</summary>
    Invalid,

    /// <summary>Over a stated resource bound (a side above <see cref="HumanTexFile.MaximumSide"/>).</summary>
    ResourceBound,
}

/// <summary>A kept texture's group and its own reason (path-free: the game path's file name only).</summary>
public sealed record HumanBc7Skip(string Name, HumanBc7SkipKind Kind, string Reason);

/// <summary>
/// Apply the same TEX header checks to the source and to Penumbra's BC7
/// output, with separate rules for each structure. Format
/// codes and attribute bits are Lumina 8.0.1's (<c>TexFile.TextureFormat</c>,
/// <c>TexFile.Attribute</c>, read from its metadata). A source that fails a
/// rule is kept as it is, with its reason; an output that fails one refuses
/// the save.
/// </summary>
public static class HumanTexFile
{
    public const int HeaderBytes = 80;

    /// <summary>Lumina <c>TextureFormat.L8</c>: one byte per pixel.</summary>
    public const uint FormatL8 = 0x1130;

    /// <summary>Lumina <c>TextureFormat.A8</c>: one byte per pixel.</summary>
    public const uint FormatA8 = 0x1131;

    /// <summary>Lumina <c>TextureFormat.B4G4R4A4</c> (also named R4G4B4A4): 16-bit colour.</summary>
    public const uint FormatB4G4R4A4 = 0x1440;

    /// <summary>Lumina <c>TextureFormat.B5G5R5A1</c> (also named R5G5B5A1): 16-bit colour.</summary>
    public const uint FormatB5G5R5A1 = 0x1441;

    /// <summary>Lumina <c>TextureFormat.B8G8R8A8</c> (also named A8R8G8B8).</summary>
    public const uint FormatB8G8R8A8 = 0x1450;

    /// <summary>Lumina <c>TextureFormat.B8G8R8X8</c> (also named R8G8B8X8).</summary>
    public const uint FormatB8G8R8X8 = 0x1451;

    /// <summary>Lumina <c>TextureFormat.BC7</c>.</summary>
    public const uint FormatBc7 = 0x6432;

    /// <summary>Lumina <c>TextureFormat.TypeMask</c>: the format code's type nibble.</summary>
    public const uint FormatTypeMask = 0xf000;

    /// <summary>Lumina <c>TextureFormat.TypeFloat</c> (R32F, R16G16F, R32G32F, R16G16B16A16F, R32G32B32A32F).</summary>
    public const uint FormatTypeFloat = 0x2000;

    /// <summary>Lumina <c>TextureFormat.TypeBc123</c> (BC1, BC2, BC3; also named DXT1, DXT3, DXT5).</summary>
    public const uint FormatTypeBc123 = 0x3000;

    /// <summary>Lumina <c>TextureFormat.TypeBc57</c> (BC4, BC5, BC6H, BC7; BC5 is also named ATI2).</summary>
    public const uint FormatTypeBc57 = 0x6000;

    /// <summary>Lumina <c>Attribute.TextureType2D</c>.</summary>
    public const uint TextureType2D = 0x800000;

    /// <summary>Lumina <c>Attribute.TextureTypeMask</c> (1D, 2D, 3D, cube and 2D array).</summary>
    public const uint TextureTypeMask = 0x13c00000;

    /// <summary>Lumina: at most 13 mips (the length of the surface offset table).</summary>
    public const int MaximumMips = 13;

    /// <summary>
    /// Direct3D 11 limits each side to 16,384 pixels at feature level 11
    /// (<c>D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION</c>). Conversion preserves both dimensions.
    /// The byte limits are checked separately. Each source must fit within
    /// <see cref="MaximumSourceBytes"/> (256 MiB). Each working copy and its
    /// <see cref="OutputBytesBound"/> must fit together in the 512 MiB workspace.
    /// Admission therefore depends on the actual texture dimensions.
    /// </summary>
    public const int MaximumSide = 16384;

    /// <summary>A BC7 block's side: the top level of a block-compressed texture is a whole number of 4 x 4 blocks.</summary>
    public const int BlockSide = 4;

    private const int LodCount = 3;
    private const int SurfaceCount = 13;
    private const byte MipFlag = 0x80;

    /// <summary>The header of <paramref name="bytes"/> (at least <see cref="HeaderBytes"/>), or null when too short.</summary>
    public static HumanTexHeader? ReadHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderBytes)
            return null;
        var mips = bytes[14];
        var lods = new uint[LodCount];
        for (var i = 0; i < LodCount; i++)
            lods[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(16 + 4 * i)..]);
        var surfaces = new uint[SurfaceCount];
        for (var i = 0; i < SurfaceCount; i++)
            surfaces[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(28 + 4 * i)..]);
        return new HumanTexHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(bytes),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[10..]),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[12..]),
            mips & ~MipFlag,
            (mips & MipFlag) != 0,
            bytes[15],
            lods,
            surfaces);
    }

    /// <summary>One mip level's exact size in <paramref name="format"/>, or null for a format this check does not size.</summary>
    public static long? LevelBytes(uint format, int width, int height)
    {
        if (width < 1 || height < 1)
            return null;
        return format switch
        {
            FormatB8G8R8A8 or FormatB8G8R8X8 => 4L * width * height,
            FormatBc7 => 16L * ((width + 3) / 4) * ((height + 3) / 4),
            _ => null,
        };
    }

    /// <summary>True for every block-compressed format: Lumina's BC1-3 and BC4-7 types (BC4 and BC6H included).</summary>
    public static bool IsBlockCompressed(uint format) => (format & FormatTypeMask) is FormatTypeBc123 or FormatTypeBc57;

    /// <summary>
    /// Null when <paramref name="header"/> describes a source BC7 converts, <paramref name="fileLength"/> bytes long;
    /// otherwise its group and reason. The format decides first (so a compressed texture is always "already compressed"),
    /// then the layout, then the structure.
    /// </summary>
    public static (HumanBc7SkipKind Kind, string Reason)? Classify(HumanTexHeader header, long fileLength)
    {
        ArgumentNullException.ThrowIfNull(header);
        if (IsBlockCompressed(header.Format))
            return (HumanBc7SkipKind.AlreadyCompressed, $"already block-compressed ({FormatName(header.Format)})");
        if (header.Format is not (FormatB8G8R8A8 or FormatB8G8R8X8))
            return (HumanBc7SkipKind.Unsupported, FormatReason(header.Format));
        if (fileLength < HeaderBytes)
            return (HumanBc7SkipKind.Invalid, "the file is shorter than a texture header");
        if (Layout(header) is { } layout)
            return layout;
        return Structure(header, fileLength, header.Format) is { } problem ? (HumanBc7SkipKind.Invalid, problem) : null;
    }

    /// <summary>The reason alone (null when the source is converted): see <see cref="Classify"/>.</summary>
    public static string? SourceProblem(HumanTexHeader header, long fileLength) => Classify(header, fileLength)?.Reason;

    /// <summary>
    /// Null when <paramref name="output"/> is a valid BC7 conversion of
    /// <paramref name="source"/>, <paramref name="fileLength"/> bytes long;
    /// otherwise why not. The mip count is the one actually written, within bounds.
    /// </summary>
    public static string? OutputProblem(HumanTexHeader source, HumanTexHeader output, long fileLength)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(output);
        if (output.Format != FormatBc7)
            return "the converted texture is not BC7";
        if (output.Width != source.Width || output.Height != source.Height)
            return "the converted texture's size differs from the original's";
        if (fileLength < HeaderBytes)
            return "the file is shorter than a texture header";
        if (Layout(output) is { } layout)
            return layout.Reason;
        return Structure(output, fileLength, FormatBc7);
    }

    /// <summary>The kinds of texture and sizes BC7 converts: plain 2D, with sides in whole 4 x 4 blocks, up to <see cref="MaximumSide"/>.</summary>
    private static (HumanBc7SkipKind Kind, string Reason)? Layout(HumanTexHeader header)
    {
        // Lumina: depth is 1 unless 3D, array size 0 unless a 2D array. 0 and 1 are both accepted for each, as writers differ.
        if ((header.Attributes & TextureTypeMask) != TextureType2D || header.Depth > 1 || header.ArraySize > 1)
            return (HumanBc7SkipKind.Unsupported, "not a plain 2D texture (a cube, volume, array or 1D texture)");
        if (header.Width < 1 || header.Height < 1)
            return (HumanBc7SkipKind.Invalid, "a side is zero");
        if (header.Width > MaximumSide || header.Height > MaximumSide)
            return (HumanBc7SkipKind.ResourceBound, $"a side is larger than {MaximumSide} pixels, Direct3D 11's largest texture");
        if (header.Width % BlockSide != 0 || header.Height % BlockSide != 0)
            return (HumanBc7SkipKind.Unsupported, $"its sides are not whole {BlockSide} x {BlockSide} blocks, which a BC7 texture's top level needs");
        return null;
    }

    /// <summary>The structure rules shared by sources and outputs (after <see cref="Layout"/>): mips, levels of detail and length.</summary>
    private static string? Structure(HumanTexHeader header, long fileLength, uint format)
    {
        var largestMips = MipLimit(Math.Max(header.Width, header.Height));
        if (header.MipCount < 1 || header.MipCount > largestMips)
            return "its mip count is out of range";
        foreach (var lod in header.LodIndices)
        {
            if (lod >= header.MipCount)
                return "a level-of-detail entry names a mip that does not exist";
        }
        long expected = HeaderBytes;
        for (var level = 0; level < SurfaceCount; level++)
        {
            var offset = header.SurfaceOffsets[level];
            if (level >= header.MipCount)
            {
                if (offset != 0)
                    return "an unused mip offset is not zero";
                continue;
            }
            if (offset != expected)
                return "the mips are not laid out one after another from the header";
            var size = LevelBytes(format, Math.Max(1, header.Width >> level), Math.Max(1, header.Height >> level))!.Value;
            expected += size;
        }
        return fileLength == expected ? null : "the file's length does not match its mips";
    }

    /// <summary>The kept reason for a format that is neither block-compressed nor 32-bit colour.</summary>
    private static string FormatReason(uint format) => format switch
    {
        FormatL8 or FormatA8 => $"one byte per pixel already ({FormatName(format)}), so BC7 would not make it smaller",
        FormatB4G4R4A4 or FormatB5G5R5A1 => $"16-bit colour ({FormatName(format)}), which this revision does not convert",
        _ when (format & FormatTypeMask) == FormatTypeFloat =>
            $"a floating-point format ({FormatName(format)}) for high-range or data values, which BC7 cannot hold; it would need a different target",
        _ => $"a format this revision does not convert ({FormatName(format)})",
    };

    /// <summary>Lumina's name for <paramref name="format"/>, or its code.</summary>
    public static string FormatName(uint format) => format switch
    {
        FormatL8 => "L8",
        FormatA8 => "A8",
        FormatB4G4R4A4 => "B4G4R4A4",
        FormatB5G5R5A1 => "B5G5R5A1",
        FormatB8G8R8A8 => "B8G8R8A8",
        FormatB8G8R8X8 => "B8G8R8X8",
        0x2150 => "R32F",
        0x2250 => "R16G16F",
        0x2260 => "R32G32F",
        0x2460 => "R16G16B16A16F",
        0x2470 => "R32G32B32A32F",
        0x3420 => "BC1",
        0x3430 => "BC2",
        0x3431 => "BC3",
        0x6120 => "BC4",
        0x6230 => "BC5",
        0x6330 => "BC6H",
        FormatBc7 => "BC7",
        _ => $"0x{format:x4}",
    };

    /// <summary>floor(log2(<paramref name="largest"/>)) + 1, capped at the table's 13 entries.</summary>
    private static int MipLimit(int largest)
    {
        var count = 1;
        while (largest > 1)
        {
            largest >>= 1;
            count++;
        }
        return Math.Min(count, MaximumMips);
    }

    /// <summary>
    /// A source file can use at most 256 MiB. For a 32-bit source, that limit applies before the side
    /// bound does (a 16384 x 4092 top level alone is just under 256 MiB), so any source within the size limit, with its output bound,
    /// fits the 512 MiB conversion budget on its own.
    /// </summary>
    public static long MaximumSourceBytes => AppearanceLimits.MaximumBlobBytes;

    /// <summary>
    /// The largest valid BC7 output of a <paramref name="width"/> x <paramref name="height"/> texture, with the
    /// longest mip chain <see cref="OutputProblem"/> accepts, plus the header. An output that passes validation is never
    /// longer, so a save's admission reserves this for each texture, not a bound for the largest side.
    /// </summary>
    public static long OutputBytesBound(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        long total = HeaderBytes;
        var mips = MipLimit(Math.Max(width, height));
        for (var level = 0; level < mips; level++)
            total += LevelBytes(FormatBc7, Math.Max(1, width >> level), Math.Max(1, height >> level))!.Value;
        return total;
    }
}
