#nullable enable
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The 256 MiB file limit does not raise metadata limits. Validate the 64 MiB bound in formats 1 and 2 and
/// the separate format 3 bounds using synthetic hashes and paths.
/// </summary>
public sealed class AppearanceP256LimitTests
{
    private const long Mib = 1024L * 1024;
    private static readonly RscUserId Owner = new("alice");
    private const string Top = "chara/equipment/e0001/model/c0101e0001_top.mdl";
    private const string BaseSklb = "chara/human/c1801/skeleton/base/b0001/skl_c1801b0001.sklb";
    private const string Deformer = SkeletonResourcePaths.DeformerGamePath;
    private const ushort Viera = 1801;

    private static AppearanceBlobRef Blob(string content, long size) =>
        new(ContentHash.Of(Encoding.UTF8.GetBytes(content)), size);

    private static AppearanceFileEntry[] GroupFiles() =>
        [new(Top, Blob("top", 2048)), new(BaseSklb, Blob("base", 48)), new(Deformer, Blob("pbd", 88))];

    [Fact]
    public void TheLimitsHaveTheirP256Values()
    {
        Assert.Equal(268_435_456L, AppearanceLimits.MaximumBlobBytes);
        Assert.Equal(256 * Mib, AppearanceLimits.MaximumBlobBytes);
        Assert.Equal(268_435_512L, AppearanceBlobEnvelopeHeader.MaximumEnvelopeBytes);
        Assert.Equal(67_108_864L, AppearanceLimits.MaximumLegacyMemberBytes);
        // Bundle, file count and manifest limits are independent of the per-blob limit.
        Assert.Equal(1_073_741_824L, AppearanceLimits.MaximumBundleBytes);
        Assert.Equal(4096, AppearanceLimits.MaximumFiles);
        Assert.Equal(2 * 1024 * 1024, AppearanceLimits.MaximumManifestBytes);
        Assert.Equal(1 * Mib, AppearanceLimits.MaximumHumanGlamourerBytes);
        Assert.Equal(8 * Mib, AppearanceLimits.MaximumHumanPenumbraMetaBytes);
        Assert.Equal(256L * 1024, AppearanceLimits.MaximumHumanCustomizePlusBytes);
        Assert.Equal(256L * 1024, AppearanceLimits.MaximumHumanFactsBytes);
        Assert.Equal(8 * Mib, AppearanceLimits.MaximumHumanGlamourerReferenceBytes);
    }

    [Fact]
    public void ABlobOfExactlyTheLimitIsValidAndOneByteMoreIsNot()
    {
        Assert.True(Blob("x", AppearanceLimits.MaximumBlobBytes).IsValid);
        Assert.False(Blob("x", AppearanceLimits.MaximumBlobBytes + 1).IsValid);
        Assert.True(new AppearanceFileEntry(Top, Blob("x", AppearanceLimits.MaximumBlobBytes)).IsValid);
        Assert.False(new AppearanceFileEntry(Top, Blob("x", AppearanceLimits.MaximumBlobBytes + 1)).IsValid);
    }

    [Theory]
    [InlineData(AppearanceBlobCodec.Raw)]
    [InlineData(AppearanceBlobCodec.Brotli)]
    public void AnEnvelopeHeaderAcceptsExactlyTheLimit(AppearanceBlobCodec codec)
    {
        var hash = ContentHash.Of("x"u8.ToArray());
        var atLimit = new AppearanceBlobEnvelopeHeader(codec, AppearanceLimits.MaximumBlobBytes, AppearanceLimits.MaximumBlobBytes, hash);
        Assert.True(atLimit.IsValid);
        Assert.Equal(AppearanceEnvelopeStatus.Valid, AppearanceBlobEnvelopeHeader.TryRead(atLimit.ToBytes(), out var read));
        Assert.Equal(AppearanceLimits.MaximumBlobBytes, read!.UncompressedSize);

        // One byte more, written by hand (ToBytes refuses an invalid header).
        var over = atLimit.ToBytes();
        BinaryPrimitives.WriteInt64LittleEndian(over.AsSpan(8), AppearanceLimits.MaximumBlobBytes + 1);
        BinaryPrimitives.WriteInt64LittleEndian(over.AsSpan(16), AppearanceLimits.MaximumBlobBytes + 1);
        Assert.Equal(AppearanceEnvelopeStatus.SizeOutOfRange, AppearanceBlobEnvelopeHeader.TryRead(over, out _));

        if (codec == AppearanceBlobCodec.Brotli)
        {
            // A Brotli stored size above the raw size stays invalid.
            Assert.False((atLimit with { UncompressedSize = 1000, StoredSize = 1001 }).IsValid);
        }
    }

    [Fact]
    public void TheBundleTotalHoldsThreeFullFilesAndAPartialFourthBesideItsMembers()
    {
        // Distinct hashes throughout, so nothing is deduplicated.
        const long glamourerBytes = 1024;
        const long metaBytes = 512;
        var glamourer = new AppearanceBlobRef(ContentHash.Of([0xF0]), glamourerBytes);
        var meta = new AppearanceBlobRef(ContentHash.Of([0xF1]), metaBytes);
        var full = Enumerable.Range(0, 3)
            .Select(index => new AppearanceFileEntry($"chara/f/{index}.tex",
                new AppearanceBlobRef(ContentHash.Of([(byte)index]), AppearanceLimits.MaximumBlobBytes)))
            .ToArray();
        var partial = AppearanceLimits.MaximumBundleBytes - 3 * AppearanceLimits.MaximumBlobBytes - glamourerBytes - metaBytes;
        Assert.True(partial is > 0 and < AppearanceLimits.MaximumBlobBytes);

        AppearanceFileEntry Fourth(long size) => new("chara/f/3.tex", new AppearanceBlobRef(ContentHash.Of([3]), size));

        var exact = AppearanceBundleManifest.TryCreate(Owner, glamourer, meta, null, [.. full, Fourth(partial)], out var error);
        Assert.Null(error);
        Assert.Equal(AppearanceLimits.MaximumBundleBytes, exact!.TotalBytes);

        Assert.Null(AppearanceBundleManifest.TryCreate(Owner, glamourer, meta, null, [.. full, Fourth(partial + 1)], out error));
        Assert.Equal("The bundle is too large.", error);

        // Four full-size files never fit beside the mandatory Glamourer member.
        Assert.Null(AppearanceBundleManifest.TryCreate(Owner, new AppearanceBlobRef(ContentHash.Of([0xF0]), 1), null, null,
            [.. full, Fourth(AppearanceLimits.MaximumBlobBytes)], out error));
        Assert.Equal("The bundle is too large.", error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FormatsOneAndTwoKeepTheirMembersAt64MiBOnCreate(bool formatTwo)
    {
        ushort? race = formatTwo ? Viera : null;
        AppearanceFileEntry[] files = formatTwo ? GroupFiles() : [new(Top, Blob("top", AppearanceLimits.MaximumBlobBytes))];
        var limit = AppearanceLimits.MaximumLegacyMemberBytes;

        // At the bound: valid, beside a full-size redirected file in format 1.
        var atLimit = AppearanceBundleManifest.TryCreate(Owner, Blob("g", limit), Blob("meta", limit), Blob("cplus", limit), files, race, out var error);
        Assert.Null(error);
        Assert.Equal(formatTwo ? 2 : 1, atLimit!.FormatVersion);

        (AppearanceBlobRef Glamourer, AppearanceBlobRef? Meta, AppearanceBlobRef? Customize, string Reason)[] cases =
        [
            (Blob("g", limit + 1), null, null, "The Glamourer state is larger than 64 MiB."),
            (Blob("g", AppearanceLimits.MaximumBlobBytes), null, null, "The Glamourer state is larger than 64 MiB."),
            (Blob("g", 10), Blob("meta", limit + 1), null, "The Penumbra meta manipulations are larger than 64 MiB."),
            (Blob("g", 10), null, Blob("cplus", limit + 1), "The Customize+ profile is larger than 64 MiB."),
        ];
        foreach (var (glamourer, meta, customize, reason) in cases)
        {
            Assert.Null(AppearanceBundleManifest.TryCreate(Owner, glamourer, meta, customize, files, race, out error));
            Assert.Equal(reason, error);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FormatsOneAndTwoKeepTheirMembersAt64MiBOnParse(bool formatTwo)
    {
        ushort? race = formatTwo ? Viera : null;
        var options = formatTwo ? AppearanceManifestReadOptions.AllowSkeletonGroups : AppearanceManifestReadOptions.FormatOneOnly;
        AppearanceFileEntry[] files = formatTwo ? GroupFiles() : [new(Top, Blob("top", 2048))];
        var glamourer = Blob("g", 10);
        var meta = Blob("meta", 7);
        var customize = Blob("cplus", 9);
        var manifest = AppearanceBundleManifest.TryCreate(Owner, glamourer, meta, customize, files, race, out var error)!;
        Assert.Null(error);
        var canonical = Encoding.UTF8.GetString(manifest.CanonicalBytes);
        Assert.NotNull(AppearanceBundleManifest.TryParse(manifest.CanonicalBytes, options, out error));

        (AppearanceBlobRef Member, string Reason)[] cases =
        [
            (glamourer, "The Glamourer state is larger than 64 MiB."),
            (meta, "The Penumbra meta manipulations are larger than 64 MiB."),
            (customize, "The Customize+ profile is larger than 64 MiB."),
        ];
        foreach (var (member, reason) in cases)
        {
            var original = $"{{\"hash\":\"{member.Hash.Value}\",\"size\":{member.Size}}}";
            Assert.Contains(original, canonical, StringComparison.Ordinal);
            // A received manifest declaring one byte over the bound, otherwise canonical.
            var over = canonical.Replace(original,
                $"{{\"hash\":\"{member.Hash.Value}\",\"size\":{AppearanceLimits.MaximumLegacyMemberBytes + 1}}}", StringComparison.Ordinal);
            Assert.Null(AppearanceBundleManifest.TryParse(Encoding.UTF8.GetBytes(over), options, out error));
            Assert.Equal(reason, error);
            // Exactly at the bound it is read.
            var at = canonical.Replace(original,
                $"{{\"hash\":\"{member.Hash.Value}\",\"size\":{AppearanceLimits.MaximumLegacyMemberBytes}}}", StringComparison.Ordinal);
            Assert.NotNull(AppearanceBundleManifest.TryParse(Encoding.UTF8.GetBytes(at), options, out error));
        }
    }

    [Fact]
    public void FormatThreeKeepsItsOwnMemberBounds()
    {
        var human = new AppearanceHumanPackage(Blob("facts", 100), Blob("reference", 200));
        Assert.NotNull(AppearanceBundleManifest.TryCreateHumanPackage(Owner, Blob("g", AppearanceLimits.MaximumHumanGlamourerBytes), null, null,
            [new(Top, Blob("top", AppearanceLimits.MaximumBlobBytes))], null, human, out var error));
        Assert.Null(error);
        Assert.Null(AppearanceBundleManifest.TryCreateHumanPackage(Owner, Blob("g", AppearanceLimits.MaximumHumanGlamourerBytes + 1), null, null,
            [], null, human, out error));
        Assert.Equal("The Glamourer state is too large for a human package.", error);
    }

    [Fact]
    public void EveryFormatThreeMemberIsAcceptedAtItsOwnBoundAndRefusedOneByteOverOnCreateAndOnParse()
    {
        // The 256 MiB limit leaves every format-3 bound as it was: none of them follows the
        // per-file limit or the 64 MiB bound of formats 1 and 2.
        var glamourer = Blob("g", AppearanceLimits.MaximumHumanGlamourerBytes);
        var meta = Blob("meta", AppearanceLimits.MaximumHumanPenumbraMetaBytes);
        var customize = Blob("cplus", AppearanceLimits.MaximumHumanCustomizePlusBytes);
        var facts = Blob("facts", AppearanceLimits.MaximumHumanFactsBytes);
        var reference = Blob("reference", AppearanceLimits.MaximumHumanGlamourerReferenceBytes);
        AppearanceFileEntry[] files = [new(Top, Blob("top", AppearanceLimits.MaximumBlobBytes))];
        var atLimit = AppearanceBundleManifest.TryCreateHumanPackage(Owner, glamourer, meta, customize, files, null,
            new AppearanceHumanPackage(facts, reference), out var error);
        Assert.Null(error);
        Assert.Equal(3, atLimit!.FormatVersion);
        var canonical = Encoding.UTF8.GetString(atLimit.CanonicalBytes);
        Assert.NotNull(AppearanceBundleManifest.TryParse(atLimit.CanonicalBytes, AppearanceManifestReadOptions.AllowHumanPackages, out error));
        Assert.Null(error);

        AppearanceBlobRef Over(AppearanceBlobRef member) => member with { Size = member.Size + 1 };
        const string HumanMember = "The human package member is invalid or too large.";
        (AppearanceBlobRef Member, string Reason, Func<AppearanceBundleManifest?> Create)[] cases =
        [
            (glamourer, "The Glamourer state is too large for a human package.", () => AppearanceBundleManifest.TryCreateHumanPackage(
                Owner, Over(glamourer), meta, customize, files, null, new(facts, reference), out error)),
            (meta, "The Penumbra meta manipulations are too large for a human package.", () => AppearanceBundleManifest.TryCreateHumanPackage(
                Owner, glamourer, Over(meta), customize, files, null, new(facts, reference), out error)),
            (customize, "The Customize+ profile is too large for a human package.", () => AppearanceBundleManifest.TryCreateHumanPackage(
                Owner, glamourer, meta, Over(customize), files, null, new(facts, reference), out error)),
            (facts, HumanMember, () => AppearanceBundleManifest.TryCreateHumanPackage(
                Owner, glamourer, meta, customize, files, null, new(Over(facts), reference), out error)),
            (reference, HumanMember, () => AppearanceBundleManifest.TryCreateHumanPackage(
                Owner, glamourer, meta, customize, files, null, new(facts, Over(reference)), out error)),
        ];
        foreach (var (member, reason, create) in cases)
        {
            Assert.Null(create());
            Assert.Equal(reason, error);

            // A received manifest declaring one byte over that member's bound, otherwise canonical.
            var original = $"{{\"hash\":\"{member.Hash.Value}\",\"size\":{member.Size}}}";
            Assert.Contains(original, canonical, StringComparison.Ordinal);
            var over = canonical.Replace(original,
                $"{{\"hash\":\"{member.Hash.Value}\",\"size\":{member.Size + 1}}}", StringComparison.Ordinal);
            Assert.Null(AppearanceBundleManifest.TryParse(Encoding.UTF8.GetBytes(over), AppearanceManifestReadOptions.AllowHumanPackages, out error));
            Assert.Equal(reason, error);
        }
    }

    [Fact]
    public async Task TheEncoderAcceptsExactlyTheLimitAndRefusesOneByteMore()
    {
        // Zeros, never written to disk: at the limit they travel as Brotli, so
        // only the encoder's scratch file holds the (small) compressed payload.
        // The raw path at the limit is AppearanceClientMemoryTests (random content).
        var scratch = Path.Combine(Path.GetTempPath(), "rsc-p256-encoder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            using var output = new MemoryStream();
            var header = await AppearanceBlobEnvelope.EncodeAsync(new ZeroStream(AppearanceLimits.MaximumBlobBytes), output, Path.Combine(scratch, "at.br"));
            Assert.Equal(AppearanceBlobCodec.Brotli, header.Codec);
            Assert.Equal(new AppearanceBlobRef(ZeroHash(AppearanceLimits.MaximumBlobBytes), AppearanceLimits.MaximumBlobBytes), header.Blob);
            Assert.Equal(header.EnvelopeLength, output.Length);
            Assert.Equal(AppearanceEnvelopeStatus.Valid, AppearanceBlobEnvelopeHeader.TryRead(output.ToArray(), out var read));
            Assert.Equal(header, read);

            using var refused = new MemoryStream();
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                AppearanceBlobEnvelope.EncodeAsync(new ZeroStream(AppearanceLimits.MaximumBlobBytes + 1), refused, Path.Combine(scratch, "over.br")));
            Assert.Equal("The content is larger than the largest permitted blob.", error.Message);
            Assert.Equal(0, refused.Length);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>The SHA-256 of <paramref name="length"/> zero bytes, hashed in blocks.</summary>
    private static ContentHash ZeroHash(long length)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = new byte[1024 * 1024];
        for (var left = length; left > 0; left -= Math.Min(left, block.Length))
            sha.AppendData(block, 0, (int)Math.Min(left, block.Length));
        Assert.True(ContentHash.TryParse(Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), out var hash));
        return hash;
    }

    /// <summary>A seekable, read-only stream of <paramref name="length"/> zero bytes that holds none of them.</summary>
    private sealed class ZeroStream(long length) : Stream
    {
        private long position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => position;
            set => position = value is >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var count = (int)Math.Max(0, Math.Min(buffer.Length, length - position));
            buffer[..count].Clear();
            position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            _ => length + offset,
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
