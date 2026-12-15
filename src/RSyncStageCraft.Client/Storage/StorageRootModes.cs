using System.Text.Json.Serialization;

namespace RSyncStageCraft.Core.Storage;

/// <summary>What RSC may delete on its own at a data root.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StorageRootMode>))]
public enum StorageRootMode
{
    /// <summary>As today: the cache trims and cleans up, and verification removes damaged entries.</summary>
    Managed,

    /// <summary>The root held the owner's content when first chosen: RSC deletes nothing there on its own.</summary>
    HandsOff,
}

public sealed record StorageRootModeEntry(string Root, StorageRootMode Mode, long RecordedUtcTicks);

/// <summary>Live data root: <c>storage-root-modes.json</c> in the settings folder.</summary>
public sealed record StorageRootModeList(string Format, IReadOnlyList<StorageRootModeEntry> Roots)
{
    public const string CurrentFormat = "rsc-storage-root-modes-1";

    /// <summary>The list keeps at most this many managed roots (hands-off roots are always kept).</summary>
    public const int MaximumEntries = 64;
}

/// <summary>
/// The mode of each data root, decided
/// once when it is first chosen and kept across loads until the owner chooses
/// "Let RSC manage this data root". It lives in the settings folder, never in
/// the root. Each write is one read-modify-write under the storage record lock,
/// taken here to prevent concurrent writers losing a hands-off entry,
/// and under a lock within this process as well.
/// <list type="bullet">
/// <item>The settings folder's own default location (root null) is RSC's and always managed.</item>
/// <item>A root with no record is managed: every root this installation used
/// before this design is managed, as today.</item>
/// <item>An unreadable record makes every root hands-off (fail closed: nothing
/// is deleted), and nothing is written over it.</item>
/// </list>
/// </summary>
public static class StorageRootModes
{
    /// <summary>The mode a load or a session composes <paramref name="root"/> in.</summary>
    public static StorageRootMode ModeOf(StorageLayout layout, string? root)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (root is null)
            return StorageRootMode.Managed;
        return Read(layout, out var list) switch
        {
            StorageReadStatus.Absent => StorageRootMode.Managed,
            StorageReadStatus.Read => Find(list!, root)?.Mode ?? StorageRootMode.Managed,
            _ => StorageRootMode.HandsOff,
        };
    }

    /// <summary>The recorded mode of <paramref name="root"/>, or null when none is recorded (or the record is unreadable).</summary>
    public static StorageRootMode? Recorded(StorageLayout layout, string root)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Read(layout, out var list) == StorageReadStatus.Read ? Find(list!, root)?.Mode : null;
    }

    /// <summary>
    /// A switch's step 2: records <paramref name="mode"/>
    /// for <paramref name="root"/> unless a mode is already recorded, which is
    /// kept. Returns the mode in force, or null when the record is unreadable
    /// or cannot be written (the switch then fails; nothing was created).
    /// </summary>
    public static StorageRootMode? RecordIfAbsent(StorageLayout layout, string root, StorageRootMode mode, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Locked<StorageRootMode?>(layout, null, () =>
        {
            var status = Read(layout, out var list);
            if (status == StorageReadStatus.Unreadable)
                return null;
            if (status == StorageReadStatus.Read && Find(list!, root) is { } existing)
                return existing.Mode;
            return Write(layout, list, root, mode, utcNow) ? mode : null;
        });
    }

    /// <summary>
    /// "Let RSC manage this data root" (or a later explicit change): sets the
    /// mode of <paramref name="root"/>. False when the record is unreadable or
    /// cannot be written; nothing changes then.
    /// </summary>
    public static bool Set(StorageLayout layout, string root, StorageRootMode mode, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Locked(layout, false, () =>
        {
            var status = Read(layout, out var list);
            return status != StorageReadStatus.Unreadable && Write(layout, list, root, mode, utcNow);
        });
    }

    /// <summary>How long a write waits for the record lock (polled every 50 ms) before it fails; nothing is written then.</summary>
    public static readonly TimeSpan RecordLockBound = TimeSpan.FromSeconds(5);

    private static readonly object InProcess = new();

    /// <summary>
    /// One read-modify-write of the record: under a lock within this process
    /// and the storage record lock (the settings folder's <c>storage-compression.lock</c>),
    /// so no write is lost to another load or game process. The caller must
    /// not hold the record lock. <paramref name="busy"/> when it stays held.
    /// </summary>
    private static T Locked<T>(StorageLayout layout, T busy, Func<T> body)
    {
        var locks = new FileStorageLocks(layout);
        var deadline = DateTime.UtcNow + RecordLockBound;
        lock (InProcess)
        {
            while (true)
            {
                using var hold = locks.TryRecord();
                if (hold is not null)
                    return body();
                if (DateTime.UtcNow >= deadline)
                    return busy;
                Thread.Sleep(50);
            }
        }
    }

    private static bool Write(StorageLayout layout, StorageRootModeList? list, string root, StorageRootMode mode, DateTime utcNow)
    {
        if (StorageDestination.Normalize(root, out _) is not { } normalized)
            return false;
        var entries = (list?.Roots ?? []).Where(entry => !StorageLayout.SameRoot(entry.Root, normalized)).ToList();
        entries.Add(new StorageRootModeEntry(normalized, mode, utcNow.Ticks));
        // A hands-off record protects content, so it is never dropped. Only the
        // oldest managed records beyond the bound go (an unrecorded root is
        // managed anyway).
        var handsOff = entries.Where(entry => entry.Mode == StorageRootMode.HandsOff);
        var managed = entries.Where(entry => entry.Mode == StorageRootMode.Managed).OrderByDescending(entry => entry.RecordedUtcTicks)
            .Take(StorageRootModeList.MaximumEntries);
        var kept = handsOff.Concat(managed).OrderByDescending(entry => entry.RecordedUtcTicks).ToList();
        try
        {
            // Never larger than its reader accepts: a record that would be is not written.
            return StorageFiles.WriteWithin(layout.RootModesPath, new StorageRootModeList(StorageRootModeList.CurrentFormat, kept), StorageFiles.MaximumRecordBytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static StorageReadStatus Read(StorageLayout layout, out StorageRootModeList? list)
    {
        var status = StorageFiles.Read(layout.RootModesPath, out list);
        if (status != StorageReadStatus.Read)
            return status;
        if (list!.Format != StorageRootModeList.CurrentFormat || list.Roots is null ||
            list.Roots.Any(entry => entry is null || !Enum.IsDefined(entry.Mode) || StorageDestination.Normalize(entry.Root, out _) is null))
        {
            list = null;
            return StorageReadStatus.Unreadable;
        }
        return StorageReadStatus.Read;
    }

    private static StorageRootModeEntry? Find(StorageRootModeList list, string root) =>
        list.Roots.FirstOrDefault(entry => StorageLayout.SameRoot(entry.Root, root));
}
