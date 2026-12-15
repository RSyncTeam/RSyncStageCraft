using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>
/// The slots that earlier loads
/// of this game process keep with retained files are recorded for the
/// process, and a switch's check of the other slots may leave them out. In the
/// retention collection: the registered handles are process-wide.
/// </summary>
[Collection(StorageInUseRetentionCollection.Name)]
public sealed class StorageRetainedSlotsTests : IDisposable
{
    private static readonly HumanCatalogueProcess Game = new(4800, 638_000_000_000_000_051);
    private static readonly HumanCatalogueProcess Later = new(4800, 638_000_000_000_000_052);

    private readonly string? before = Environment.GetEnvironmentVariable(StorageRetainedSlots.Variable, EnvironmentVariableTarget.Process);

    public StorageRetainedSlotsTests() => Environment.SetEnvironmentVariable(StorageRetainedSlots.Variable, null, EnvironmentVariableTarget.Process);

    public void Dispose() => Environment.SetEnvironmentVariable(StorageRetainedSlots.Variable, before, EnvironmentVariableTarget.Process);

    [Fact]
    public void RecordedSlotsAreReadBackOnlyByTheSameProcess()
    {
        Assert.Empty(StorageRetainedSlots.Read(Game));
        Assert.True(StorageRetainedSlots.Record(Game, 3));
        Assert.True(StorageRetainedSlots.Record(Game, 0));
        Assert.True(StorageRetainedSlots.Record(Game, 3));
        Assert.Equal(new[] { 0, 3 }, StorageRetainedSlots.Read(Game).Order().ToArray());

        // A process with the same id but another start (the id was reused) reads nothing.
        Assert.Empty(StorageRetainedSlots.Read(Later));
    }

    [Fact]
    public void ASlotOutsideTheLockFileIsNeverRecorded()
    {
        Assert.False(StorageRetainedSlots.Record(Game, -1));
        Assert.False(StorageRetainedSlots.Record(Game, FileStorageSlots.Slots));
        Assert.Empty(StorageRetainedSlots.Read(Game));
    }

    [Theory]
    [InlineData("rsc-retained-slots-1 4800 638000000000000051 1,x")]
    [InlineData("rsc-retained-slots-1 4800 638000000000000051 1,64")]
    [InlineData("rsc-retained-slots-2 4800 638000000000000051 1")]
    [InlineData("rsc-retained-slots-1 4800 638000000000000051")]
    [InlineData("anything")]
    public void AnUnreadableRecordExcludesNoSlot(string value)
    {
        // Read as empty: the switch then counts every other slot as in use, so it never under-counts.
        Environment.SetEnvironmentVariable(StorageRetainedSlots.Variable, value, EnvironmentVariableTarget.Process);
        Assert.Empty(StorageRetainedSlots.Read(Game));
    }

    [Fact]
    public void ASlotHandleDetachedWithRetainedFilesIsRecordedAndOneClosedIsNot()
    {
        var folder = Path.Combine(Path.GetTempPath(), "rsc-retained-slots", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var kept = new FileStream(Path.Combine(folder, "kept"), FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
        var closed = new FileStream(Path.Combine(folder, "closed"), FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite);
        try
        {
            StorageInUseRetention.RegisterSlot(kept, 7, Game);
            StorageInUseRetention.RegisterSlot(closed, 9, Game);
            StorageInUseRetention.DetachWithRetained(stream => ReferenceEquals(stream, kept), _ => { }, "test ");
            Assert.Equal(new[] { 7 }, StorageRetainedSlots.Read(Game).ToArray());

            // Detached once: a second unload has nothing registered and records nothing more.
            StorageInUseRetention.DetachWithRetained(_ => true, _ => { }, "test ");
            Assert.Equal(new[] { 7 }, StorageRetainedSlots.Read(Game).ToArray());
        }
        finally
        {
            kept.Dispose();
            closed.Dispose();
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TheInterfacesDefaultExcludesNoSlot()
    {
        IStorageSlots slots = new OneSlotQuery();
        Assert.True(slots.OtherSlotsInUse(-1, new HashSet<int> { 5 }));
        Assert.Equal(-1, ((OneSlotQuery)slots).AskedFor);
    }

    private sealed class OneSlotQuery : IStorageSlots
    {
        public int AskedFor { get; private set; } = int.MinValue;

        public StorageSlotHold? TryTakeSlot() => null;

        public StorageLockHold? TryMaintenance() => null;

        // Another slot is held; the default overload must ask this, whatever it was told to leave out.
        public bool OtherSlotsInUse(int ownSlot)
        {
            AskedFor = ownSlot;
            return true;
        }
    }
}
