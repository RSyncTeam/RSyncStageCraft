using System.Text.Json.Serialization;

namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// Classic NTFS compression (LZNT1) through
/// <c>FSCTL_SET_COMPRESSION</c>, never WOF. The plugin assembly's one native
/// class implements it on Windows; tests use a fake. Every member answers
/// "unavailable" rather than throwing.
/// </summary>
public interface IFileCompression
{
    /// <summary>Null when the volume holding <paramref name="folder"/> supports compression with clusters of at most 4 KiB; otherwise why not.</summary>
    string? VolumeRefusal(string folder);

    /// <summary>The folder's compression attribute; null when it cannot be read (or the folder is a link).</summary>
    bool? IsFolderCompressed(string folder);

    /// <summary>Sets or clears the attribute new files and subfolders inherit; false when it could not be done (a link is refused).</summary>
    bool SetFolder(string folder, bool on);

    /// <summary>
    /// Opens a file once for the whole operation, never following a reparse
    /// point: read and write sharing nothing, or (<paramref name="write"/>
    /// false, verify only) read sharing read.
    /// </summary>
    CompressionOpen Open(string path, bool write, out ICompressionFile? file);

    /// <summary>Bytes on disk by path, for the decompression admission measurement only; null when unavailable.</summary>
    long? OnDiskBytes(string path);
}

public enum CompressionOpen
{
    Opened,

    /// <summary>A sharing violation: the file is skipped as busy.</summary>
    Busy,

    /// <summary>A link, reparse point or folder seen on the handle: skipped.</summary>
    NotPlain,

    /// <summary>Any other failure: skipped.</summary>
    Failed,
}

/// <summary>How a compression call through a handle ended.</summary>
public enum CompressionCall
{
    Done,

    /// <summary><c>ERROR_DISK_FULL</c>: the pass stops (low space).</summary>
    DiskFull,

    Failed,
}

/// <summary>
/// The one handle a pass holds on a file through the set,
/// the hash, the timestamp restoration and the on-disk read. Disposing it closes it.
/// </summary>
public interface ICompressionFile : IDisposable
{
    /// <summary>The compressed attribute, by the handle; null when unreadable.</summary>
    bool? IsCompressed();

    /// <summary>Sets or clears compression through the handle. RSC never interrupts this call.</summary>
    CompressionCall Set(bool on);

    /// <summary>Reads at <paramref name="offset"/> through the handle; 0 at the end.</summary>
    int Read(Span<byte> buffer, long offset);

    /// <summary>The last write time through the handle (the cache's eviction orders by it).</summary>
    DateTime LastWriteTimeUtc { get; set; }

    /// <summary>Bytes on disk through the handle; null when unavailable.</summary>
    long? OnDiskBytes();
}

/// <summary>The three explicit actions, each a choice for the next load.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StorageCompressionAction>))]
public enum StorageCompressionAction
{
    Compress,
    Decompress,

    /// <summary>Re-hash only; nothing is changed.</summary>
    Verify,
}

/// <summary>A pass's states. Only Pending and Running can start a pass.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StorageCompressionState>))]
public enum StorageCompressionState
{
    Pending,
    Running,
    Finished,

    /// <summary>A hash mismatch, disk full or low space.</summary>
    Stopped,
    Withdrawn,

    /// <summary>The layout changed after the choice.</summary>
    Superseded,

    /// <summary>The attempt cap was reached.</summary>
    Abandoned,
}

/// <summary>A pass's result, kept in the record for Settings, Storage. Names hashes, never paths.</summary>
public sealed record StorageCompressionResult(
    int Files,
    int Changed,
    int AlreadyInState,
    int Skipped,
    int Busy,
    long LogicalBytes,
    long OnDiskBytes,
    string? StopHash,
    string Text);

/// <summary>
/// <c>storage-compression.json</c>, format <c>rsc-storage-compression-1</c>.
/// Bound to the commit record (<see cref="CatalogueId"/>, <see cref="Generation"/>,
/// <see cref="Root"/>). The process id and start are those of the attempt in
/// progress, for the worker's guarded writes and for display.
/// </summary>
public sealed record StorageCompressionRecord(
    string Format,
    string PassId,
    StorageCompressionAction Action,
    string CatalogueId,
    long Generation,
    string? Root,
    StorageCompressionState State,
    int Attempts,
    int ProcessId,
    long ProcessStartTicksUtc,
    StorageCompressionResult? Result)
{
    public const string CurrentFormat = "rsc-storage-compression-1";

    /// <summary>The attempt cap: a Running record found with this many attempts is abandoned.</summary>
    public const int MaximumAttempts = 2;

    [JsonIgnore]
    public bool Active => State is StorageCompressionState.Pending or StorageCompressionState.Running;

    /// <summary>True when the record names the active layout.</summary>
    public bool BoundTo(StorageCommitRecord commit) =>
        CatalogueId == commit.CatalogueId && Generation == commit.Generation && StorageLayout.SameRoot(Root, commit.Root);
}

/// <summary>
/// The pass record's reads and writes. Every change is made
/// under the storage record lock (section 5.5), re-reads under it, and reads back.
/// A choice or withdrawal while the lock is held elsewhere writes nothing.
/// </summary>
public static class StorageCompressionPass
{
    /// <summary>The lock is held: by a pass running in this or another game process, or another load's choice.</summary>
    public const string LockHeld = "a compression pass is running in this or another game process; try again when it has finished";

    /// <summary>The record, if it can be read and is valid; otherwise Unreadable (no pass, a new choice may overwrite it).</summary>
    public static StorageReadStatus Read(StorageLayout layout, out StorageCompressionRecord? value)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var status = StorageFiles.Read(layout.CompressionPath, out value);
        if (status == StorageReadStatus.Read && !Valid(value!))
        {
            value = null;
            return StorageReadStatus.Unreadable;
        }
        return status;
    }

    /// <summary>True while a readable record is Pending or Running (read only; for the move choice and the inspection).</summary>
    public static bool IsActive(StorageLayout layout) => Read(layout, out var record) == StorageReadStatus.Read && record!.Active;

    /// <summary>
    /// Records <paramref name="action"/> for the next load as a new pass
    /// (<c>Pending</c>, a new pass id); null when recorded, otherwise why not.
    /// Refused while a move is pending, or while a pass is Pending or Running.
    /// </summary>
    public static string? Choose(StorageLayout layout, IStorageLocks locks, StorageCompressionAction action)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(locks);
        using var hold = locks.TryRecord();
        if (hold is null)
            return "The choice was not recorded: " + LockHeld + ".";
        if (StoragePending.Read(layout, out _) != StorageReadStatus.Absent)
            return "The choice was not recorded: a storage move is pending. Cancel it first, or let it run.";
        var status = Read(layout, out var current);
        if (status == StorageReadStatus.Read && current!.Active)
            return "The choice was not recorded: a compression pass is already pending. Withdraw it first.";
        if (StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit) != StorageReadStatus.Read)
            return "The choice was not recorded: the storage location record could not be read.";
        var record = new StorageCompressionRecord(StorageCompressionRecord.CurrentFormat, StorageFiles.NewId(), action, commit!.CatalogueId,
            commit.Generation, commit.Root, StorageCompressionState.Pending, 0, 0, 0, null);
        return TryWrite(layout, record) ? null : "The choice could not be saved; nothing will run at the next load.";
    }

    /// <summary>
    /// Withdraws a pending pass (or a Running one with no owner: the lock was
    /// free); null when withdrawn, otherwise why not. A failed write leaves the
    /// record Pending, and the text says the pass will still run.
    /// </summary>
    public static string? Withdraw(StorageLayout layout, IStorageLocks locks)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(locks);
        using var hold = locks.TryRecord();
        if (hold is null)
            return "Not withdrawn: " + LockHeld + ".";
        if (Read(layout, out var current) != StorageReadStatus.Read || !current!.Active)
            return "Not withdrawn: no compression pass is pending.";
        if (TryWrite(layout, current with { State = StorageCompressionState.Withdrawn }))
            return null;
        return "Not withdrawn: the record could not be written. The pass will still run at the next load.";
    }

    /// <summary>Writes the record and reads it back; false unless it now reads back as written.</summary>
    internal static bool TryWrite(StorageLayout layout, StorageCompressionRecord record)
    {
        try
        {
            StorageFiles.Write(layout.CompressionPath, record);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return Read(layout, out var back) == StorageReadStatus.Read && back == record;
    }

    private static bool Valid(StorageCompressionRecord record) =>
        record.Format == StorageCompressionRecord.CurrentFormat && StorageFiles.IsId(record.PassId) && StorageFiles.IsId(record.CatalogueId) &&
        record.Generation >= 1 && Enum.IsDefined(record.Action) && Enum.IsDefined(record.State) &&
        record.Attempts is >= 0 and <= StorageCompressionRecord.MaximumAttempts &&
        (record.Root is null || StorageDestination.Normalize(record.Root, out _) is not null);
}

/// <summary>A file in the pass's scope: its path and the hash its name states.</summary>
public sealed record StorageCompressionFile(string Path, string Hash, long Length);

/// <summary>
/// The pass's scope. Regular files only, named by content
/// hash: the store's <c>blobs/&lt;hash&gt;.blob</c> and the cache's
/// <c>v1/blobs/&lt;xx&gt;/&lt;hash&gt;</c>. Temporary files, entries, markers,
/// records, any other name (a B1 workspace among them) and any link are
/// skipped and counted. A scope folder reached through a link is not listed at all.
/// </summary>
public static class StorageCompressionScope
{
    public const string StoreBlobs = "blobs";
    public const string StoreBlobExtension = ".blob";
    public const string CacheFormat = "v1";
    public const string CacheBlobs = "blobs";
    public const string CacheTemporary = "tmp";

    /// <summary>The files in scope under the active root, and how many entries were skipped. Throws <see cref="IOException"/> when a folder cannot be listed.</summary>
    public static (IReadOnlyList<StorageCompressionFile> Files, int Skipped) List(StorageLayout layout, string? root)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var files = new List<StorageCompressionFile>();
        var skipped = 0;
        var store = Path.Combine(layout.Catalogue(root), StoreBlobs);
        if (Exists(layout, store))
        {
            foreach (var entry in new DirectoryInfo(store).EnumerateFileSystemInfos())
            {
                var hash = entry.Name.EndsWith(StoreBlobExtension, StringComparison.Ordinal) ? entry.Name[..^StoreBlobExtension.Length] : null;
                if (entry is FileInfo file && !StorageFiles.IsLink(file) && IsHash(hash))
                    files.Add(new StorageCompressionFile(file.FullName, hash!, file.Length));
                else
                    skipped++;
            }
        }
        var cache = Path.Combine(layout.Cache(root), CacheFormat, CacheBlobs);
        if (Exists(layout, cache))
        {
            foreach (var shard in new DirectoryInfo(cache).EnumerateFileSystemInfos())
            {
                if (shard is not DirectoryInfo folder || StorageFiles.IsLink(folder) || !IsShard(folder.Name))
                {
                    skipped++;
                    continue;
                }
                foreach (var entry in folder.EnumerateFileSystemInfos())
                {
                    if (entry is FileInfo file && !StorageFiles.IsLink(file) && IsHash(file.Name) && file.Name.StartsWith(folder.Name, StringComparison.Ordinal))
                        files.Add(new StorageCompressionFile(file.FullName, file.Name, file.Length));
                    else
                        skipped++;
                }
            }
        }
        return (files, skipped);
    }

    /// <summary>The 256 shard names the cache uses: two lowercase hexadecimal digits.</summary>
    public static IEnumerable<string> ShardNames() => Enumerable.Range(0, 256).Select(value => value.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));

    public static bool IsShard(string name) => name is { Length: 2 } && name.All(IsLowerHex);

    public static bool IsHash(string? name) => name is { Length: 64 } && name.All(IsLowerHex);

    private static bool IsLowerHex(char character) => character is >= '0' and <= '9' or >= 'a' and <= 'f';

    private static bool Exists(StorageLayout layout, string folder)
    {
        if (!Directory.Exists(folder))
        {
            if (File.Exists(folder))
                throw new IOException("A scope folder is a file.");
            return false;
        }
        if (layout.LinkInPath(folder) || !StorageFiles.IsPlainFolder(folder))
            throw new IOException("A scope folder is reached through a link.");
        return true;
    }
}
