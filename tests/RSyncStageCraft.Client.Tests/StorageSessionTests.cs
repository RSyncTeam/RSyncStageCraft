using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// Sessions, their uses and
/// refusals, the source's current and draining sessions, and the hold sets
/// tagged with the session whose files they take.
/// </summary>
public sealed class StorageSessionTests : IDisposable
{
    private static readonly HumanCatalogueProcess Game = new(4700, 638_000_000_000_000_041);
    private static readonly HumanCatalogueProcess Other = new(4701, 638_000_000_000_000_042);

    private readonly string root = Path.Combine(Path.GetTempPath(), "rsc-sessions", Guid.NewGuid().ToString("N"));
    private readonly List<string> folders = [];

    public void Dispose()
    {
        foreach (var folder in folders.Append(root))
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A handle detached on purpose keeps its file open until the test process exits.
            }
        }
    }

    [Fact]
    public async Task AProspectiveSessionTakesNoUseAndLeavesItOnlyAtItsCommitStep()
    {
        var hold = new Hold();
        var session = Session("prospective", AppearanceCacheMode.Prospective, StorageRootMode.Managed, hold);
        // A name the store makes (a blob's hash and a GUID): a switch's clean-up removes only those.
        var leftover = Path.Combine(session.CatalogueRoot, "blobs",
            new string('a', 64) + "." + Guid.NewGuid().ToString("N") + HumanCatalogueStore.TemporaryExtension);
        var foreign = Path.Combine(session.CatalogueRoot, "blobs", "left" + HumanCatalogueStore.TemporaryExtension);
        Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
        await File.WriteAllBytesAsync(leftover, [1, 2, 3]);
        await File.WriteAllBytesAsync(foreign, [4]);

        Assert.True(session.Prospective);
        Assert.Null(session.TryUse());

        // A managed root: the clean-up a load runs at construction runs now, the store's leftover temporary files included.
        await session.LeaveProspectiveAsync();
        Assert.False(session.Prospective);
        Assert.Equal(AppearanceCacheMode.Managed, session.Cache.Mode);
        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(foreign));
        using (var use = session.TryUse())
        {
            Assert.NotNull(use);
            Assert.Equal(1, session.Uses);
        }
        Assert.Equal(0, session.Uses);

        session.Dispose();
        Assert.True(hold.Released);
        Assert.Null(session.TryUse());
    }

    [Fact]
    public void ASessionBuiltAsTheLoadBuildsItHasTheTwoSeparateTwentyGiBBudgets()
    {
        // The load and a switch's prospective session pass no store limit and the cache's default (StorageLocationRun).
        var session = Session("budgets", AppearanceCacheMode.Managed, StorageRootMode.Managed, new Hold());
        Assert.Equal(21_474_836_480L, session.Cache.LimitBytes);
        Assert.Equal(21_474_836_480L, session.Store().LimitBytes);
        session.Dispose();
    }

    [Fact]
    public async Task AHandsOffSessionNeverRemovesTheStoresLeftovers()
    {
        var session = Session("hands-off", AppearanceCacheMode.Prospective, StorageRootMode.HandsOff, new Hold());
        // A name the store makes, so only the root's mode keeps it.
        var leftover = Path.Combine(session.CatalogueRoot, "blobs",
            new string('b', 64) + "." + Guid.NewGuid().ToString("N") + HumanCatalogueStore.TemporaryExtension);
        Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
        await File.WriteAllBytesAsync(leftover, [1, 2, 3]);

        await session.LeaveProspectiveAsync();
        Assert.Equal(AppearanceCacheMode.HandsOff, session.Cache.Mode);
        _ = session.Store();
        Assert.True(File.Exists(leftover));
        session.Dispose();
    }

    [Fact]
    public async Task AHandsOffLoadThenManagedNeverCleansUpAtTheStoresFirstUse()
    {
        // Loaded hands-off (its store not made), then "Let RSC manage this data root", then the
        // store's first use. That use removes nothing: no foreign name, and not even RSC's own (only the load, a switch's
        // set-up or the explicit action removes those).
        var session = Session("hands-off-then-managed", AppearanceCacheMode.HandsOff, StorageRootMode.HandsOff, new Hold());
        var guid = Guid.NewGuid().ToString("N");
        var files = new[]
        {
            Path.Combine(session.CatalogueRoot, "blobs", new string('a', 64) + "." + guid + HumanCatalogueStore.TemporaryExtension),
            Path.Combine(session.CatalogueRoot, "blobs", "foreign" + HumanCatalogueStore.TemporaryExtension),
            Path.Combine(session.CatalogueRoot, "entries", guid + "." + guid + HumanCatalogueStore.TemporaryExtension),
            Path.Combine(session.CatalogueRoot, "entries", "notes.0123" + HumanCatalogueStore.TemporaryExtension),
        };
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(file, [1]);
        }

        await session.Cache.ManageAsync();
        Assert.Equal(AppearanceCacheMode.Managed, session.Cache.Mode);
        _ = session.Store();

        Assert.All(files, file => Assert.True(File.Exists(file), file));
        session.Dispose();
    }

    [Fact]
    public async Task AManagedLoadRemovesOnlyRscsOwnTemporaryNamesAndAHandsOffLoadNone()
    {
        // Own names only, at start-up too.
        foreach (var (name, cacheMode, mode, removed) in new[]
        {
            ("managed-load", AppearanceCacheMode.Managed, StorageRootMode.Managed, 2),
            ("hands-off-load", AppearanceCacheMode.HandsOff, StorageRootMode.HandsOff, 0),
        })
        {
            var session = Session(name, cacheMode, mode, new Hold());
            var guid = Guid.NewGuid().ToString("N");
            var own = new[]
            {
                Path.Combine(session.CatalogueRoot, "blobs", new string('c', 64) + "." + guid + HumanCatalogueStore.TemporaryExtension),
                Path.Combine(session.CatalogueRoot, "entries", guid + "." + guid + HumanCatalogueStore.TemporaryExtension),
            };
            var foreign = new[]
            {
                Path.Combine(session.CatalogueRoot, "blobs", "abc.0123" + HumanCatalogueStore.TemporaryExtension),
                Path.Combine(session.CatalogueRoot, "blobs", new string('E', 64) + "." + guid + HumanCatalogueStore.TemporaryExtension),
                Path.Combine(session.CatalogueRoot, "entries", new string('d', 64) + "." + guid + HumanCatalogueStore.TemporaryExtension),
                Path.Combine(session.CatalogueRoot, "entries", "partial" + HumanCatalogueStore.TemporaryExtension),
            };
            foreach (var file in own.Concat(foreign))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllBytesAsync(file, [1]);
            }

            Assert.Equal(removed, session.PrepareStoreAtLoad());

            Assert.All(own, file => Assert.Equal(removed == 0, File.Exists(file)));
            Assert.All(foreign, file => Assert.True(File.Exists(file), file));
            session.Dispose();
        }
    }

    [Fact]
    public async Task TheOldSessionDrainsUntilNothingUsesOrHoldsItAndItsStoreIsMadeHandsOff()
    {
        var source = new StorageSessionSource();
        Assert.Null(source.Capture());
        var oldHold = new Hold();
        var old = Session("old", AppearanceCacheMode.Managed, StorageRootMode.Managed, oldHold);
        Assert.Null(source.MakeCurrent(old));
        var changed = new List<StorageSession>();
        source.Changed += changed.Add;

        var inFlight = source.Capture();
        Assert.Same(old, inFlight!.Session);
        var next = Session("next", AppearanceCacheMode.Managed, StorageRootMode.Managed, new Hold());
        Assert.Same(old, source.MakeCurrent(next));
        await old.MakeHandsOffAsync();
        Assert.Equal(new[] { next }, changed);
        Assert.Same(next, source.Current);
        Assert.Equal(new[] { old }, source.Draining);

        // The old session's store, made only now, removes nothing.
        var leftover = Path.Combine(old.CatalogueRoot, "blobs",
            new string('f', 64) + "." + Guid.NewGuid().ToString("N") + HumanCatalogueStore.TemporaryExtension);
        Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
        await File.WriteAllBytesAsync(leftover, [1]);
        _ = old.Store();
        Assert.True(File.Exists(leftover));

        // A use, then a tagged hold set, keep it; once both are gone it is disposed and its root hold released.
        var holding = true;
        Assert.Equal(0, source.Sweep(_ => false));
        inFlight.Dispose();
        Assert.Equal(0, source.Sweep(session => holding && ReferenceEquals(session, old)));
        Assert.False(oldHold.Released);
        holding = false;
        Assert.Equal(1, source.Sweep(session => holding));
        Assert.True(oldHold.Released);
        Assert.True(old.Disposed);
        Assert.Empty(source.Draining);
        Assert.False(next.Disposed);

        // Unload: every session is handed back, and none is current.
        Assert.Equal(new[] { next }, source.Close());
        Assert.Null(source.Current);
        Assert.Throws<ObjectDisposedException>(() => source.MakeCurrent(next));
        next.Dispose();
    }

    [Fact]
    public async Task TheSweepAsksWhetherASessionHoldsOutsideTheSourcesLock()
    {
        // The caller's predicate takes its own lock, and another thread holding that lock may read Current.
        // With the predicate called inside the source's lock, the two would wait for each other.
        var source = new StorageSessionSource();
        var old = Session("swept-old", AppearanceCacheMode.Managed, StorageRootMode.Managed, new Hold());
        Assert.Null(source.MakeCurrent(old));
        var next = Session("swept-next", AppearanceCacheMode.Managed, StorageRootMode.Managed, new Hold());
        Assert.Same(old, source.MakeCurrent(next));
        // The read runs on another thread and signals an event (no blocking wait on a task: xUnit1031). The event lives for the
        // whole test and the reader is awaited after the sweep, so a reader held up by the lock regression this test looks for
        // still ends (once the sweep releases the lock) and sets a live event: the test then fails on its assertion, never with
        // an exception from a thread-pool callback.
        using var read = new ManualResetEventSlim();
        Task? reader = null;
        var readOnAnotherThread = false;
        var swept = source.Sweep(session =>
        {
            reader ??= Task.Run(() =>
            {
                _ = source.Current;
                read.Set();
            });
            readOnAnotherThread = read.Wait(TimeSpan.FromSeconds(10));
            return false;
        });
        // The reader is awaited before the other assertions. On a path that skips the await (the sweep throws, or the await
        // times out), a late Set() on the disposed event stays inside the reader's task.
        Assert.NotNull(reader);
        await reader.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, swept);
        Assert.True(readOnAnotherThread);
        Assert.True(old.Disposed);

        // A use counted after the predicate was asked keeps the session.
        var third = Session("swept-third", AppearanceCacheMode.Managed, StorageRootMode.Managed, new Hold());
        Assert.Same(next, source.MakeCurrent(third));
        StorageSessionUse? late = null;
        Assert.Equal(0, source.Sweep(session =>
        {
            late = session.TryUse();
            return false;
        }));
        Assert.False(next.Disposed);
        late!.Dispose();
        Assert.Equal(1, source.Sweep(_ => false));
        Assert.True(next.Disposed);
        source.Close();
        third.Dispose();
    }

    [Fact]
    public void ARootHoldTakenForRetentionIsLeftOpenByDisposal()
    {
        var hold = new Hold();
        var session = Session("retained", AppearanceCacheMode.Managed, StorageRootMode.Managed, hold);
        Assert.Same(hold, session.TakeRootHold());
        session.Dispose();
        Assert.False(hold.Released);
        hold.Dispose();
    }

    [Fact]
    public void ASwitchProbesARetentionRecordAndNeverClearsItAManagedLoadClearsAStaleOne()
    {
        var catalogue = Path.Combine(root, "probe", StorageLayout.CatalogueFolder);
        Directory.CreateDirectory(catalogue);
        Assert.True(HumanCatalogueJournal.TryWrite(catalogue, Other, [new string('e', 64)]));
        var absent = new JournalCleanupFakes(_ => ProcessPresence.Absent);

        // Probed only: refused, and the clear is offered.
        var probed = StorageSessionRefusals.Probe(catalogue, Game, absent.Cleanup, mayClear: false, marked: false, 0);
        Assert.True(probed.StaleRetention);
        Assert.Contains("Clear the stale retention record", probed.Journal);
        Assert.Equal(0, absent.Deletes);
        Assert.True(File.Exists(Path.Combine(catalogue, HumanCatalogueJournal.FileName)));

        // Another process still present: refused, no offer.
        var present = StorageSessionRefusals.Probe(catalogue, Game, new JournalCleanupFakes(_ => ProcessPresence.Present).Cleanup, mayClear: true,
            marked: false, 0);
        Assert.False(present.StaleRetention);
        Assert.Contains(StorageStartupResolver.ForeignJournalNote, present.Journal);

        // A managed load clears a stale record, as it always has.
        var cleared = StorageSessionRefusals.Probe(catalogue, Game, absent.Cleanup, mayClear: true, marked: false, 0);
        Assert.Null(cleared.Journal);
        Assert.Equal(1, absent.Deletes);

        // The process marker refuses on its own.
        Assert.Contains("same-process marker", StorageSessionRefusals.Probe(catalogue, Game, absent.Cleanup, mayClear: false, marked: true, 2).Journal);
    }

    [Fact]
    public async Task AHoldSetIsCountedUnderTheSessionItsFilesWereTakenFrom()
    {
        var fixture = HumanCatalogueFixture.Create();
        folders.Add(fixture.Folder);
        var coordinator = new HumanRetentionCoordinator(fixture.Root, Game, _ => { }, "RSC HV-6 ")
        {
            MarkerWriter = (_, _) => true,
            JournalWriter = (_, _, _) => true,
            Detacher = _ => true,
        };
        var oldSession = new object();
        var newSession = new object();
        var set = coordinator.Open("RSC HV-6 a: ");
        coordinator.Tag(set, oldSession);
        // Tagged, but holding nothing yet (an admitted human waiting for a slot belongs to no session).
        Assert.False(coordinator.Holding(oldSession));

        var (ready, refusal) = await HumanCatalogueSpawnPreparation.PrepareAsync(HumanCatalogueFixture.Label, false, new HumanCatalogueStore(fixture.Root),
            fixture.Current(), default);
        Assert.True(ready is not null, refusal);
        Assert.True(set.Take(ready!.Holds));
        Assert.True(coordinator.Holding(oldSession));
        Assert.False(coordinator.Holding(newSession));
        Assert.False(coordinator.Retaining(oldSession));

        // Retained until the game exits: the session is kept.
        set.Retain("test");
        Assert.True(coordinator.Holding(oldSession));
        Assert.True(coordinator.Retaining(oldSession));
        coordinator.DetachAll();
    }

    private StorageSession Session(string name, AppearanceCacheMode cacheMode, StorageRootMode mode, StorageLockHold hold)
    {
        var data = Path.Combine(root, name);
        var cache = new AppearanceBlobCache(Path.Combine(data, StorageLayout.CacheFolder), AppearanceBlobCache.DefaultLimitBytes, cacheMode);
        var transfer = new AppearanceTransferClient(() => throw new InvalidOperationException("no server in this test"), cache);
        var commit = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, 1, data, StorageFiles.NewId());
        return new StorageSession(commit, Path.Combine(data, StorageLayout.CatalogueFolder), mode, owned: true, cache, transfer,
            StorageSessionRefusals.None, hold);
    }

    private sealed class Hold : StorageLockHold
    {
        public bool Released { get; private set; }

        public override bool Exclusive => false;

        protected override void Release() => Released = true;
    }
}
