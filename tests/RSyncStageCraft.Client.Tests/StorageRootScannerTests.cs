using System.Security.Cryptography;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;
using static RSyncStageCraft.Tests.TestEnvelopes;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The read-only scanner. Every test checks that the
/// scan created, wrote and deleted nothing.
/// </summary>
public sealed class StorageRootScannerTests : IDisposable
{
    private static readonly HumanCatalogueProcess Game = new(4600, 638_000_000_000_000_031);
    private static readonly HumanCatalogueProcess Other = new(4601, 638_000_000_000_000_032);

    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-root-scanner", Guid.NewGuid().ToString("N"));
    private readonly StorageLayout layout;

    public StorageRootScannerTests()
    {
        layout = new StorageLayout(Path.Combine(root, "config"));
        Directory.CreateDirectory(layout.ConfigDirectory);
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

    [Fact]
    public void AnEmptyFolderIsManagedAndWouldGainOnlyRscsLayout()
    {
        var data = Data("empty");
        Directory.CreateDirectory(data);
        var before = Snapshot(data);

        var result = Scanner().Scan(data, 10_000, claimed: false, StorageRootScanner.DefaultBound, CancellationToken.None);

        Assert.True(result.Complete);
        Assert.False(result.HoldsOwnerContent);
        Assert.Equal(StorageRootMode.Managed, result.WillBeMode);
        Assert.True(result.WillCreateSavedLooks);
        Assert.True(result.WillCreateDownloadCache);
        Assert.True(result.WillClaim);
        Assert.Contains("Nothing will be moved, copied or deleted.", result.Describe(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(data));
    }

    [Fact]
    public void AScanAtTheDefaultCacheLimitStatesTheOwnersTwentyGiB()
    {
        // Settings' scan, a switch's preview and the prospective session all pass AppearanceBlobCache.DefaultLimitBytes.
        var data = Data("default-limit");
        Directory.CreateDirectory(data);
        var before = Snapshot(data);

        var result = Scanner().Scan(data, AppearanceBlobCache.DefaultLimitBytes, claimed: false, StorageRootScanner.DefaultBound, CancellationToken.None);

        Assert.True(result.Complete);
        Assert.Equal(21_474_836_480L, result.CacheLimitBytes);
        Assert.False(result.OverLimit);
        // The scan formats in the current culture, as Settings shows it ("20.0" or "20,0").
        Assert.Contains($"within the {20.0:0.0} GiB limit", result.Describe(), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot(data));
    }

    [Fact]
    public async Task RscsOwnEmptyLayoutIsNotOwnerContent()
    {
        var data = Data("layout");
        _ = new HumanCatalogueStore(Path.Combine(data, StorageLayout.CatalogueFolder));
        File.WriteAllText(Path.Combine(data, StorageLayout.CatalogueFolder, StorageLayout.CatalogueIdFile), new string('c', 32));
        _ = AppearanceBlobCache.CreateForTests(Path.Combine(data, StorageLayout.CacheFolder), 10_000);
        await File.WriteAllTextAsync(Path.Combine(data, StorageLayout.RootOwnerFile), "owner");
        await File.WriteAllBytesAsync(Path.Combine(data, FileStorageLocks.RootFile), []);

        var result = Scanner().Scan(data, 10_000, claimed: true, StorageRootScanner.DefaultBound, CancellationToken.None);

        Assert.True(result.Complete);
        Assert.False(result.HoldsOwnerContent);
        Assert.Equal(new string('c', 32), result.CatalogueId);
        Assert.False(result.WillCreateSavedLooks);
        Assert.False(result.WillClaim);
    }

    [Fact]
    public async Task EveryCountIsMadeAndTheRootIsHandsOff()
    {
        var data = Data("full");
        var cacheRoot = Path.Combine(data, StorageLayout.CacheFolder);
        var setup = AppearanceBlobCache.CreateForTests(cacheRoot, 1_000_000);
        foreach (var blob in Enumerable.Range(0, 3).Select(_ => RandomNumberGenerator.GetBytes(4_000)))
            await setup.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(blob)), Ref(blob));
        await File.WriteAllBytesAsync(Path.Combine(setup.TemporaryDirectory, "left.raw"), new byte[500]);
        await File.WriteAllBytesAsync(Path.Combine(setup.BlobsDirectory, "notes.txt"), new byte[70]);
        var catalogue = Path.Combine(data, StorageLayout.CatalogueFolder);
        Directory.CreateDirectory(catalogue);
        Assert.True(HumanCatalogueJournal.TryWrite(catalogue, Other, [new string('d', 64)]));
        var before = Snapshot(data);
        var presence = new JournalCleanupFakes(_ => ProcessPresence.Absent);

        var result = new StorageRootScanner(layout, Game, presence).Scan(data, 10_000, claimed: false, StorageRootScanner.DefaultBound, CancellationToken.None);

        Assert.True(result.Complete);
        Assert.Equal(3, result.CacheEntries);
        Assert.Equal(12_000, result.CacheBytes);
        Assert.Equal(1, result.LeftoverTemporaryFiles);
        Assert.Equal(500, result.LeftoverTemporaryBytes);
        Assert.Equal(1, result.ForeignFiles);
        Assert.Equal(70, result.ForeignBytes);
        Assert.True(result.OverLimit);
        Assert.Equal(StorageScanRetention.Stale, result.Retention);
        Assert.Equal(Other.Id, result.RetentionProcessId);
        Assert.True(result.HoldsOwnerContent);
        Assert.Equal(StorageRootMode.HandsOff, result.WillBeMode);
        Assert.Contains("RSC will not delete anything here", result.Describe(), StringComparison.Ordinal);
        Assert.Contains("over the", result.Describe(), StringComparison.Ordinal);
        Assert.Equal(0, presence.Deletes);
        Assert.Equal(before, Snapshot(data));
    }

    [Fact]
    public async Task ALinkedFormatFolderIsCountedAndNeverWalkedThrough()
    {
        // Download-cache/v1 as a link is counted as one link; nothing behind it is read.
        var outside = Data("outside");
        var setup = AppearanceBlobCache.CreateForTests(outside, 1_000_000);
        var blob = RandomNumberGenerator.GetBytes(4_000);
        await setup.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(blob)), Ref(blob));
        var data = Data("linked");
        var cacheRoot = Path.Combine(data, StorageLayout.CacheFolder);
        Directory.CreateDirectory(cacheRoot);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(cacheRoot, AppearanceBlobCache.FormatFolder), Path.Combine(outside, AppearanceBlobCache.FormatFolder));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // This machine does not allow a folder link to be made without elevation; nothing to check here.
            return;
        }
        var read = new List<string>();
        var scanner = Scanner();
        scanner.BeforeFile = read.Add;

        var result = scanner.Scan(data, 1_000_000, claimed: false, StorageRootScanner.DefaultBound, CancellationToken.None);

        Assert.True(result.Complete);
        Assert.Equal(1, result.LinkEntries);
        Assert.Equal(0, result.CacheEntries);
        Assert.True(result.HoldsOwnerContent);
        Assert.DoesNotContain(read, path => path.StartsWith(Path.Combine(cacheRoot, AppearanceBlobCache.FormatFolder) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ARecordedModeIsKeptWhateverTheFolderHolds()
    {
        var data = Data("recorded");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "owner.txt"), "x");
        Assert.True(StorageRootModes.Set(layout, data, StorageRootMode.Managed, DateTime.UtcNow));

        var result = Scanner().Scan(data, 10_000, claimed: true, StorageRootScanner.DefaultBound, CancellationToken.None);

        Assert.True(result.HoldsOwnerContent);
        Assert.Equal(StorageRootMode.Managed, result.RecordedMode);
        Assert.Equal(StorageRootMode.Managed, result.WillBeMode);
    }

    [Fact]
    public void ALookWithAMissingFileIsCountedAsNotUsable()
    {
        var data = Data("looks");
        var catalogue = Path.Combine(data, StorageLayout.CatalogueFolder);
        var fixture = HumanCatalogueFixture.Create();
        try
        {
            foreach (var file in Directory.EnumerateFiles(fixture.Root, "*", SearchOption.AllDirectories))
            {
                var copy = Path.Combine(catalogue, Path.GetRelativePath(fixture.Root, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
        }
        finally
        {
            Directory.Delete(fixture.Folder, recursive: true);
        }
        var result = Scanner().Scan(data, 10_000, claimed: true, StorageRootScanner.DefaultBound, CancellationToken.None);
        Assert.True(result.Complete);
        Assert.Equal(1, result.SavedLooks);
        Assert.Equal(1, result.UsableLooks);

        File.Delete(Directory.EnumerateFiles(Path.Combine(catalogue, "blobs"), "*" + ".blob").First());
        result = Scanner().Scan(data, 10_000, claimed: true, StorageRootScanner.DefaultBound, CancellationToken.None);
        Assert.Equal(1, result.SavedLooks);
        Assert.Equal(0, result.UsableLooks);
        Assert.Equal(1, result.LooksWithMissingFiles);
    }

    [Fact]
    public async Task AnotherProgramMayRenameAndDeleteFilesDuringAScan()
    {
        var data = Data("busy");
        var setup = AppearanceBlobCache.CreateForTests(Path.Combine(data, StorageLayout.CacheFolder), 1_000_000);
        var paths = new List<string>();
        foreach (var blob in Enumerable.Range(0, 4).Select(_ => RandomNumberGenerator.GetBytes(1_000)))
        {
            await setup.StoreEnvelopeAsync(new MemoryStream(RawEnvelope(blob)), Ref(blob));
            paths.Add(setup.PathOf(ContentHash.Of(blob)));
        }
        var scanner = Scanner();
        var touched = false;
        scanner.BeforeFile = _ =>
        {
            if (touched)
                return;
            touched = true;
            File.Move(paths[0], paths[0] + ".renamed");
            File.Delete(paths[1]);
        };

        var result = scanner.Scan(data, 1_000_000, claimed: true, StorageRootScanner.DefaultBound, CancellationToken.None);

        Assert.True(touched);
        Assert.False(File.Exists(paths[1]));
        Assert.True(File.Exists(paths[0] + ".renamed"));
        Assert.True(result.CacheEntries is >= 2 and <= 4);
    }

    [Fact]
    public void AScanThatStopsEarlySaysSoAndCountsAsOwnerContent()
    {
        var data = Data("stopped");
        Directory.CreateDirectory(Path.Combine(data, StorageLayout.CacheFolder));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        var cancelled = Scanner().Scan(data, 10_000, claimed: true, StorageRootScanner.DefaultBound, cancel.Token);
        var timedOut = Scanner().Scan(data, 10_000, claimed: true, TimeSpan.FromTicks(-1), CancellationToken.None);

        Assert.False(cancelled.Complete);
        Assert.Equal("cancelled", cancelled.IncompleteReason);
        Assert.False(timedOut.Complete);
        Assert.Equal("the time limit was reached", timedOut.IncompleteReason);
        foreach (var result in new[] { cancelled, timedOut })
        {
            Assert.True(result.HoldsOwnerContent);
            Assert.False(result.OverLimit);
            Assert.StartsWith("Scan incomplete", result.Describe(), StringComparison.Ordinal);
            Assert.DoesNotContain("within the", result.Describe(), StringComparison.Ordinal);
            Assert.DoesNotContain("usable", result.Describe(), StringComparison.Ordinal);
        }
    }

    private StorageRootScanner Scanner() => new(layout, Game, new JournalCleanupFakes(_ => ProcessPresence.Present));

    private string Data(string name) => Path.Combine(root, "roots", name);

    private static string Snapshot(string folder)
    {
        if (!Directory.Exists(folder))
            return "";
        var lines = Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(entry => File.Exists(entry)
                ? $"{Path.GetRelativePath(folder, entry)} {new FileInfo(entry).Length} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry)))} {File.GetLastWriteTimeUtc(entry):O}"
                : Path.GetRelativePath(folder, entry) + "/");
        return string.Join('\n', lines);
    }
}
