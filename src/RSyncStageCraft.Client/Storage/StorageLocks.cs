using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// One lock held by a load or a worker.
/// Disposing it releases it once; a hold detached with retained files is never
/// closed by this process (it stays open until the game exits).
/// </summary>
public abstract class StorageLockHold : IDisposable
{
    private int released;

    /// <summary>True for an exclusive hold of the in-use lock, or for the record lock.</summary>
    public abstract bool Exclusive { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) == 0)
            Release();
        GC.SuppressFinalize(this);
    }

    protected abstract void Release();
}

/// <summary>
/// The two lock files in the settings folder. Every lock is tried and
/// never waited for, so two loads cannot deadlock. Null means held elsewhere
/// (or the lock file failed a check), and the caller then changes nothing.
/// </summary>
public interface IStorageLocks
{
    /// <summary>The in-use lock: shared by every load that composes the cache or store; exclusive for a move or a pass.</summary>
    StorageLockHold? TryInUse(bool exclusive);

    /// <summary>Serialize storage record changes with the shared record lock.</summary>
    StorageLockHold? TryRecord();
}

/// <summary>
/// The lock files. <c>storage-in-use.lock</c> is opened shared
/// (read access, sharing read and write) or exclusive (read and write
/// access, sharing nothing); <c>storage-compression.lock</c> is opened
/// exclusive. Windows enforces the sharing across processes and between two
/// handles in one process, and closes a handle when its process ends, so a
/// crash leaves no stale lock. A lock file is created once (the one write
/// before a lock is held) and never deleted. Its path is checked for a link
/// before the open and the opened path again after it; while the handle is
/// open the file cannot be renamed or deleted (no delete sharing).
/// </summary>
public sealed class FileStorageLocks : IStorageLocks, IStorageRootLocks
{
    public const string InUseFile = "storage-in-use.lock";
    public const string RecordFile = "storage-compression.lock";

    /// <summary>The data root's lock file, inside the root itself (never in the settings folder).</summary>
    public const string RootFile = "rsc-root.lock";

    private readonly StorageLayout layout;

    public FileStorageLocks(StorageLayout layout) => this.layout = layout ?? throw new ArgumentNullException(nameof(layout));

    public StorageLockHold? TryInUse(bool exclusive) => Open(Path.Combine(layout.ConfigDirectory, InUseFile), exclusive);

    public StorageLockHold? TryRecord() => Open(Path.Combine(layout.ConfigDirectory, RecordFile), exclusive: true);

    /// <summary>
    /// <c>rsc-root.lock</c> in <paramref name="root"/>. The root must
    /// already exist as a plain folder reached without a link along its whole
    /// path (it is never created here); the lock file itself is created by
    /// the first open, as the settings folder's lock files are.
    /// </summary>
    public StorageLockHold? TryRoot(string root, bool exclusive)
    {
        try
        {
            var full = StorageLayout.Normalize(root);
            if (StorageFiles.LinkInPath(full) || !StorageFiles.IsPlainFolder(full))
                return null;
            return OpenFile(Path.Combine(full, RootFile), exclusive);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return null;
        }
    }

    private StorageLockHold? Open(string path, bool exclusive)
    {
        try
        {
            // The settings folder is checked for a link along its path; the lock file itself (which exists after its first open) is
            // checked as a file: an existing lock file that is a link, a reparse point or a folder counts as held.
            if (layout.LinkInPath(layout.ConfigDirectory))
                return null;
            // Create the settings folder on first use so the first load can acquire its lock.
            Directory.CreateDirectory(layout.ConfigDirectory);
            return OpenFile(path, exclusive);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// A new save's lease lock, created and held in one call
    /// (<see cref="FileMode.CreateNew"/>), shared (read and write access,
    /// sharing read and write, never delete). Null when the folder is reached
    /// through a link, the name already exists, or the open fails. Never opens
    /// an existing file.
    /// </summary>
    public static StorageLockHold? TryCreateNewShared(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path));
            if (folder is null || StorageFiles.LinkInPath(folder) || !StorageFiles.IsPlainFolder(folder))
                return null;
            return Checked(path, new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite), exclusive: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// Cleanup's exclusive open of an <b>existing</b> lease lock
    /// (<see cref="FileMode.Open"/>, sharing nothing); it never creates one.
    /// Null when the file is missing, a link, a reparse point or a folder, or
    /// any handle on it is still open (in any process, this one included).
    /// </summary>
    public static StorageLockHold? TryOpenExistingExclusive(string path)
    {
        try
        {
            var before = new FileInfo(path);
            if (!before.Exists || Directory.Exists(path) || StorageFiles.IsLink(before))
                return null;
            return Checked(path, new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None), exclusive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>The opened path checked again (not a link, a reparse point or a folder); the stream is closed when it fails.</summary>
    private static StorageLockHold? Checked(string path, FileStream stream, bool exclusive)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                stream.Dispose();
                return null;
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        return new FileHold(stream, exclusive);
    }

    /// <summary>Opens one lock file shared or exclusive; null when it is a link, a reparse point or a folder, or held elsewhere.</summary>
    private static StorageLockHold? OpenFile(string path, bool exclusive)
    {
        try
        {
            var before = new FileInfo(path);
            if (Directory.Exists(path) || before.Exists && (before.LinkTarget is not null || (before.Attributes & FileAttributes.ReparsePoint) != 0))
                return null;
            var stream = new FileStream(path, FileMode.OpenOrCreate, exclusive ? FileAccess.ReadWrite : FileAccess.Read,
                exclusive ? FileShare.None : FileShare.ReadWrite);
            try
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is not null || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                {
                    stream.Dispose();
                    return null;
                }
            }
            catch
            {
                stream.Dispose();
                throw;
            }
            return new FileHold(stream, exclusive);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return null;
        }
    }

    private sealed class FileHold(FileStream stream, bool exclusive) : StorageLockHold
    {
        public override bool Exclusive => exclusive;

        internal FileStream Stream => stream;

        protected override void Release()
        {
            StorageInUseRetention.Forget(stream);
            try
            {
                // A handle detached with retained files is no longer closed here.
                stream.Dispose();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>The stream behind a hold made here (for <see cref="StorageInUseRetention.Register"/>); null for any other hold.</summary>
    public static FileStream? StreamOf(StorageLockHold hold) => (hold as FileHold)?.Stream;
}

/// <summary>
/// A load's shared in-use handle stays with the
/// files the actor pipeline retains at unload. The load registers its shared handle here;
/// a <c>DetachAll</c> that retained anything detaches it with them, so it
/// stays open until the game exits. A detach that fails closes it and is
/// reported; the retention journal and its rule still protect the files.
/// A load that uses a data root also registers its
/// shared <c>rsc-root.lock</c> handle, so both handles are kept together: up
/// to one in-use handle and one root handle per load.
/// </summary>
public static class StorageInUseRetention
{
    private static readonly object Gate = new();
    private static readonly List<FileStream> Current = [];
    private static readonly Dictionary<FileStream, (int Slot, HumanCatalogueProcess Process)> Slots = [];

    /// <summary>
    /// Live data root: a load's slot handle, registered with its slot number,
    /// so that keeping it with retained files also records the slot for this
    /// game process (<see cref="StorageRetainedSlots"/>).
    /// </summary>
    public static void RegisterSlot(FileStream stream, int slot, HumanCatalogueProcess process)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (Gate)
        {
            if (!Current.Contains(stream))
                Current.Add(stream);
            Slots[stream] = (slot, process);
        }
    }

    public static void Register(FileStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock (Gate)
        {
            if (!Current.Contains(stream))
                Current.Add(stream);
        }
    }

    internal static void Forget(FileStream stream)
    {
        lock (Gate)
        {
            Current.Remove(stream);
            Slots.Remove(stream);
        }
    }

    /// <summary>Called by a <c>DetachAll</c> that retained at least one file. Every registered handle is detached (or, failing that, closed).</summary>
    public static void DetachWithRetained(Func<FileStream, bool> detacher, Action<string> log, string prefix)
    {
        ArgumentNullException.ThrowIfNull(detacher);
        ArgumentNullException.ThrowIfNull(log);
        List<FileStream> streams;
        Dictionary<FileStream, (int Slot, HumanCatalogueProcess Process)> slots;
        lock (Gate)
        {
            streams = [.. Current];
            Current.Clear();
            slots = new Dictionary<FileStream, (int Slot, HumanCatalogueProcess Process)>(Slots);
            Slots.Clear();
        }
        if (streams.Count == 0)
            return;
        var failed = 0;
        foreach (var stream in streams)
        {
            bool detached;
            try
            {
                detached = detacher(stream);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                detached = false;
            }
            if (detached)
            {
                // Live data root: a slot kept with retained files is recorded for this process, so a later switch does not count it.
                if (slots.TryGetValue(stream, out var slot))
                    StorageRetainedSlots.Record(slot.Process, slot.Slot);
                continue;
            }
            failed++;
            try
            {
                stream.Dispose();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
            }
        }
        if (failed == 0)
        {
            log(prefix + "unload: the storage in-use lock stays held with the retained files until the game exits.");
            return;
        }
        log(prefix + "unload: the storage in-use lock could not be kept with the retained files and was released; " +
            "the retention journal still refuses other game processes while this one runs.");
    }
}

/// <summary>
/// The data root's own lock, <c>rsc-root.lock</c>
/// inside the root. Every installation that can see the root sees the same
/// file, whatever settings folder it uses, so this is the only lock two
/// installations share. Held shared by every Ready load of a new build that
/// uses the root; held exclusive only to claim or hand over the root. Tried,
/// never waited for. Null means held elsewhere, or the root or its lock file
/// failed a check.
/// </summary>
public interface IStorageRootLocks
{
    StorageLockHold? TryRoot(string root, bool exclusive);
}

/// <summary>Grant every lock for tests and callers that run without lock files.</summary>
public sealed class UnlockedStorage : IStorageLocks, IStorageRootLocks
{
    public static UnlockedStorage Instance { get; } = new();

    public StorageLockHold? TryInUse(bool exclusive) => new Granted(exclusive);

    /// <summary>Grants a root lock only for a root that exists as a folder (as the file lock needs).</summary>
    public StorageLockHold? TryRoot(string root, bool exclusive) => Directory.Exists(root) ? new Granted(exclusive) : null;

    public StorageLockHold? TryRecord() => new Granted(true);

    private sealed class Granted(bool exclusive) : StorageLockHold
    {
        public override bool Exclusive => exclusive;

        protected override void Release()
        {
        }
    }
}
