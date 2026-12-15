using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Core.Storage;

/// <summary>One load's slot, held for as long as the load uses the storage.</summary>
public abstract class StorageSlotHold : StorageLockHold
{
    /// <summary>The slot's byte, 0 to 63.</summary>
    public abstract int Slot { get; }

    public override bool Exclusive => false;
}

/// <summary>
/// The per-load slots and the maintenance byte
/// in <c>storage-use-slots.lock</c>. Every lock is tried and never waited for.
/// </summary>
public interface IStorageSlots
{
    /// <summary>Locks one free slot; null when none is free now (or the lock file failed a check).</summary>
    StorageSlotHold? TryTakeSlot();

    /// <summary>Locks the maintenance byte; null when it is held elsewhere (or the lock file failed a check).</summary>
    StorageLockHold? TryMaintenance();

    /// <summary>True when any slot other than <paramref name="ownSlot"/> is held now, by any handle, this process included. Unreadable counts as true.</summary>
    bool OtherSlotsInUse(int ownSlot);

    /// <summary>
    /// As <see cref="OtherSlotsInUse(int)"/>,
    /// not counting <paramref name="excluded"/>: the slots that earlier loads
    /// of this game process keep with retained files (they do no more work).
    /// <paramref name="ownSlot"/> is -1 when the caller holds none. The default
    /// implementation excludes none of them, so it never under-counts.
    /// </summary>
    bool OtherSlotsInUse(int ownSlot, IReadOnlySet<int> excluded) => OtherSlotsInUse(ownSlot);

    /// <summary>
    /// False where byte-range locks are not available (see
    /// <see cref="FileStorageSlots"/>). A starting load then fails closed at
    /// once with <see cref="StorageSlotUse.Unsupported"/>.
    /// </summary>
    bool LockingSupported => true;
}

/// <summary>
/// The lock file. Bytes 0 to 63 are the slots, byte
/// 64 the maintenance byte; these numbers are fixed. The file is created once,
/// with the same link and reparse checks as the other lock files, and always
/// opened with read and write sharing; the byte-range locks do the work.
/// Windows releases a process's byte-range locks when its handles close or
/// it ends. A slot handle kept with retained files keeps its slot until the
/// game exits.
/// <para>
/// <see cref="FileStream.Lock"/> and
/// <see cref="FileStream.Unlock"/> are not supported on every platform. The
/// byte-range locks are used on Windows only, behind an operating-system
/// check. Anywhere else this class refuses safely: no slot and no
/// maintenance byte is ever taken, other slots always count as in use, and
/// the lock file is not even opened, so a load fails closed and no stored
/// file is touched.
/// </para>
/// </summary>
public sealed class FileStorageSlots : IStorageSlots
{
    public const int Slots = 64;
    public const int MaintenanceByte = 64;

    private readonly StorageLayout layout;
    private readonly bool lockingAllowed;

    public FileStorageSlots(StorageLayout layout)
        : this(layout, lockingAllowed: true)
    {
    }

    /// <param name="layout">The settings folder's layout.</param>
    /// <param name="lockingAllowed">Tests pass false to see the refusal of an unsupported platform on any platform.</param>
    internal FileStorageSlots(StorageLayout layout, bool lockingAllowed)
    {
        this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
        this.lockingAllowed = lockingAllowed;
    }

    /// <inheritdoc/>
    public bool LockingSupported => lockingAllowed && OperatingSystem.IsWindows();

    public StorageSlotHold? TryTakeSlot()
    {
        if (!lockingAllowed || !OperatingSystem.IsWindows())
            return null;
        var stream = OpenFile();
        if (stream is null)
            return null;
        for (var slot = 0; slot < Slots; slot++)
        {
            if (TryLock(stream, slot))
                return new FileSlot(stream, slot);
        }
        stream.Dispose();
        return null;
    }

    public StorageLockHold? TryMaintenance()
    {
        if (!lockingAllowed || !OperatingSystem.IsWindows())
            return null;
        var stream = OpenFile();
        if (stream is null)
            return null;
        if (TryLock(stream, MaintenanceByte))
            return new FileMaintenance(stream);
        stream.Dispose();
        return null;
    }

    public bool OtherSlotsInUse(int ownSlot) => OtherSlotsInUse(ownSlot, new HashSet<int>());

    public bool OtherSlotsInUse(int ownSlot, IReadOnlySet<int> excluded)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        // Unsupported counts as in use, like an unreadable lock file.
        if (!lockingAllowed || !OperatingSystem.IsWindows())
            return true;
        using var stream = OpenFile();
        if (stream is null)
            return true;
        for (var slot = 0; slot < Slots; slot++)
        {
            if (slot == ownSlot || excluded.Contains(slot))
                continue;
            if (!TryLock(stream, slot))
                return true;
            try
            {
                stream.Unlock(slot, 1);
            }
            catch (IOException)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The stream behind a slot taken here (for <see cref="StorageInUseRetention.Register"/>); null for any other hold.</summary>
    public static FileStream? StreamOf(StorageSlotHold hold) => (hold as FileSlot)?.Stream;

    private FileStream? OpenFile()
    {
        try
        {
            if (layout.LinkInPath(layout.ConfigDirectory))
                return null;
            Directory.CreateDirectory(layout.ConfigDirectory);
            var path = layout.SlotsPath;
            var before = new FileInfo(path);
            if (Directory.Exists(path) || before.Exists && StorageFiles.IsLink(before))
                return null;
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            var after = new FileInfo(path);
            if (StorageFiles.IsLink(after) || (after.Attributes & FileAttributes.Directory) != 0)
            {
                stream.Dispose();
                return null;
            }
            return stream;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Only ever called after an operating-system check; refuses (false) anywhere but Windows.</summary>
    private static bool TryLock(FileStream stream, long position)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            stream.Lock(position, 1);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private sealed class FileSlot(FileStream stream, int slot) : StorageSlotHold
    {
        public override int Slot => slot;

        internal FileStream Stream => stream;

        protected override void Release()
        {
            StorageInUseRetention.Forget(stream);
            try
            {
                // Closing the handle releases its byte-range lock. A handle detached with retained files is no longer closed here.
                stream.Dispose();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
            }
        }
    }

    private sealed class FileMaintenance(FileStream stream) : StorageLockHold
    {
        public override bool Exclusive => true;

        protected override void Release()
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
            }
        }
    }
}

/// <summary>
/// The slots that earlier
/// loads of this game process keep with retained files, recorded process-wide
/// (an environment variable of this process, as the same-process marker is,
/// so a reload of the plugin still reads it). A switch does not count them:
/// such a load has ended and does no more work. A value this format does not
/// read excludes nothing (the switch is then refused while they are held).
/// </summary>
public static class StorageRetainedSlots
{
    public const string Variable = "RSC_STORAGE_RETAINED_SLOTS";
    private const string Format = "rsc-retained-slots-1";

    /// <summary>Adds <paramref name="slot"/> to this process's record; false when it could not be written.</summary>
    public static bool Record(HumanCatalogueProcess process, int slot)
    {
        if (slot is < 0 or >= FileStorageSlots.Slots)
            return false;
        try
        {
            var slots = new SortedSet<int>(Read(process)) { slot };
            Environment.SetEnvironmentVariable(Variable, $"{Format} {process.Id} {process.StartTicksUtc} {string.Join(',', slots)}",
                EnvironmentVariableTarget.Process);
            return Read(process).Contains(slot);
        }
        catch (Exception exception) when (exception is ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>The slots recorded for <paramref name="process"/>; empty when none, another process's, or unreadable.</summary>
    public static IReadOnlySet<int> Read(HumanCatalogueProcess process)
    {
        var found = new HashSet<int>();
        string? value;
        try
        {
            value = Environment.GetEnvironmentVariable(Variable, EnvironmentVariableTarget.Process);
        }
        catch (System.Security.SecurityException)
        {
            return found;
        }
        var parts = value?.Split(' ');
        if (parts is not { Length: 4 } || parts[0] != Format || !int.TryParse(parts[1], out var id) || !long.TryParse(parts[2], out var start) ||
            id != process.Id || start != process.StartTicksUtc)
            return found;
        foreach (var item in parts[3].Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(item, out var slot) || slot is < 0 or >= FileStorageSlots.Slots)
                return new HashSet<int>();
            found.Add(slot);
        }
        return found;
    }
}

/// <summary>A starting load's slot protocol.</summary>
public static class StorageSlotUse
{
    public const string NoSlot =
        "storage busy: no storage slot was free within 30 s (up to 64 loads, including reloads that kept files until the game exits, can use the storage at once)";

    public const string MaintenanceBusy = "storage busy: stored-file work in another game process did not pause within 30 s; try again in a moment";

    /// <summary>The refusal where the storage's byte-range locks are not available.</summary>
    public const string Unsupported = "storage unavailable: its file locks are not supported on this operating system; no stored file was touched";

    /// <summary>The 250 ms poll and the 30 s bound.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A starting load first takes its slot, then locks and releases the
    /// maintenance byte, before it touches any stored file (the download
    /// cache's first read included). Each is polled every 250 ms for up to
    /// 30 s, off the framework thread. Null with the reason when the load
    /// must fail closed.
    /// </summary>
    public static StorageSlotHold? Begin(IStorageSlots slots, Action<TimeSpan> wait, Func<DateTime> utcNow, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(wait);
        ArgumentNullException.ThrowIfNull(utcNow);
        if (!slots.LockingSupported)
        {
            refusal = Unsupported;
            return null;
        }
        var deadline = utcNow() + Bound;
        StorageSlotHold? slot;
        while ((slot = slots.TryTakeSlot()) is null)
        {
            if (utcNow() >= deadline)
            {
                refusal = NoSlot;
                return null;
            }
            wait(Poll);
        }
        deadline = utcNow() + Bound;
        while (true)
        {
            using (var maintenance = slots.TryMaintenance())
            {
                if (maintenance is not null)
                {
                    refusal = null;
                    return slot;
                }
            }
            if (utcNow() >= deadline)
            {
                slot.Dispose();
                refusal = MaintenanceBusy;
                return null;
            }
            wait(Poll);
        }
    }
}
