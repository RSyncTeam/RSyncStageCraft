using System.Net;
using System.Security.Cryptography;
using System.Text;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;
using static RSyncStageCraft.Tests.TestEnvelopes;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Upload and download progress reports. Display only: a report never
/// changes a transfer, its phases or its outcome, and bytes are only ever
/// measured against the same file's own wire total.
/// </summary>
public sealed class TransferProgressTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-transfer-progress", Guid.NewGuid().ToString("N"));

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

    [Fact]
    public async Task AnUploadReportsEachMissingFileUpToExactlyItsEnvelopeLength()
    {
        var service = new FakeAppearanceService();
        var (manifest, sources, _) = Bundle("alice");
        var counting = new CountingHandler(service);
        using var alice = new AppearanceTransferClient(() => service.Settings("alice"), new AppearanceBlobCache(Folder("alice-cache")), null, counting);
        var phases = new List<AppearanceUploadPhase>();
        var reports = new List<AppearanceUploadProgress>();

        var result = await alice.UploadBundleAsync(manifest, sources, phase: phases.Add, progress: report => { lock (reports) reports.Add(report); });

        Assert.Equal(AppearanceTransferStatus.Succeeded, result.Status);
        Assert.Equal(new[] { AppearanceUploadPhase.CheckingServer, AppearanceUploadPhase.UploadingFiles, AppearanceUploadPhase.Finishing }, phases);
        Assert.Equal(3, counting.Uploads.Count);
        for (var file = 1; file <= 3; file++)
        {
            var own = reports.Where(report => report.FileIndex == file).ToList();
            Assert.All(own, report => Assert.Equal(3, report.FileCount));
            Assert.Equal(AppearanceUploadFileStage.WaitingToPrepare, own[0].Stage);
            Assert.Equal(AppearanceUploadFileStage.Preparing, own[1].Stage);
            Assert.Equal(AppearanceUploadFileStage.WaitingForServer, own[^1].Stage);
            var length = own[^1].TotalBytes!.Value;
            // Its own envelope's wire bytes, raw or Brotli: exactly the length sent, never more.
            Assert.Contains(counting.Uploads, upload => upload.Length == length);
            Assert.Equal(length, own[^1].SentBytes);
            Assert.All(own.Where(report => report.Stage == AppearanceUploadFileStage.Sending),
                report => Assert.InRange(report.SentBytes, 0, report.TotalBytes!.Value));
        }
    }

    [Fact]
    public async Task NothingMissingReportsNoFileAndTheSameOutcome()
    {
        var service = new FakeAppearanceService();
        var (manifest, sources, _) = Bundle("alice");
        using var alice = ServiceClient(service, "alice");
        Assert.True((await alice.UploadBundleAsync(manifest, sources)).Succeeded);
        var phases = new List<AppearanceUploadPhase>();
        var reports = new List<AppearanceUploadProgress>();
        var missing = -1;

        var again = await alice.UploadBundleAsync(manifest, sources, phase: phases.Add, missing: count => missing = count, progress: reports.Add);

        Assert.True(again.Succeeded);
        Assert.Equal(new[] { AppearanceUploadPhase.CheckingServer }, phases);
        Assert.Equal(0, missing);
        Assert.Empty(reports);
    }

    [Fact]
    public async Task AThrowingProgressCallbackChangesNothing()
    {
        var service = new FakeAppearanceService();
        var (manifest, sources, _) = Bundle("alice");
        using var alice = ServiceClient(service, "alice");
        var phases = new List<AppearanceUploadPhase>();

        var result = await alice.UploadBundleAsync(manifest, sources, phase: phases.Add,
            progress: _ => throw new InvalidOperationException("observer failed"));

        Assert.Equal(AppearanceTransferStatus.Succeeded, result.Status);
        // CommitMayHaveHappened reads the same phases as without a callback.
        Assert.Equal(new[] { AppearanceUploadPhase.CheckingServer, AppearanceUploadPhase.UploadingFiles, AppearanceUploadPhase.Finishing }, phases);
        Assert.True((await alice.UpdateBundleAsync(manifest.BundleId, new AppearanceBundleEdit(Published: true))).Succeeded);
        using var bob = ServiceClient(service, "bob");
        var download = await bob.DownloadBundleAsync(manifest.BundleId, progress: _ => throw new InvalidOperationException("observer failed"));
        Assert.Equal(AppearanceTransferStatus.Succeeded, download.Result.Status);
        Assert.Equal(3, download.DownloadedBlobs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ADownloadCountsCachedAndDownloadedFilesAgainstTheManifest(int cachedBefore)
    {
        var service = new FakeAppearanceService();
        var (manifest, sources, contents) = Bundle("alice");
        using var alice = ServiceClient(service, "alice");
        Assert.True((await alice.UploadBundleAsync(manifest, sources)).Succeeded);
        Assert.True((await alice.UpdateBundleAsync(manifest.BundleId, new AppearanceBundleEdit(Published: true))).Succeeded);
        using var bob = ServiceClient(service, "bob");
        foreach (var raw in contents.Values.Take(cachedBefore))
            Assert.True(await Prime(bob, raw));
        var reports = new List<AppearanceDownloadProgress>();

        var download = await bob.DownloadBundleAsync(manifest.BundleId, progress: reports.Add);

        Assert.Equal(AppearanceTransferStatus.Succeeded, download.Result.Status);
        Assert.Equal(AppearanceDownloadStage.ReadingManifest, reports[0].Stage);
        Assert.Null(reports[0].Fraction);
        var last = reports[^1];
        Assert.Equal(AppearanceDownloadStage.Done, last.Stage);
        Assert.Equal(manifest.Blobs.Count, last.FileCount);
        Assert.Equal(manifest.Blobs.Count, last.Finished);
        Assert.Equal(cachedBefore, last.Cached);
        Assert.Equal(3 - cachedBefore, download.DownloadedBlobs);
        Assert.Equal(1.0, last.Fraction);
        // Monotonic, never above 1, and only Done reaches every file.
        double previous = 0;
        foreach (var report in reports.Skip(1))
        {
            Assert.Equal(manifest.Blobs.Count, report.FileCount);
            Assert.InRange(report.Fraction!.Value, previous, 1);
            previous = report.Fraction!.Value;
            if (report.Stage != AppearanceDownloadStage.Done)
                Assert.True(report.Finished < report.FileCount);
        }
    }

    [Fact]
    public async Task AFileFractionNeedsADeclaredLengthAndNeverExceedsIt()
    {
        var service = new FakeAppearanceService();
        var (manifest, sources, _) = Bundle("alice");
        using var alice = ServiceClient(service, "alice");
        Assert.True((await alice.UploadBundleAsync(manifest, sources)).Succeeded);
        Assert.True((await alice.UpdateBundleAsync(manifest.BundleId, new AppearanceBundleEdit(Published: true))).Succeeded);

        var declared = new List<AppearanceDownloadProgress>();
        using (var bob = ServiceClient(service, "bob"))
            Assert.True((await bob.DownloadBundleAsync(manifest.BundleId, progress: declared.Add)).Result.Succeeded);
        var received = declared.Where(report => report.Stage is AppearanceDownloadStage.Downloading or AppearanceDownloadStage.Verifying).ToList();
        Assert.NotEmpty(received);
        Assert.All(received, report =>
        {
            Assert.NotNull(report.TotalBytes);
            Assert.InRange(report.ReceivedBytes, 0, report.TotalBytes!.Value);
        });

        // Without a Content-Length the current file adds nothing; the file count still counts.
        var undeclared = new List<AppearanceDownloadProgress>();
        using (var carol = new AppearanceTransferClient(() => service.Settings("carol"), new AppearanceBlobCache(Folder("carol-cache")), null,
                   new UndeclaredLengthHandler(service)))
            Assert.True((await carol.DownloadBundleAsync(manifest.BundleId, progress: undeclared.Add)).Result.Succeeded);
        var streaming = undeclared.Where(report => report.Stage == AppearanceDownloadStage.Downloading).ToList();
        Assert.NotEmpty(streaming);
        Assert.All(streaming, report =>
        {
            Assert.Null(report.TotalBytes);
            Assert.Equal((double)report.Finished / report.FileCount, report.Fraction);
        });
    }

    [Fact]
    public async Task AFailedDownloadReportsNoCompletion()
    {
        var service = new FakeAppearanceService();
        var (manifest, sources, _) = Bundle("alice");
        using var alice = ServiceClient(service, "alice");
        Assert.True((await alice.UploadBundleAsync(manifest, sources)).Succeeded);
        // Not published: Bob may not read it.
        using var bob = ServiceClient(service, "bob");
        var reports = new List<AppearanceDownloadProgress>();

        var download = await bob.DownloadBundleAsync(manifest.BundleId, progress: reports.Add);

        Assert.False(download.Result.Succeeded);
        Assert.DoesNotContain(reports, report => report.Stage == AppearanceDownloadStage.Done);
    }

    [Fact]
    public async Task ACancelledDownloadReportsNoCompletion()
    {
        var service = new FakeAppearanceService();
        var (manifest, sources, _) = Bundle("alice");
        using var alice = ServiceClient(service, "alice");
        Assert.True((await alice.UploadBundleAsync(manifest, sources)).Succeeded);
        Assert.True((await alice.UpdateBundleAsync(manifest.BundleId, new AppearanceBundleEdit(Published: true))).Succeeded);
        using var bob = ServiceClient(service, "bob");
        using var cancel = new CancellationTokenSource();
        var reports = new List<AppearanceDownloadProgress>();

        var download = await bob.DownloadBundleAsync(manifest.BundleId, cancel.Token, progress: report =>
        {
            reports.Add(report);
            if (report.Stage == AppearanceDownloadStage.Downloading)
                cancel.Cancel();
        });

        Assert.False(download.Result.Succeeded);
        Assert.DoesNotContain(reports, report => report.Stage == AppearanceDownloadStage.Done);
    }

    [Fact]
    public void TheFractionIsNullWithoutAManifestAndBoundedWithOne()
    {
        Assert.Null(new AppearanceDownloadProgress(AppearanceDownloadStage.ReadingManifest, 0, 0, 0, 0).Fraction);
        Assert.Equal(0.5, new AppearanceDownloadProgress(AppearanceDownloadStage.Downloading, 2, 2, 1, 0, 0, null).Fraction);
        Assert.Equal(0.75, new AppearanceDownloadProgress(AppearanceDownloadStage.Downloading, 2, 2, 1, 0, 50, 100).Fraction);
        // A figure over its declared length is clamped, never above 1.
        Assert.Equal(1.0, new AppearanceDownloadProgress(AppearanceDownloadStage.Downloading, 1, 1, 0, 0, 500, 100).Fraction);
        // A received file being verified counts as received (the bar never drops back when verification starts);
        // checking a cached file adds nothing of its own.
        Assert.Equal(1.0, new AppearanceDownloadProgress(AppearanceDownloadStage.Verifying, 2, 2, 1, 0, 100, 100).Fraction);
        Assert.Equal(1.0, new AppearanceDownloadProgress(AppearanceDownloadStage.Verifying, 2, 2, 1, 0, 100, null).Fraction);
        Assert.Equal(0.5, new AppearanceDownloadProgress(AppearanceDownloadStage.Checking, 2, 2, 1, 0).Fraction);
    }

    private static async Task<bool> Prime(AppearanceTransferClient client, byte[] raw)
    {
        var (stored, _, _) = await client.Cache.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(raw)), Ref(raw));
        return stored is AppearanceCacheStoreStatus.Stored or AppearanceCacheStoreStatus.AlreadyPresent;
    }

    private string Folder(string name)
    {
        var path = Path.Combine(root, name, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private AppearanceTransferClient ServiceClient(FakeAppearanceService service, string user) =>
        new(() => service.Settings(user), new AppearanceBlobCache(Folder(user + "-cache")), null, service);

    private (AppearanceBundleManifest Manifest, Dictionary<ContentHash, string> Sources, Dictionary<string, byte[]> Contents) Bundle(string owner)
    {
        var contents = new Dictionary<string, byte[]>
        {
            ["glamourer"] = RandomNumberGenerator.GetBytes(300_000),
            ["model"] = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("chara/look/model vertex data ", 8000))),
            ["texture"] = RandomNumberGenerator.GetBytes(250_000),
        };
        var folder = Folder(owner + "-look");
        var sources = new Dictionary<ContentHash, string>();
        foreach (var (name, content) in contents)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, content);
            sources[ContentHash.Of(content)] = path;
        }
        var manifest = AppearanceBundleManifest.TryCreate(new RscUserId(owner), Ref(contents["glamourer"]), null, null,
        [
            new AppearanceFileEntry("chara/look/body.mdl", Ref(contents["model"])),
            new AppearanceFileEntry("chara/look/body.tex", Ref(contents["texture"])),
        ], out var error);
        Assert.Null(error);
        return (manifest!, sources, contents);
    }

    /// <summary>Records each upload's blob hash and declared length, then passes the request on.</summary>
    private sealed class CountingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public List<(string Hash, long Length)> Uploads { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put)
            {
                lock (Uploads)
                    Uploads.Add((request.RequestUri!.Segments[^1], request.Content!.Headers.ContentLength ?? -1));
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>The fake service, with each blob body re-sent without a Content-Length.</summary>
    private sealed class UndeclaredLengthHandler(FakeAppearanceService service) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker inner = new(service, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await inner.SendAsync(request, cancellationToken);
            if (request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.Contains("/blobs/", StringComparison.Ordinal) ||
                response.StatusCode != HttpStatusCode.OK)
                return response;
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new UnseekableStream(bytes)) };
        }
    }

    private sealed class UnseekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }
}
