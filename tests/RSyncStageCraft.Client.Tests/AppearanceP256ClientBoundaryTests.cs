using System.Net;
using System.Text;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

/// <summary>
/// At the client's own boundaries: a downloaded format-1 manifest whose
/// Glamourer, meta or Customize+ member is over 64 MiB is refused before any blob is fetched, and a
/// held 256 MiB cache entry is re-hashed in full within the memory budget.
/// Runs with the other memory tests, alone.
/// </summary>
[Collection(AppearanceMemoryCollection.Name)]
public sealed class AppearanceP256ClientBoundaryTests : IDisposable
{
    private const long AllocationBudget = 16L * 1024 * 1024;

    private const string Top = "chara/equipment/e0001/model/c0101e0001_top.mdl";
    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-p256-client-" + Guid.NewGuid().ToString("N"));
    private readonly string key = "rsc1." + new string('a', 32) + "." + new string('b', 64);

    public AppearanceP256ClientBoundaryTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A lease left open by a failed assertion must not hide that failure.
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public async Task ADownloadedManifestWithAMemberOver64MiBIsRefusedBeforeAnyBlobIsFetched(int member, bool over)
    {
        // The exact canonical bytes a server would serve, with one member
        // (Glamourer state, Penumbra meta or Customize+) declared one byte over
        // the bound of formats 1 and 2, or exactly at it.
        AppearanceBlobRef[] members =
        [
            new(ContentHash.Of("p256 downloaded state"u8.ToArray()), 10),
            new(ContentHash.Of("p256 downloaded meta"u8.ToArray()), 11),
            new(ContentHash.Of("p256 downloaded customize+"u8.ToArray()), 12),
        ];
        var file = new AppearanceBlobRef(ContentHash.Of("p256 downloaded file"u8.ToArray()), 2048);
        var manifest = AppearanceBundleManifest.TryCreate(new RscUserId("alice"), members[0], members[1], members[2], [new(Top, file)], out var error)!;
        Assert.Null(error);
        var canonical = Encoding.UTF8.GetString(manifest.CanonicalBytes);
        var chosen = members[member];
        var original = $"{{\"hash\":\"{chosen.Hash.Value}\",\"size\":{chosen.Size}}}";
        Assert.Contains(original, canonical, StringComparison.Ordinal);
        var size = AppearanceLimits.MaximumLegacyMemberBytes + (over ? 1 : 0);
        var served = Encoding.UTF8.GetBytes(canonical.Replace(original,
            $"{{\"hash\":\"{chosen.Hash.Value}\",\"size\":{size}}}", StringComparison.Ordinal));
        var bundleId = ContentHash.Of(served);

        var requests = new List<string>();
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (requests)
                requests.Add(path);
            return path.EndsWith("/manifest", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(served) }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });
        Func<ServerConnectionSettings> settings = () => new ServerConnectionSettings("wss://rsc.example.test/rsc/v1/control", key, true);
        using var client = new AppearanceTransferClient(settings, new AppearanceBlobCache(Path.Combine(root, "cache")), null, handler);

        var result = await client.DownloadBundleAsync(bundleId);

        if (over)
        {
            Assert.Equal(AppearanceTransferStatus.InvalidResponse, result.Result.Status);
            var only = Assert.Single(requests);
            Assert.EndsWith($"/bundles/{bundleId.Value}/manifest", only, StringComparison.Ordinal);
        }
        else
        {
            // At the bound the manifest is read, and the client goes on to ask for its blobs.
            Assert.Equal(AppearanceTransferStatus.NotFound, result.Result.Status);
            Assert.Contains(requests, path => path.Contains("/blobs/", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task AHeld256MiBEntryIsRehashedInFullWithinTheMemoryBudget()
    {
        var folder = Path.Combine(root, "held");
        Directory.CreateDirectory(folder);
        var big = await StoreZerosAsync(folder, AppearanceLimits.MaximumBlobBytes, root);
        var small = await StoreZerosAsync(folder, 100_000, root);
        var path = AppearanceBlobCache.CreateForTests(folder, AppearanceBlobCache.MinimumLimitBytes).PathOf(big.Hash);
        Assert.Equal(AppearanceLimits.MaximumBlobBytes, new FileInfo(path).Length);

        // A later session: nothing it trusts. Every path is exercised once on a small entry first.
        var cache = AppearanceBlobCache.CreateForTests(folder, AppearanceBlobCache.MinimumLimitBytes);
        var (smallState, smallLease) = await cache.AcquireHeldAsync(small, 0);
        Assert.Equal(AppearanceCacheState.Present, smallState);
        smallLease!.Dispose();

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var (state, lease) = await cache.AcquireHeldAsync(big, 0);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.Equal(AppearanceCacheState.Present, state);
        Assert.Null(lease!.Bytes);
        Assert.True(allocated < AllocationBudget, $"{allocated:N0} bytes allocated while re-hashing a held 256 MiB entry");
        lease.Dispose();
        Assert.Equal(0, cache.HeldHandleCount);

        // The re-hash reads to the last byte: a change there, at the same length, is caught.
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            file.Position = AppearanceLimits.MaximumBlobBytes - 1;
            file.WriteByte(1);
        }
        var later = AppearanceBlobCache.CreateForTests(folder, AppearanceBlobCache.MinimumLimitBytes);
        Assert.Equal((AppearanceCacheState.Missing, (AppearanceCacheHeldLease?)null), await later.AcquireHeldAsync(big, 0));
        Assert.False(File.Exists(path));
        Assert.Equal(0, later.HeldHandleCount);
    }

    /// <summary>Stores <paramref name="length"/> zero bytes in the cache at <paramref name="folder"/> as a Brotli envelope.</summary>
    private static async Task<AppearanceBlobRef> StoreZerosAsync(string folder, long length, string scratchFolder)
    {
        using var envelope = new MemoryStream();
        var scratch = Path.Combine(scratchFolder, $"zeros-{length}.br");
        var header = await AppearanceBlobEnvelope.EncodeAsync(new ZeroStream(length), envelope, scratch);
        File.Delete(scratch);
        Assert.Equal(AppearanceBlobCodec.Brotli, header.Codec);
        envelope.Position = 0;
        var cache = AppearanceBlobCache.CreateForTests(folder, AppearanceBlobCache.MinimumLimitBytes);
        Assert.Equal(AppearanceCacheStoreStatus.Stored, (await cache.StoreEnvelopeAsync(envelope, header.Blob)).Status);
        return header.Blob;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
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
