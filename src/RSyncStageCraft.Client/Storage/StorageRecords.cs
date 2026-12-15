using System.Text.Json;
using System.Text.Json.Serialization;

namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// The commit record, <c>storage-location.json</c> in the plugin's
/// settings folder. Its rename is the only commit of a storage move.
/// <see cref="Root"/> null is the default location.
/// </summary>
public sealed record StorageCommitRecord(string Format, long Generation, string? Root, string CatalogueId)
{
    public const string CurrentFormat = "rsc-storage-1";
}

/// <summary>A move's journal states, in order.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StorageMoveState>))]
public enum StorageMoveState
{
    /// <summary>Returning to the default: the old default copy is being parked.</summary>
    Parking,

    /// <summary>The old default copy was parked; copying has not started.</summary>
    Parked,

    /// <summary>The copy is being built at its staging folder.</summary>
    Copying,

    /// <summary>The copy matches the source, file by file and as the store lists it.</summary>
    Verified,

    /// <summary>The copy was renamed to the destination; not committed yet.</summary>
    Renamed,

    /// <summary>The commit record names the destination; finishing remains.</summary>
    Committed,
}

/// <summary>The folder rename a journal says is about to happen.</summary>
public sealed record StorageMoveIntent(string From, string To);

/// <summary>
/// The move journal, <c>storage-move.json</c> in the plugin's settings
/// folder. Recovery never infers from it alone whether a rename happened: it
/// inspects the folders the move owns.
/// </summary>
public sealed record StorageMoveJournal(
    string Format,
    string MoveId,
    string Source,
    string Destination,
    string? DestinationRoot,
    bool Park,
    long BaseGeneration,
    string CatalogueId,
    int OwnerProcessId,
    long OwnerStartTicksUtc,
    string LoadId,
    StorageMoveState State,
    StorageMoveIntent? Intent)
{
    public const string CurrentFormat = "rsc-storage-move-1";
}

/// <summary><c>moved-away.json</c>, written into a source catalogue after its move committed. That copy is never used again.</summary>
public sealed record StorageTombstone(string Format, string MoveId, long Generation, string? Root)
{
    public const string CurrentFormat = "rsc-moved-away-1";
}

/// <summary>
/// <c>storage-history.json</c> in the plugin's settings folder, written by
/// every committed move's finish before its journal is deleted. It is durable
/// evidence that the saved looks were relocated: while it exists, a missing
/// location record is never replaced by adopting the default folder.
/// <see cref="Unmarked"/> lists old folders that could not be reached to be
/// tombstoned (they are never used again, and are reported).
/// </summary>
public sealed record StorageHistory(string Format, string CatalogueId, long Generation, IReadOnlyList<string> Unmarked)
{
    public const string CurrentFormat = "rsc-storage-history-1";
}

/// <summary><c>storage-pending.json</c>, the owner's choice for the next load. <see cref="Root"/> null returns to the default.</summary>
public sealed record StoragePendingChoice(string Format, string? Root)
{
    public const string CurrentFormat = "rsc-storage-pending-1";
}

public enum StorageReadStatus
{
    Absent,
    Read,
    Unreadable,
}

/// <summary>
/// Atomic writes and fail-closed reads of the small storage records.
/// Every write is a temporary file in the same folder, flushed, then renamed
/// over the target. A record that is a link, too large, of another format or
/// with an unknown field is unreadable.
/// </summary>
internal static class StorageFiles
{
    internal const int MaximumRecordBytes = 64 * 1024;

    /// <summary>The bound for the per-location folder and state records (259 folder entries per location).</summary>
    internal const int MaximumLocationRecordBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    };

    internal static void Write<T>(string file, T value) => WriteBytes(file, JsonSerializer.SerializeToUtf8Bytes(value, Options));

    /// <summary>
    /// As <see cref="Write{T}"/>, for a
    /// record whose reader refuses more than <paramref name="maximumBytes"/>.
    /// The record is serialized first; when it is larger than its reader's
    /// bound, nothing is written (no temporary file either) and false is
    /// returned, so the existing readable record stays as it was.
    /// </summary>
    internal static bool WriteWithin<T>(string file, T value, int maximumBytes)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        if (bytes.Length > maximumBytes)
            return false;
        WriteBytes(file, bytes);
        return true;
    }

    /// <summary><paramref name="value"/> as <see cref="Write{T}"/> would write it (the same options).</summary>
    internal static byte[] Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    /// <summary>The size of <paramref name="value"/> as <see cref="Write{T}"/> would write it.</summary>
    internal static int SerializedBytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options).Length;

    private static void WriteBytes(string file, byte[] bytes)
    {
        var folder = Path.GetDirectoryName(file) ?? throw new IOException("A storage record has no folder.");
        var temporary = Path.Combine(folder, $"{Path.GetFileName(file)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, file, overwrite: true);
        }
        catch
        {
            TryDeleteFile(temporary);
            throw;
        }
    }

    /// <summary>
    /// A create-only write: a temporary file in the same folder, flushed,
    /// then moved into place only if nothing is there yet. False when the
    /// target already existed (the temporary file is removed; the target is
    /// left as it is).
    /// </summary>
    internal static bool WriteCreateOnly<T>(string file, T value)
    {
        var folder = Path.GetDirectoryName(file) ?? throw new IOException("A storage record has no folder.");
        var temporary = Path.Combine(folder, $"{Path.GetFileName(file)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(file) || Directory.Exists(file))
            {
                TryDeleteFile(temporary);
                return false;
            }
            File.Move(temporary, file, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(file))
        {
            // Another writer won the race: its record stands.
            TryDeleteFile(temporary);
            return false;
        }
        catch
        {
            TryDeleteFile(temporary);
            throw;
        }
    }

    internal static StorageReadStatus Read<T>(string file, out T? value) where T : class => Read(file, out value, MaximumRecordBytes);

    /// <summary>As <see cref="Read{T}(string, out T)"/>, with a larger bound for the per-location records.</summary>
    internal static StorageReadStatus Read<T>(string file, out T? value, int maximumBytes) where T : class
    {
        value = null;
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists)
                return Directory.Exists(file) ? StorageReadStatus.Unreadable : StorageReadStatus.Absent;
            if (IsLink(info) || info.Length == 0 || info.Length > maximumBytes)
                return StorageReadStatus.Unreadable;
            value = JsonSerializer.Deserialize<T>(File.ReadAllBytes(file), Options);
            return value is null ? StorageReadStatus.Unreadable : StorageReadStatus.Read;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            value = null;
            return StorageReadStatus.Unreadable;
        }
    }

    /// <summary>The catalogue's id file: 32 lowercase hexadecimal characters.</summary>
    internal static StorageReadStatus ReadCatalogueId(string catalogue, out string? id)
    {
        id = null;
        var file = Path.Combine(catalogue, StorageLayout.CatalogueIdFile);
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists)
                return Directory.Exists(file) ? StorageReadStatus.Unreadable : StorageReadStatus.Absent;
            if (IsLink(info) || info.Length is 0 or > 64)
                return StorageReadStatus.Unreadable;
            var text = File.ReadAllText(file).Trim();
            if (!IsId(text))
                return StorageReadStatus.Unreadable;
            id = text;
            return StorageReadStatus.Read;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return StorageReadStatus.Unreadable;
        }
    }

    internal static void WriteText(string file, string text)
    {
        var folder = Path.GetDirectoryName(file) ?? throw new IOException("A storage file has no folder.");
        var temporary = Path.Combine(folder, $"{Path.GetFileName(file)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.ASCII.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, file, overwrite: true);
        }
        catch
        {
            TryDeleteFile(temporary);
            throw;
        }
    }

    internal static bool IsId(string? text) =>
        text is { Length: 32 } && text.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static string NewId() => Guid.NewGuid().ToString("N");

    internal static bool IsLink(FileSystemInfo info) =>
        info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// True when any component of <paramref name="path"/> that exists now
    /// (the path itself and every ancestor) is a link or reparse point, or is
    /// a file where a folder is expected. Unreadable counts as true (fail closed).
    /// </summary>
    internal static bool LinkInPath(string path, string? boundary = null)
    {
        try
        {
            var stop = boundary is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(boundary));
            for (var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); folder is not null; folder = Path.GetDirectoryName(folder))
            {
                if (File.Exists(folder))
                    return true;
                var info = new DirectoryInfo(folder);
                if (info.Exists && IsLink(info))
                    return true;
                // The walk ends at the boundary, which is itself checked.
                if (stop is not null && string.Equals(folder, stop, StringComparison.OrdinalIgnoreCase))
                    break;
            }
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>The folder is plain, reached without a link (see <see cref="StorageLayout.LinkInPath"/>), and carries <paramref name="catalogueId"/>.</summary>
    internal static bool IsConfirmedCatalogue(StorageLayout layout, string folder, string catalogueId) =>
        IsPlainFolder(folder) && !layout.LinkInPath(folder) && ReadCatalogueId(folder, out var id) == StorageReadStatus.Read && id == catalogueId;

    /// <summary>True when the folder exists, is a real folder and is not a link.</summary>
    internal static bool IsPlainFolder(string folder)
    {
        var info = new DirectoryInfo(folder);
        return info.Exists && !IsLink(info);
    }

    internal static void TryDeleteFile(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Removes a folder only if it is empty; anything in it keeps it.</summary>
    internal static void TryRemoveEmptyFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder, recursive: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
