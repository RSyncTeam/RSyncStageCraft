using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The root-mode record in the settings folder, the
/// saved-looks store's clean-up only on a managed root, and a stale retention record kept at a
/// hands-off root until the owner's explicit clear.
/// </summary>
public sealed class StorageRootModeTests : IDisposable
{
    private static readonly HumanCatalogueProcess Game = new(4500, 638_000_000_000_000_021);
    private static readonly HumanCatalogueProcess Gone = new(4501, 638_000_000_000_000_022);

    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-root-modes", Guid.NewGuid().ToString("N"));
    private readonly StorageLayout layout;

    public StorageRootModeTests()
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
    public void AnUnrecordedRootAndTheDefaultLocationAreManaged()
    {
        Assert.Equal(StorageRootMode.Managed, StorageRootModes.ModeOf(layout, null));
        Assert.Equal(StorageRootMode.Managed, StorageRootModes.ModeOf(layout, Data("a")));
        Assert.Null(StorageRootModes.Recorded(layout, Data("a")));
        Assert.False(File.Exists(layout.RootModesPath));
    }

    [Fact]
    public void AModeIsDecidedOnceAndKeptUntilSetExplicitly()
    {
        var a = Data("a");
        Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.RecordIfAbsent(layout, a, StorageRootMode.HandsOff, DateTime.UtcNow));
        // Chosen again later, even with RSC's empty layout only: the recorded mode stays.
        Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.RecordIfAbsent(layout, a, StorageRootMode.Managed, DateTime.UtcNow));
        Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.ModeOf(layout, a));
        Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.ModeOf(layout, a + Path.DirectorySeparatorChar));

        // "Let RSC manage this data root".
        Assert.True(StorageRootModes.Set(layout, a, StorageRootMode.Managed, DateTime.UtcNow));
        Assert.Equal(StorageRootMode.Managed, StorageRootModes.ModeOf(layout, a));
        Assert.Equal(StorageRootMode.Managed, StorageRootModes.Recorded(layout, a));
        // The record lives in the settings folder only.
        Assert.False(Directory.Exists(a));
    }

    [Fact]
    public void AnUnreadableRecordMakesEveryRootHandsOffAndIsNeverWrittenOver()
    {
        File.WriteAllText(layout.RootModesPath, "{ not json");
        var before = File.ReadAllBytes(layout.RootModesPath);

        Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.ModeOf(layout, Data("a")));
        Assert.Equal(StorageRootMode.Managed, StorageRootModes.ModeOf(layout, null));
        Assert.Null(StorageRootModes.RecordIfAbsent(layout, Data("a"), StorageRootMode.Managed, DateTime.UtcNow));
        Assert.False(StorageRootModes.Set(layout, Data("a"), StorageRootMode.Managed, DateTime.UtcNow));
        Assert.Equal(before, File.ReadAllBytes(layout.RootModesPath));
    }

    [Fact]
    public async Task CompetingWritesNeverLoseAHandsOffEntry()
    {
        // Each write is one read-modify-write under the record lock, so concurrent switches and
        // "Let RSC manage this data root" calls never lose another root's entry.
        var roots = Enumerable.Range(0, 16).Select(index => Data("compete" + index)).ToArray();
        var managed = Data("managed-later");
        Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.RecordIfAbsent(layout, managed, StorageRootMode.HandsOff, DateTime.UtcNow));
        using var start = new ManualResetEventSlim();
        var writers = roots.Select(path => Task.Run(() =>
        {
            start.Wait();
            return StorageRootModes.RecordIfAbsent(layout, path, StorageRootMode.HandsOff, DateTime.UtcNow);
        })).Append(Task.Run(() =>
        {
            start.Wait();
            return StorageRootModes.Set(layout, managed, StorageRootMode.Managed, DateTime.UtcNow) ? StorageRootMode.Managed : (StorageRootMode?)null;
        })).ToArray();
        start.Set();
        var results = await Task.WhenAll(writers);

        Assert.All(results, result => Assert.NotNull(result));
        Assert.All(roots, path => Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.Recorded(layout, path)));
        Assert.Equal(StorageRootMode.Managed, StorageRootModes.Recorded(layout, managed));
    }

    [Fact]
    public async Task AWriteWaitsForTheRecordLockAndWritesOnceItIsFree()
    {
        var a = Data("waits");
        var held = new FileStorageLocks(layout).TryRecord();
        Assert.NotNull(held);
        var writer = Task.Run(() => StorageRootModes.RecordIfAbsent(layout, a, StorageRootMode.HandsOff, DateTime.UtcNow));
        await Task.Delay(200);
        Assert.False(writer.IsCompleted);
        Assert.Null(StorageRootModes.Recorded(layout, a));
        held!.Dispose();
        Assert.Equal(StorageRootMode.HandsOff, await writer);
        Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.Recorded(layout, a));
    }

    [Fact]
    public void HandsOffRecordsAreNeverDroppedWhenTheListIsFull()
    {
        var protectedRoot = Data("protected");
        Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.RecordIfAbsent(layout, protectedRoot, StorageRootMode.HandsOff, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        for (var index = 0; index < StorageRootModeList.MaximumEntries + 5; index++)
            Assert.Equal(StorageRootMode.Managed, StorageRootModes.RecordIfAbsent(layout, Data("m" + index), StorageRootMode.Managed, DateTime.UtcNow.AddSeconds(index)));
        Assert.Equal(StorageRootMode.HandsOff, StorageRootModes.ModeOf(layout, protectedRoot));
    }

    [Fact]
    public void AStoreOnAHandsOffRootKeepsItsLeftoverTemporaryFilesUntilAskedToRemoveThem()
    {
        var catalogue = Path.Combine(root, "data", "saved-looks");
        _ = new HumanCatalogueStore(catalogue);
        // Delete only recognized RSC temporary files. Preserve the unrelated file.
        var guid = Guid.NewGuid().ToString("N");
        var blobLeftover = Path.Combine(catalogue, "blobs", new string('a', 64) + "." + guid + ".tmp");
        var entryLeftover = Path.Combine(catalogue, "entries", guid + "." + guid + ".tmp");
        var foreign = Path.Combine(catalogue, "blobs", "abc.0123.tmp");
        var owners = Path.Combine(catalogue, "blobs", "owner-file.txt");
        File.WriteAllBytes(blobLeftover, [1]);
        File.WriteAllBytes(entryLeftover, [2]);
        File.WriteAllBytes(foreign, [4]);
        File.WriteAllBytes(owners, [3]);

        var handsOff = new HumanCatalogueStore(catalogue, HumanCatalogueStore.DefaultLimitBytes, removeLeftovers: false);
        Assert.True(File.Exists(blobLeftover));
        Assert.True(File.Exists(entryLeftover));
        Assert.Equal(3, handsOff.LeftoverTemporaryFiles().Count);
        Assert.Equal(2, handsOff.LeftoverTemporaryFiles(ownNamesOnly: true).Count);

        Assert.Equal(2, handsOff.RemoveLeftoverTemporaryFiles());
        Assert.False(File.Exists(blobLeftover));
        Assert.False(File.Exists(entryLeftover));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(owners));
    }

    [Fact]
    public void OwnNamesOnlyRemovesTheStoresOwnTemporaryNamesInBothFoldersAndKeepsEveryOther()
    {
        // An explicit removal and a switch's clean-up take only the names the store makes
        // (a blob's hash or an entry id, then a GUID, then .tmp), never another program's or an uncertain .tmp.
        var catalogue = Path.Combine(root, "data", "saved-looks");
        _ = new HumanCatalogueStore(catalogue);
        var guid = Guid.NewGuid().ToString("N");
        var ownBlob = Path.Combine(catalogue, "blobs", new string('c', 64) + "." + guid + ".tmp");
        var ownEntry = Path.Combine(catalogue, "entries", Guid.NewGuid().ToString("N") + "." + guid + ".tmp");
        var kept = new[]
        {
            Path.Combine(catalogue, "blobs", "abc.0123.tmp"),
            Path.Combine(catalogue, "blobs", "notes.tmp"),
            Path.Combine(catalogue, "blobs", new string('E', 64) + "." + guid + ".tmp"),
            // An entry id's length in the blobs folder, and a hash's length in the entries folder: not a name either makes.
            Path.Combine(catalogue, "blobs", Guid.NewGuid().ToString("N") + "." + guid + ".tmp"),
            Path.Combine(catalogue, "entries", new string('d', 64) + "." + guid + ".tmp"),
            Path.Combine(catalogue, "entries", "def.4567.tmp"),
        };
        foreach (var path in kept.Append(ownBlob).Append(ownEntry))
            File.WriteAllBytes(path, [1]);

        var store = new HumanCatalogueStore(catalogue, HumanCatalogueStore.DefaultLimitBytes, removeLeftovers: false);
        Assert.Equal(2, store.LeftoverTemporaryFiles(ownNamesOnly: true).Count);
        Assert.Equal(2, store.RemoveLeftoverTemporaryFiles());
        Assert.False(File.Exists(ownBlob));
        Assert.False(File.Exists(ownEntry));
        Assert.All(kept, path => Assert.True(File.Exists(path), path));
    }

    [Fact]
    public void AStoreOnAManagedRootStillRemovesItsOwnLeftoversAtConstructionAndKeepsForeignOnes()
    {
        // Start-up removes RSC's own names only.
        var catalogue = Path.Combine(root, "data", "saved-looks");
        _ = new HumanCatalogueStore(catalogue);
        var leftover = Path.Combine(catalogue, "blobs", new string('b', 64) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        var foreign = new[]
        {
            Path.Combine(catalogue, "blobs", "abc.0123.tmp"),
            Path.Combine(catalogue, "entries", "partial.tmp"),
        };
        File.WriteAllBytes(leftover, [1]);
        foreach (var path in foreign)
            File.WriteAllBytes(path, [2]);

        _ = new HumanCatalogueStore(catalogue);

        Assert.False(File.Exists(leftover));
        Assert.All(foreign, path => Assert.True(File.Exists(path), path));
    }

    [Fact]
    public void AStaleRetentionRecordIsKeptWhenItMayNotBeClearedAndClearedOnlyByTheExplicitAction()
    {
        var catalogue = Path.Combine(root, "data", "saved-looks");
        Directory.CreateDirectory(catalogue);
        var file = Path.Combine(catalogue, HumanCatalogueJournal.FileName);
        Assert.True(HumanCatalogueJournal.TryWrite(catalogue, Gone, [new string('a', 64)]));
        var fakes = new JournalCleanupFakes(_ => ProcessPresence.Absent);

        Assert.Equal(HumanCatalogueJournalState.Foreign, HumanCatalogueJournal.AtLoad(catalogue, Game, fakes.Cleanup, mayClear: false, out _));
        Assert.True(File.Exists(file));
        Assert.Equal(0, fakes.Deletes);
        Assert.True(HumanCatalogueJournal.IsStale(catalogue, Game, fakes.Cleanup));
        Assert.True(File.Exists(file));

        Assert.Equal(HumanCatalogueJournalState.Cleared, HumanCatalogueJournal.ClearStale(catalogue, Game, fakes.Cleanup));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void ARecordWhoseProcessMayStillRunIsNeverStale()
    {
        var catalogue = Path.Combine(root, "data", "saved-looks");
        Directory.CreateDirectory(catalogue);
        Assert.True(HumanCatalogueJournal.TryWrite(catalogue, Gone, [new string('b', 64)]));
        var fakes = new JournalCleanupFakes(_ => ProcessPresence.Present);

        Assert.False(HumanCatalogueJournal.IsStale(catalogue, Game, fakes.Cleanup));
        Assert.Equal(HumanCatalogueJournalState.Foreign, HumanCatalogueJournal.ClearStale(catalogue, Game, fakes.Cleanup));
        Assert.True(File.Exists(Path.Combine(catalogue, HumanCatalogueJournal.FileName)));
    }

    private string Data(string name) => Path.Combine(root, "roots", name);
}
