using System.Security.Cryptography;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;
using static RSyncStageCraft.Tests.TestEnvelopes;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The download cache's hands-off and prospective
/// modes, its incomplete accounting, the Scan/Refresh rebuild and the explicit actions. Every
/// hands-off and prospective test checks that no file present before is gone or changed.
/// </summary>
public sealed class AppearanceCacheModeTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-appearance-cache-mode", Guid.NewGuid().ToString("N"));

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
    [InlineData(AppearanceCacheMode.HandsOff)]
    [InlineData(AppearanceCacheMode.Prospective)]
    public async Task AnOverLimitFolderWithLeftoversIsOpenedWithoutDeletingAnything(AppearanceCacheMode mode)
    {
        var folder = Folder();
        var blobs = await SeedAsync(folder, 3);
        var leftover = await LeftoverAsync(folder, 4_000);
        var before = Snapshot(folder);

        var cache = AppearanceBlobCache.CreateForTests(folder, 20_000, mode);

        Assert.Equal(mode, cache.Mode);
        Assert.Equal(0, cache.StartupTrim.Removed);
        Assert.True(File.Exists(leftover));
        // Leftovers count as stored bytes here, never as a reservation.
        Assert.Equal(34_000, cache.Usage.StoredBytes);
        Assert.Equal(0, cache.Usage.TemporaryBytes);
        Assert.Equal(1, cache.Usage.LeftoverTemporaryFiles);
        Assert.False(cache.Usage.AccountingIncomplete);

        // Nothing fits, and nothing is evicted to make room.
        Assert.Equal(AppearanceCacheReserveStatus.HandsOffFull, (await cache.TryReserveAsync(1)).Status);
        var extra = RandomNumberGenerator.GetBytes(1_000);
        Assert.Equal(AppearanceCacheStoreStatus.HandsOffFull, (await cache.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(extra)), Ref(extra))).Status);
        // A limit change and a refresh trim nothing either.
        await cache.SetLimitForTestsAsync(10_000);
        await cache.RefreshAsync();
        foreach (var blob in blobs)
            Assert.Equal(AppearanceCacheState.Present, (await cache.TryGetAsync(Ref(blob))).State);
        await cache.TrimTask;
        Assert.Equal(before, Snapshot(folder, keepTimes: false));
    }

    [Fact]
    public async Task AHandsOffCacheAdmitsWhatFitsAndReleasesQueueNoTrim()
    {
        var folder = Folder();
        var blobs = await SeedAsync(folder, 2);
        var cache = AppearanceBlobCache.CreateForTests(folder, 40_000, AppearanceCacheMode.HandsOff);
        var (_, lease) = await cache.AcquireAsync(Ref(blobs[0]));
        var added = RandomNumberGenerator.GetBytes(10_000);
        Assert.Equal(AppearanceCacheStoreStatus.Stored, (await cache.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(added)), Ref(added))).Status);

        // Lowered below what is there: a release, an unlock and an index update queue no trim.
        await cache.SetLimitForTestsAsync(5_000);
        var before = Snapshot(folder);
        lease!.Dispose();
        Assert.Equal(AppearanceCacheState.Present, (await cache.TryGetAsync(Ref(blobs[1]))).State);
        await cache.TrimTask;
        Assert.Equal(before, Snapshot(folder, keepTimes: false));
        Assert.Equal(30_000, cache.Usage.StoredBytes);
    }

    [Fact]
    public async Task AWrongHashOrTruncatedEntryIsKeptAndMarkedDamagedAndItsDownloadFails()
    {
        var folder = Folder();
        var blobs = await SeedAsync(folder, 2);
        var setup = AppearanceBlobCache.CreateForTests(folder, 1_000_000);
        var wrongHash = setup.PathOf(ContentHash.Of(blobs[0]));
        var truncated = setup.PathOf(ContentHash.Of(blobs[1]));
        await File.WriteAllBytesAsync(wrongHash, RandomNumberGenerator.GetBytes(10_000));
        await File.WriteAllBytesAsync(truncated, blobs[1].AsSpan(0, 5_000).ToArray());
        var before = Snapshot(folder);

        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000, AppearanceCacheMode.HandsOff);

        Assert.Equal(AppearanceCacheState.Damaged, (await cache.TryGetAsync(Ref(blobs[0]))).State);
        Assert.Equal(AppearanceCacheState.Damaged, (await cache.AcquireHeldAsync(Ref(blobs[1]), 0)).State);
        Assert.Equal(2, cache.Usage.DamagedEntries);
        // A verified download does not write over a kept entry.
        Assert.Equal(AppearanceCacheStoreStatus.Damaged, (await cache.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(blobs[0])), Ref(blobs[0]))).Status);
        Assert.Equal(AppearanceCacheState.Damaged, (await cache.AcquireAsync(Ref(blobs[1]))).State);
        Assert.Equal(before, Snapshot(folder, keepTimes: false));

        // "Remove damaged downloads" removes exactly those, and a download then succeeds.
        var removed = await cache.RemoveDamagedAsync();
        Assert.Equal(2, removed.Removed);
        Assert.False(File.Exists(wrongHash));
        Assert.False(File.Exists(truncated));
        Assert.Equal(0, cache.Usage.DamagedEntries);
        Assert.Equal(AppearanceCacheStoreStatus.Stored, (await cache.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(blobs[0])), Ref(blobs[0]))).Status);
    }

    [Fact]
    public async Task AProspectiveCacheBecomesManagedOnlyWhenToldAndThenCleansUp()
    {
        var folder = Folder();
        await SeedAsync(folder, 3);
        var leftover = await LeftoverAsync(folder, 4_000);
        var before = Snapshot(folder);
        var cache = AppearanceBlobCache.CreateForTests(folder, 25_000, AppearanceCacheMode.Prospective);
        Assert.Equal(before, Snapshot(folder, keepTimes: false));

        var trim = await cache.LeaveProspectiveAsync(managed: true);

        Assert.Equal(AppearanceCacheMode.Managed, cache.Mode);
        Assert.False(File.Exists(leftover));
        // The leftovers were removed first, then the trim made room: 30 000 in a 25 000 limit.
        Assert.Equal(1, trim.Removed);
        Assert.Equal(0, cache.Usage.LeftoverTemporaryFiles);
        Assert.Equal(0, cache.Usage.TemporaryBytes);
        Assert.Equal(20_000, cache.Usage.StoredBytes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.LeaveProspectiveAsync(managed: true));
    }

    [Fact]
    public async Task AProspectiveCacheThatBecomesHandsOffStillDeletesNothing()
    {
        var folder = Folder();
        await SeedAsync(folder, 3);
        await LeftoverAsync(folder, 4_000);
        var before = Snapshot(folder);
        var cache = AppearanceBlobCache.CreateForTests(folder, 25_000, AppearanceCacheMode.Prospective);

        Assert.Equal(0, (await cache.LeaveProspectiveAsync(managed: false)).Removed);
        Assert.Equal(AppearanceCacheMode.HandsOff, cache.Mode);
        await cache.TrimTask;
        Assert.Equal(before, Snapshot(folder, keepTimes: false));
    }

    [Fact]
    public async Task ExplicitActionsDoNothingInAProspectiveCache()
    {
        var folder = Folder();
        await SeedAsync(folder, 2);
        await LeftoverAsync(folder, 1_000);
        var before = Snapshot(folder);
        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000, AppearanceCacheMode.Prospective);

        Assert.Equal(0, (await cache.ClearUnusedAsync()).Removed);
        Assert.Equal(0, (await cache.RemoveDamagedAsync()).Removed);
        Assert.Equal(0, (await cache.RemoveLeftoverTemporaryFilesAsync()).Removed);
        Assert.Equal(0, (await cache.ManageAsync()).Removed);
        Assert.Equal(AppearanceCacheMode.Prospective, cache.Mode);
        Assert.Equal(before, Snapshot(folder, keepTimes: false));
    }

    [Fact]
    public async Task AManagedCacheMadeHandsOffAtACommitTrimsNothingAfterwards()
    {
        var folder = Folder();
        var blobs = await SeedAsync(folder, 2);
        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000);
        var (_, lease) = await cache.AcquireAsync(Ref(blobs[0]));
        await cache.SetLimitForTestsAsync(5_000);

        await cache.MakeHandsOffAsync();
        var before = Snapshot(folder);
        lease!.Dispose();
        await cache.TrimTask;

        Assert.Equal(AppearanceCacheMode.HandsOff, cache.Mode);
        Assert.Equal(before, Snapshot(folder, keepTimes: false));
    }

    [Fact]
    public async Task ClearUnusedAtAHandsOffRootRemovesOnlyUnusedBlobEntries()
    {
        var folder = Folder();
        var blobs = await SeedAsync(folder, 3);
        var setup = AppearanceBlobCache.CreateForTests(folder, 1_000_000);
        var damagedPath = setup.PathOf(ContentHash.Of(blobs[2]));
        await File.WriteAllBytesAsync(damagedPath, RandomNumberGenerator.GetBytes(10_000));
        var foreign = Path.Combine(setup.BlobsDirectory, "owner-notes.txt");
        await File.WriteAllBytesAsync(foreign, new byte[500]);
        var leftover = await LeftoverAsync(folder, 700);
        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000, AppearanceCacheMode.HandsOff);
        Assert.Equal(AppearanceCacheState.Damaged, (await cache.TryGetAsync(Ref(blobs[2]))).State);
        var (_, lease) = await cache.AcquireAsync(Ref(blobs[0]));

        var trim = await cache.ClearUnusedAsync();

        Assert.Equal(1, trim.Removed);
        Assert.False(File.Exists(cache.PathOf(ContentHash.Of(blobs[1]))));
        Assert.True(File.Exists(cache.PathOf(ContentHash.Of(blobs[0]))));
        Assert.True(File.Exists(damagedPath));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(leftover));
        Assert.Equal(AppearanceCacheMode.HandsOff, cache.Mode);
        lease!.Dispose();
    }

    [Fact]
    public async Task RemoveLeftoverTemporaryFilesRemovesOnlyLeftoversNeverALiveTemporaryFile()
    {
        var folder = Folder();
        await SeedAsync(folder, 1);
        var leftover = await LeftoverAsync(folder, 900);
        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000, AppearanceCacheMode.HandsOff);
        var live = cache.NewTemporaryPath(ContentHash.Of(new byte[] { 1 }), "raw");
        await File.WriteAllBytesAsync(live, new byte[300]);

        var trim = await cache.RemoveLeftoverTemporaryFilesAsync();

        Assert.Equal(1, trim.Removed);
        Assert.Equal(900, trim.RemovedBytes);
        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(live));
        Assert.Equal(0, cache.Usage.LeftoverTemporaryFiles);
        Assert.Equal(10_000, cache.Usage.StoredBytes);
    }

    [Fact]
    public async Task RemoveLeftoverTemporaryFilesKeepsForeignAndUncertainNames()
    {
        // Remove only temporary files created by the cache. Other files still count toward its budget.
        var folder = Folder();
        await SeedAsync(folder, 1);
        var own = await LeftoverAsync(folder, 900);
        var temporary = Path.GetDirectoryName(own)!;
        var hash = ContentHash.Of(new byte[] { 7 }).Value;
        var guid = Guid.NewGuid().ToString("N");
        var kept = new[]
        {
            "owner-notes.txt",
            $"{guid}.raw",
            $"{hash.ToUpperInvariant()}.{guid}.raw",
            $"{hash}.{guid}.zip",
            $"{hash}.{guid}.raw.bak",
            $"{hash}.{guid[..31]}.raw",
        }.Select(name => Path.Combine(temporary, name)).ToArray();
        foreach (var path in kept)
            await File.WriteAllBytesAsync(path, new byte[100]);
        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000, AppearanceCacheMode.HandsOff);
        Assert.Equal(1 + kept.Length, cache.Usage.LeftoverTemporaryFiles);

        var trim = await cache.RemoveLeftoverTemporaryFilesAsync();

        Assert.Equal(1, trim.Removed);
        Assert.Equal(900, trim.RemovedBytes);
        Assert.False(File.Exists(own));
        Assert.All(kept, path => Assert.True(File.Exists(path), path));
        Assert.Equal(kept.Length, cache.Usage.LeftoverTemporaryFiles);
    }

    [Fact]
    public async Task AManagedCachesStartUpRemovesOnlyItsOwnTemporaryNames()
    {
        // The same naming rules apply at startup.
        var folder = Folder();
        await SeedAsync(folder, 1);
        var own = await LeftoverAsync(folder, 900);
        var temporary = Path.GetDirectoryName(own)!;
        var guid = Guid.NewGuid().ToString("N");
        var kept = new[]
        {
            "partial.tmp",
            $"{guid}.raw",
            $"{ContentHash.Of(new byte[] { 8 }).Value}.{guid}.part",
        }.Select(name => Path.Combine(temporary, name)).ToArray();
        foreach (var path in kept)
            await File.WriteAllBytesAsync(path, new byte[100]);

        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000, AppearanceCacheMode.Managed);

        Assert.False(File.Exists(own));
        Assert.All(kept, path => Assert.True(File.Exists(path), path));
        Assert.Equal(kept.Length, cache.Usage.LeftoverTemporaryFiles);
    }

    [Fact]
    public async Task ATrimRunningWhenTheCacheIsMadeHandsOffHasEndedWhenThatReturnsAndNoneFollows()
    {
        // The switch makes the old cache hands-off before its commit; a trim already deleting
        // holds the eviction gate, so it ends first, and nothing is deleted after the hands-off returns.
        var folder = Folder();
        await SeedAsync(folder, 3);
        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000);
        using var inDelete = new SemaphoreSlim(0);
        using var resume = new SemaphoreSlim(0);
        var paused = 0;
        cache.EvictHook = _ =>
        {
            if (Interlocked.Exchange(ref paused, 1) == 0)
            {
                inDelete.Release();
                resume.Wait(TimeSpan.FromSeconds(30));
            }
        };
        var trim = Task.Run(() => cache.SetLimitForTestsAsync(10_000));
        Assert.True(await inDelete.WaitAsync(TimeSpan.FromSeconds(30)));

        var handsOff = cache.MakeHandsOffAsync();
        await Task.Delay(50);
        Assert.False(handsOff.IsCompleted);
        resume.Release();
        Assert.Equal(AppearanceCacheMode.Managed, await handsOff);
        // The trim's deletions were all made before the hands-off returned (it held the gate); its task finishes just after.
        Assert.Equal(2, (await trim.WaitAsync(TimeSpan.FromSeconds(30))).Removed);

        var after = Snapshot(folder);
        await cache.SetLimitForTestsAsync(1);
        await cache.RefreshAsync();
        await cache.TrimTask;
        Assert.Equal(after, Snapshot(folder));

        // A switch that does not commit restores the mode, and trimming resumes.
        await cache.RestoreModeAsync(AppearanceCacheMode.Managed);
        Assert.Equal(AppearanceCacheMode.Managed, cache.Mode);
        Assert.Equal(1, (await cache.SetLimitForTestsAsync(1)).Removed);
    }

    [Fact]
    public async Task LettingRscManageRestoresTrimmingAndRemovalOfDamagedEntries()
    {
        var folder = Folder();
        var blobs = await SeedAsync(folder, 3);
        var setup = AppearanceBlobCache.CreateForTests(folder, 1_000_000);
        var damagedPath = setup.PathOf(ContentHash.Of(blobs[0]));
        await File.WriteAllBytesAsync(damagedPath, RandomNumberGenerator.GetBytes(10_000));
        for (var index = 0; index < blobs.Length; index++)
            File.SetLastWriteTimeUtc(setup.PathOf(ContentHash.Of(blobs[index])), new DateTime(2020, 1, 1 + index, 0, 0, 0, DateTimeKind.Utc));
        var cache = AppearanceBlobCache.CreateForTests(folder, 20_000, AppearanceCacheMode.HandsOff);
        Assert.Equal(AppearanceCacheState.Damaged, (await cache.TryGetAsync(Ref(blobs[0]))).State);
        Assert.Equal(10_000, cache.BytesAboveLimit);

        var trim = await cache.ManageAsync();

        Assert.Equal(AppearanceCacheMode.Managed, cache.Mode);
        Assert.Equal(1, trim.Removed);
        Assert.Equal(0, cache.Usage.DamagedEntries);
        Assert.Equal(0, cache.BytesAboveLimit);
        // Verification removes a damaged entry again, as today.
        await File.WriteAllBytesAsync(cache.PathOf(ContentHash.Of(blobs[2])), RandomNumberGenerator.GetBytes(10_000));
        cache.Distrust(ContentHash.Of(blobs[2]));
        Assert.Equal(AppearanceCacheState.Missing, (await cache.TryGetAsync(Ref(blobs[2]))).State);
        Assert.False(File.Exists(cache.PathOf(ContentHash.Of(blobs[2]))));
    }

    [Fact]
    public async Task ARebuildCountsFilesAddedAndRemovedByHandAndReHashesAReplacedFile()
    {
        var folder = Folder();
        var blobs = await SeedAsync(folder, 2);
        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000, AppearanceCacheMode.HandsOff);
        Assert.Equal(AppearanceCacheState.Present, (await cache.TryGetAsync(Ref(blobs[0]))).State);
        Assert.Equal(AppearanceCacheState.Present, (await cache.TryGetAsync(Ref(blobs[1]))).State);

        // By hand: one entry removed, one replaced at the same size, one copied in.
        File.Delete(cache.PathOf(ContentHash.Of(blobs[1])));
        await File.WriteAllBytesAsync(cache.PathOf(ContentHash.Of(blobs[0])), RandomNumberGenerator.GetBytes(10_000));
        var added = RandomNumberGenerator.GetBytes(7_000);
        var addedPath = cache.PathOf(ContentHash.Of(added));
        Directory.CreateDirectory(Path.GetDirectoryName(addedPath)!);
        await File.WriteAllBytesAsync(addedPath, added);
        var before = Snapshot(folder);

        var rebuilt = await cache.RebuildIndexAsync(AppearanceBlobCache.RebuildBound);

        Assert.True(rebuilt.Complete);
        Assert.Null(rebuilt.Reason);
        Assert.Equal(17_000, rebuilt.Usage.StoredBytes);
        Assert.Equal(2, rebuilt.Usage.Entries);
        Assert.False(rebuilt.Usage.AccountingIncomplete);
        // The replaced file is hashed again: kept and marked damaged, not trusted.
        Assert.Equal(AppearanceCacheState.Damaged, (await cache.TryGetAsync(Ref(blobs[0]))).State);
        Assert.Equal(AppearanceCacheState.Present, (await cache.TryGetAsync(Ref(added))).State);
        Assert.Equal(before, Snapshot(folder, keepTimes: false));
    }

    [Fact]
    public async Task ARebuildThatDoesNotFinishRefusesEveryNewReservationUntilACompleteRecount()
    {
        var folder = Folder();
        var blobs = await SeedAsync(folder, 1);
        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000, AppearanceCacheMode.HandsOff);
        var granted = await cache.ReserveAsync(1_000);
        Assert.NotNull(granted);
        // Copied in by hand: the old index undercounts it.
        var added = RandomNumberGenerator.GetBytes(9_000);
        var addedPath = cache.PathOf(ContentHash.Of(added));
        Directory.CreateDirectory(Path.GetDirectoryName(addedPath)!);
        await File.WriteAllBytesAsync(addedPath, added);

        // The listing stalls past the time bound: nothing is swapped.
        var stalled = new TaskCompletionSource();
        cache.RebuildListingHook = async token =>
        {
            stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        var timedOut = await cache.RebuildIndexAsync(TimeSpan.FromMilliseconds(50));
        Assert.False(timedOut.Complete);
        Assert.Equal("the time limit was reached", timedOut.Reason);
        Assert.True(cache.Usage.AccountingIncomplete);
        Assert.Equal(10_000, cache.Usage.StoredBytes);
        // Cancelled by the owner: the same.
        stalled = new TaskCompletionSource();
        using (var cancel = new CancellationTokenSource())
        {
            var cancelling = cache.RebuildIndexAsync(AppearanceBlobCache.RebuildBound, cancel.Token);
            await stalled.Task;
            cancel.Cancel();
            var outcome = await cancelling;
            Assert.False(outcome.Complete);
            Assert.Equal("cancelled", outcome.Reason);
        }
        Assert.True(cache.Usage.AccountingIncomplete);
        cache.RebuildListingHook = null;

        // Every new reservation is refused: downloads, uploads and shares alike.
        Assert.Equal(AppearanceCacheReserveStatus.Incomplete, (await cache.TryReserveAsync(1)).Status);
        Assert.Null(await cache.ReserveAsync(1));
        var extra = RandomNumberGenerator.GetBytes(1_000);
        Assert.Equal(AppearanceCacheStoreStatus.Incomplete, (await cache.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(extra)), Ref(extra))).Status);
        // A file already there is still found.
        Assert.Equal(AppearanceCacheStoreStatus.AlreadyPresent, (await cache.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(blobs[0])), Ref(blobs[0]))).Status);
        // The reservation granted before is unaffected.
        granted!.Dispose();

        var complete = await cache.RebuildIndexAsync(AppearanceBlobCache.RebuildBound);
        Assert.True(complete.Complete);
        Assert.False(cache.Usage.AccountingIncomplete);
        Assert.Equal(19_000, cache.Usage.StoredBytes);
        Assert.Equal(AppearanceCacheReserveStatus.Reserved, (await cache.TryReserveAsync(1)).Status);
    }

    [Fact]
    public async Task AReservationArrivingDuringARebuildIsDecidedByItsOutcome()
    {
        var folder = Folder();
        await SeedAsync(folder, 1);
        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000, AppearanceCacheMode.HandsOff);
        // The rebuild holds the eviction gate; a reservation made meanwhile waits for it.
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        cache.RebuildListingHook = async _ =>
        {
            reached.TrySetResult();
            await gate.Task;
        };
        var rebuild = cache.RebuildIndexAsync(AppearanceBlobCache.RebuildBound);
        await reached.Task;
        var reservation = cache.TryReserveAsync(1_000);
        Assert.False(reservation.IsCompleted);
        Assert.True(cache.Usage.AccountingIncomplete);
        gate.SetResult();
        Assert.True((await rebuild).Complete);
        var (status, granted) = await reservation;
        Assert.Equal(AppearanceCacheReserveStatus.Reserved, status);
        granted!.Dispose();
    }

    [Fact]
    public async Task ADownloadPublishedDuringARebuildStaysCountedExactly()
    {
        var folder = Folder();
        await SeedAsync(folder, 1);
        var cache = AppearanceBlobCache.CreateForTests(folder, 1_000_000, AppearanceCacheMode.HandsOff);
        var reservation = await cache.ReserveAsync(8_000);
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        cache.RebuildListingHook = async _ =>
        {
            reached.TrySetResult();
            await gate.Task;
        };
        var rebuild = cache.RebuildIndexAsync(AppearanceBlobCache.RebuildBound);
        await reached.Task;

        // Published after the listing began (the listing ran before the hook): merged, not dropped.
        var late = RandomNumberGenerator.GetBytes(8_000);
        reservation!.Dispose();
        cache.IndexForTests(late);
        gate.SetResult();
        Assert.True((await rebuild).Complete);
        Assert.Equal(18_000, cache.Usage.StoredBytes);
        Assert.Equal(2, cache.Usage.Entries);
    }

    private async Task<byte[][]> SeedAsync(string folder, int count)
    {
        var setup = AppearanceBlobCache.CreateForTests(folder, 1_000_000);
        var blobs = Enumerable.Range(0, count).Select(_ => RandomNumberGenerator.GetBytes(10_000)).ToArray();
        foreach (var blob in blobs)
            Assert.Equal(AppearanceCacheStoreStatus.Stored, (await setup.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(blob)), Ref(blob))).Status);
        return blobs;
    }

    private static async Task<string> LeftoverAsync(string folder, int bytes)
    {
        var temporary = Path.Combine(folder, AppearanceBlobCache.FormatFolder, AppearanceBlobCache.TemporaryFolder);
        Directory.CreateDirectory(temporary);
        // A name the cache makes (a hash, a GUID and a kind): only such names are removed by an explicit action.
        var path = Path.Combine(temporary, $"{ContentHash.Of(RandomNumberGenerator.GetBytes(8)).Value}.{Guid.NewGuid():N}.raw");
        await File.WriteAllBytesAsync(path, new byte[bytes]);
        return path;
    }

    /// <summary>Every file below <paramref name="folder"/>: its size and hash (and last-write time unless told otherwise).</summary>
    private static string Snapshot(string folder, bool keepTimes = false)
    {
        var lines = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(file =>
            {
                var bytes = File.ReadAllBytes(file);
                var time = keepTimes ? $" {File.GetLastWriteTimeUtc(file):O}" : "";
                return $"{Path.GetRelativePath(folder, file)} {bytes.Length} {Convert.ToHexString(SHA256.HashData(bytes))}{time}";
            });
        return string.Join('\n', lines);
    }

    private string Folder()
    {
        var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
