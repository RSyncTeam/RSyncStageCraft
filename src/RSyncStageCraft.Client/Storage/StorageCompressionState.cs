using System.Text.Json.Serialization;

namespace RSyncStageCraft.Core.Storage;

[JsonConverter(typeof(JsonStringEnumConverter<StorageFileOperation>))]
public enum StorageFileOperation
{
    None,
    Compress,
    Decompress,
}

/// <summary>
/// One file's entry, from its first attempt until it
/// is removed. <see cref="Open"/>: an attempt began and has not ended in a
/// known way. <see cref="NeedsHash"/>: the file may have changed and is not
/// yet verified. <see cref="Interrupted"/>: attempts that ended with no known
/// outcome (a crash), kept across changes of operation. <see cref="Store"/>:
/// the file is the saved looks' <c>blobs/&lt;hash&gt;.blob</c>, not the
/// download cache's file of the same hash; the two are separate entries, so
/// recovery always acts on the copy that was changed.
/// </summary>
public sealed record StorageFileEntry(string Hash, StorageFileOperation Operation, bool Open, bool NeedsHash, int Interrupted, bool Store = false);

[JsonConverter(typeof(JsonStringEnumConverter<StorageStopKind>))]
public enum StorageStopKind
{
    /// <summary>A hash mismatch, or a file that could not be read back: cleared by a check that finds every file matching.</summary>
    Hash,

    /// <summary>"This file interrupts the work": cleared only by "Remove these saved looks" or the owner's reset.</summary>
    Interrupt,

    /// <summary>A folder could not be listed: cleared by a check that lists and matches every file.</summary>
    Listing,
}

/// <summary>
/// The STOP marker. It names the location (by the
/// entry that holds it), the generation it was raised at (display only), the
/// file's hash, and every saved look (by label) that uses the file, and
/// whether the download cache holds it.
/// </summary>
public sealed record StorageStopMarker(
    StorageStopKind Kind,
    long Generation,
    string? Hash,
    IReadOnlyList<string> SavedLooks,
    bool InCache,
    string Text,
    long AtUtcTicks);

/// <summary>What the background work at a location is asked to do.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StorageWorkMode>))]
public enum StorageWorkMode
{
    /// <summary>Nothing beyond recovery of open entries.</summary>
    None,

    /// <summary>"Compress RSC files" is on: existing files in RSC's folders are compressed.</summary>
    Compress,

    /// <summary>"Decompress stored files" was asked for (4.4).</summary>
    Decompress,
}

/// <summary>A run's counts, for the status line. Names no path.</summary>
public sealed record StorageWorkResult(
    int Files,
    int Changed,
    int AlreadyInState,
    int Busy,
    long LogicalBytes,
    long OnDiskBytes,
    long AtUtcTicks,
    string Text);

/// <summary>
/// One location's state, keyed by catalogue id and
/// root. Nothing in it is keyed by generation, and nothing in it is cleared by
/// a redirect, so A → B → A finds A's entries and STOP again.
/// </summary>
public sealed record StorageLocationState(
    string CatalogueId,
    string? Root,
    StorageWorkMode Wanted,
    bool CheckRequested,
    StorageWorkResult? LastResult,
    StorageWorkResult? LastCheck,
    IReadOnlyList<StorageFileEntry> Entries,
    StorageStopMarker? Stop)
{
    /// <summary>True when this entry is the location <paramref name="catalogueId"/> at <paramref name="root"/>.</summary>
    public bool Is(string catalogueId, string? root) =>
        string.Equals(CatalogueId, catalogueId, StringComparison.Ordinal) && StorageLayout.SameRoot(Root, root);

    /// <summary>The entry of one copy: the download cache's file (<paramref name="store"/> false) or the saved looks' file.</summary>
    public StorageFileEntry? Entry(string hash, bool store = false) =>
        Entries.FirstOrDefault(entry => entry.Store == store && string.Equals(entry.Hash, hash, StringComparison.Ordinal));

    /// <summary>This location with <paramref name="entry"/> replacing that copy's entry (null removes it).</summary>
    public StorageLocationState WithEntry(string hash, StorageFileEntry? entry, bool store = false)
    {
        var copy = entry?.Store ?? store;
        var rest = Entries.Where(known => !(known.Store == copy && string.Equals(known.Hash, hash, StringComparison.Ordinal)));
        return this with { Entries = Ordered(entry is null ? rest : rest.Append(entry)) };
    }

    /// <summary>This location without any entry for <paramref name="hash"/>, in either copy.</summary>
    public StorageLocationState WithoutHash(string hash) =>
        this with { Entries = Ordered(Entries.Where(known => !string.Equals(known.Hash, hash, StringComparison.Ordinal))) };

    private static List<StorageFileEntry> Ordered(IEnumerable<StorageFileEntry> entries) =>
        entries.OrderBy(known => known.Hash, StringComparer.Ordinal).ThenBy(known => known.Store).ToList();
}

/// <summary>
/// <c>storage-compression-state.json</c>, format
/// <c>rsc-storage-compression-state-1</c>. <see cref="ExistingFilesConfirmed"/>
/// is D-A's one-time confirmation: existing files are compressed only once it
/// is true (set when the owner confirms the upgrade notice, or turns the
/// setting on in this build).
/// </summary>
public sealed record StorageCompressionStateRecord(string Format, bool ExistingFilesConfirmed, IReadOnlyList<StorageLocationState> Locations)
{
    public const string CurrentFormat = "rsc-storage-compression-state-1";

    /// <summary>At most this many locations are kept; the oldest with no entry, STOP or request goes first.</summary>
    public const int MaximumLocations = 32;

    /// <summary>A file's entries at one location, at most.</summary>
    public const int MaximumEntries = 4096;

    public static StorageCompressionStateRecord Empty { get; } = new(CurrentFormat, false, []);

    public StorageLocationState? Location(string catalogueId, string? root) => Locations.FirstOrDefault(location => location.Is(catalogueId, root));

    /// <summary>The location's state, or a new one (nothing requested) when it has none yet.</summary>
    public StorageLocationState LocationOrNew(string catalogueId, string? root) =>
        Location(catalogueId, root) ?? new StorageLocationState(catalogueId, root, StorageWorkMode.None, false, null, null, [], null);

    /// <summary>This record with <paramref name="location"/> replacing its location's state.</summary>
    public StorageCompressionStateRecord With(StorageLocationState location)
    {
        ArgumentNullException.ThrowIfNull(location);
        var others = Locations.Where(known => !known.Is(location.CatalogueId, location.Root)).ToList();
        // A location with nothing to keep is still kept (its wanted state and results); the bound drops idle ones first.
        while (others.Count >= MaximumLocations)
        {
            var idle = others.FirstOrDefault(known => known.Entries.Count == 0 && known.Stop is null && known.Wanted == StorageWorkMode.None && !known.CheckRequested);
            // Then one that keeps only results or a compression wish (the worker reads the setting itself); never one with
            // file entries, a STOP, a decompression request or a check request.
            idle ??= others.FirstOrDefault(known => known.Entries.Count == 0 && known.Stop is null && known.Wanted != StorageWorkMode.Decompress &&
                !known.CheckRequested);
            if (idle is null)
                break;
            others.Remove(idle);
        }
        // Still full: the caller's write is refused (see ChangeLocked), so the record never exceeds its bound.
        others.Add(location);
        return this with { Locations = others };
    }
}

/// <summary>
/// The state record's reads and writes. Every change
/// is made under the storage record lock, taken for that one write only, re-read
/// under it, written, and read back. Nothing here waits for the lock.
/// </summary>
public static class StorageCompressionStates
{
    public const string Busy = "storage compression is being changed by another load or game process";
    public const string Unreadable = "the storage compression state could not be read; nothing was changed (see Settings, Storage)";
    public const string TooMany = "too many data roots or files have unfinished stored-file work; nothing was changed (resolve a stop in Settings, Storage)";

    public static StorageReadStatus Read(StorageLayout layout, out StorageCompressionStateRecord? value)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var status = StorageFiles.Read(layout.CompressionStatePath, out value, StorageFiles.MaximumLocationRecordBytes);
        if (status == StorageReadStatus.Read && !Valid(value!))
        {
            value = null;
            return StorageReadStatus.Unreadable;
        }
        return status;
    }

    /// <summary>The record as it stands (absent: empty); null when it cannot be read.</summary>
    public static StorageCompressionStateRecord? Current(StorageLayout layout) => Read(layout, out var record) switch
    {
        StorageReadStatus.Read => record,
        StorageReadStatus.Absent => StorageCompressionStateRecord.Empty,
        _ => null,
    };

    /// <summary>
    /// One change under the record lock: <paramref name="change"/> gets the
    /// record as it stands (absent: empty) and returns the new record, or null
    /// to write nothing (its refusal then stands). Null when written (or
    /// nothing to write); otherwise why not, with nothing changed.
    /// </summary>
    public static string? Change(StorageLayout layout, IStorageLocks locks, Func<StorageCompressionStateRecord, StorageCompressionStateRecord?> change,
        out StorageCompressionStateRecord? written)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(locks);
        ArgumentNullException.ThrowIfNull(change);
        written = null;
        using var hold = locks.TryRecord();
        if (hold is null)
            return Busy;
        return ChangeLocked(layout, change, out written);
    }

    /// <summary>As <see cref="Change"/>, for a caller that already holds the record lock.</summary>
    internal static string? ChangeLocked(StorageLayout layout, Func<StorageCompressionStateRecord, StorageCompressionStateRecord?> change,
        out StorageCompressionStateRecord? written)
    {
        written = null;
        if (Current(layout) is not { } current)
            return Unreadable;
        var next = change(current);
        if (next is null || next == current)
        {
            written = current;
            return null;
        }
        // A record over its bounds would read back as unreadable and pause all work for good: refused before it is written.
        // Counts within their bounds can still make a record larger than its reader's
        // byte bound, so the serialized size is checked too; on refusal the existing readable record stays as it was.
        if (next.Locations.Count > StorageCompressionStateRecord.MaximumLocations ||
            next.Locations.Any(location => location.Entries.Count > StorageCompressionStateRecord.MaximumEntries))
            return TooMany;
        switch (TryWrite(layout, next))
        {
            case WriteResult.TooLarge:
                return TooMany;
            case WriteResult.Failed:
                return "the storage compression state could not be written; nothing was changed";
        }
        written = next;
        return null;
    }

    internal enum WriteResult
    {
        Written,
        TooLarge,
        Failed,
    }

    internal static WriteResult TryWrite(StorageLayout layout, StorageCompressionStateRecord record)
    {
        try
        {
            if (!StorageFiles.WriteWithin(layout.CompressionStatePath, record, StorageFiles.MaximumLocationRecordBytes))
                return WriteResult.TooLarge;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return WriteResult.Failed;
        }
        return Read(layout, out var back) == StorageReadStatus.Read && Same(back!, record) ? WriteResult.Written : WriteResult.Failed;
    }

    private static bool Same(StorageCompressionStateRecord left, StorageCompressionStateRecord right) =>
        left.Format == right.Format && left.ExistingFilesConfirmed == right.ExistingFilesConfirmed && left.Locations.Count == right.Locations.Count &&
        left.Locations.Zip(right.Locations).All(pair => SameLocation(pair.First, pair.Second));

    private static bool SameLocation(StorageLocationState left, StorageLocationState right) =>
        left.Is(right.CatalogueId, right.Root) && left.Wanted == right.Wanted && left.CheckRequested == right.CheckRequested &&
        left.LastResult == right.LastResult && left.LastCheck == right.LastCheck && left.Entries.SequenceEqual(right.Entries) &&
        SameStop(left.Stop, right.Stop);

    internal static bool SameStop(StorageStopMarker? left, StorageStopMarker? right) =>
        left is null ? right is null : right is not null && left.Kind == right.Kind && left.Generation == right.Generation && left.Hash == right.Hash &&
            left.SavedLooks.SequenceEqual(right.SavedLooks) && left.InCache == right.InCache && left.Text == right.Text && left.AtUtcTicks == right.AtUtcTicks;

    private static bool Valid(StorageCompressionStateRecord record) =>
        record.Format == StorageCompressionStateRecord.CurrentFormat && record.Locations is not null &&
        record.Locations.Count <= StorageCompressionStateRecord.MaximumLocations &&
        record.Locations.All(location => location is not null && StorageFiles.IsId(location.CatalogueId) &&
            (location.Root is null || StorageDestination.Normalize(location.Root, out _) is not null) && Enum.IsDefined(location.Wanted) &&
            location.Entries is not null && location.Entries.Count <= StorageCompressionStateRecord.MaximumEntries &&
            location.Entries.All(entry => entry is not null && StorageCompressionScope.IsHash(entry.Hash) && Enum.IsDefined(entry.Operation) &&
                entry.Interrupted is >= 0 and <= StorageBackgroundWorker.InterruptLimit) &&
            location.Entries.Select(entry => (entry.Hash, entry.Store)).Distinct().Count() == location.Entries.Count &&
            (location.Stop is null || Enum.IsDefined(location.Stop.Kind) && location.Stop.SavedLooks is not null &&
                (location.Stop.Hash is null || StorageCompressionScope.IsHash(location.Stop.Hash)))) &&
        record.Locations.Select(location => (location.CatalogueId, Root: location.Root is null ? null : StorageLayout.Normalize(location.Root).ToUpperInvariant()))
            .Distinct().Count() == record.Locations.Count;
}

/// <summary>
/// One location's folder owners, keyed by catalogue
/// id and root (never by generation). <see cref="Cleared"/>: folders that were
/// RSC's and whose attribute RSC cleared when the setting was turned off.
/// The legacy record drops such a folder; this record keeps it, so "Decompress
/// stored files" still knows which folders' files RSC compressed. Never
/// mirrored into the legacy record.
/// </summary>
public sealed record StorageLocationFolders(string CatalogueId, string? Root, bool Applied, IReadOnlyList<StorageFolderEntry> Entries,
    IReadOnlyList<string>? Cleared = null)
{
    public bool Is(string catalogueId, string? root) =>
        string.Equals(CatalogueId, catalogueId, StringComparison.Ordinal) && StorageLayout.SameRoot(Root, root);
}

/// <summary>
/// <c>storage-compression-locations.json</c>, format
/// <c>rsc-storage-compression-locations-1</c>. <see cref="LastMirror"/> is
/// the legacy folder record exactly as this build last wrote it, so a later
/// load can tell that a legacy build ran in between.
/// </summary>
public sealed record StorageCompressionLocationsRecord(string Format, IReadOnlyList<StorageLocationFolders> Locations, StorageCompressionFolderRecord? LastMirror)
{
    public const string CurrentFormat = "rsc-storage-compression-locations-1";

    public const int MaximumLocations = 32;

    public static StorageCompressionLocationsRecord Empty { get; } = new(CurrentFormat, [], null);
}

/// <summary>
/// The per-location folder record and its mirror
/// into the legacy implementation's <c>storage-compression-folders.json</c>. Called under the
/// record lock only, around each folder application.
/// <list type="bullet">
/// <item>An entry for a location RSC applied before is never reset.</item>
/// <item>The legacy record is copied into a location's new entry once, and
/// only if it matches the current commit.</item>
/// <item>The active location's entry is mirrored into the legacy record,
/// always written with the active commit's catalogue id, generation and root,
/// so a legacy reader never discards it after A → B → A.</item>
/// <item>The mirror runs both ways: if the legacy record differs from what this
/// build last wrote, a legacy build ran in between, and its entries for the
/// active location are merged back first. The more cautious owner wins.</item>
/// </list>
/// </summary>
public static class StorageCompressionLocations
{
    public static StorageReadStatus Read(StorageLayout layout, out StorageCompressionLocationsRecord? value)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var status = StorageFiles.Read(layout.CompressionLocationsPath, out value, StorageFiles.MaximumLocationRecordBytes);
        if (status == StorageReadStatus.Read && !Valid(value!))
        {
            value = null;
            return StorageReadStatus.Unreadable;
        }
        return status;
    }

    /// <summary>
    /// Before an application, under the record lock: the active location's
    /// entry is found (or made, from a matching legacy record), merged with an
    /// legacy build's changes, and written into the legacy record bound to the
    /// commit. False (with a note) when nothing may be applied.
    /// </summary>
    internal static bool Before(StorageLayout layout, StorageCommitRecord commit, Func<StorageLayout, StorageCompressionFolderRecord, bool> writer, List<string> notes)
    {
        var status = Read(layout, out var record);
        if (status == StorageReadStatus.Unreadable)
        {
            notes.Add("The per-location folder record could not be read; no folder was changed.");
            return false;
        }
        record ??= StorageCompressionLocationsRecord.Empty;
        var oldStatus = StorageCompressionFolders.Read(layout, out var old);
        var entry = record.Locations.FirstOrDefault(location => location.Is(commit.CatalogueId, commit.Root));
        if (entry is null)
        {
            // Copied once, and only from a record that matches the current commit.
            entry = oldStatus == StorageReadStatus.Read && Bound(old!, commit)
                ? new StorageLocationFolders(commit.CatalogueId, commit.Root, old!.Applied, old.Entries)
                : new StorageLocationFolders(commit.CatalogueId, commit.Root, false, []);
        }
        else if (oldStatus == StorageReadStatus.Read && string.Equals(old!.CatalogueId, commit.CatalogueId, StringComparison.Ordinal) &&
            StorageLayout.SameRoot(old.Root, commit.Root) && (record.LastMirror is null || !SameRecord(old, record.LastMirror)))
        {
            entry = Merge(entry, old);
            notes.Add("An older build changed the folder compression record; its changes were merged back (the more cautious owner kept).");
        }
        var mirror = new StorageCompressionFolderRecord(StorageCompressionFolderRecord.CurrentFormat, commit.CatalogueId, commit.Generation, commit.Root,
            entry.Applied, entry.Entries.OrderBy(known => known.Name, StringComparer.Ordinal).ToList());
        if (!(oldStatus == StorageReadStatus.Read && SameRecord(old!, mirror)) && !writer(layout, mirror))
        {
            notes.Add("The folder compression record could not be written; no folder was changed.");
            return false;
        }
        if (!Save(layout, record, entry, mirror))
        {
            notes.Add("The per-location folder record could not be written; no folder was changed.");
            return false;
        }
        return true;
    }

    /// <summary>After an application, under the record lock: the legacy record as the application left it becomes the active location's entry.</summary>
    internal static void After(StorageLayout layout, StorageCommitRecord commit, List<string> notes)
    {
        if (StorageCompressionFolders.Read(layout, out var applied) != StorageReadStatus.Read || !Bound(applied!, commit))
            return;
        var status = Read(layout, out var record);
        if (status == StorageReadStatus.Unreadable)
            return;
        var before = record?.Locations.FirstOrDefault(location => location.Is(commit.CatalogueId, commit.Root));
        var entry = new StorageLocationFolders(commit.CatalogueId, commit.Root, applied!.Applied, applied.Entries, Cleared(before, applied.Entries));
        if (!Save(layout, record ?? StorageCompressionLocationsRecord.Empty, entry, applied))
            notes.Add("The per-location folder record could not be updated; the next application records it again.");
    }

    /// <summary>
    /// The folders RSC owns at a location. For compression (the default): RSC's
    /// folders whose attribute is set. For <paramref name="decompression"/>
    /// and recovery: also the folders RSC set and later cleared, since their
    /// files may still be compressed; never a folder any record names as the
    /// user's or uncertain.
    /// </summary>
    public static IReadOnlyList<string> RscFolders(StorageLayout layout, string catalogueId, string? root, bool decompression = false)
    {
        if (Read(layout, out var record) != StorageReadStatus.Read)
            return [];
        if (record!.Locations.FirstOrDefault(location => location.Is(catalogueId, root)) is not { } location)
            return [];
        var set = location.Entries.Where(entry => entry.Owner == StorageFolderOwner.Rsc && entry.State == StorageFolderState.Set).Select(entry => entry.Name);
        if (!decompression)
            return set.ToList();
        // Decompression and recovery: every folder RSC owns, in any state (one whose clear failed stays "clearing" and may hold compressed files).
        set = location.Entries.Where(entry => entry.Owner == StorageFolderOwner.Rsc).Select(entry => entry.Name);
        var named = location.Entries.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        return set.Concat((location.Cleared ?? []).Where(name => !named.Contains(name))).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The cleared folders after an application: those cleared before and not
    /// named now, plus RSC's folders that the application dropped (it cleared
    /// them). A folder named again (set again, or recorded as another owner's) leaves the list.
    /// </summary>
    private static List<string> Cleared(StorageLocationFolders? before, IReadOnlyList<StorageFolderEntry> now)
    {
        var named = now.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        var dropped = (before?.Entries ?? []).Where(entry => entry.Owner == StorageFolderOwner.Rsc && !named.Contains(entry.Name)).Select(entry => entry.Name);
        return (before?.Cleared ?? []).Concat(dropped).Where(name => !named.Contains(name)).Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Merges an older build's record into the location's entry. Where both
    /// name a folder, the more cautious owner wins (the user's, then
    /// uncertain, then RSC's), with that side's state; where both say RSC's,
    /// the older build's state stands, as it acted last. A folder only the
    /// older build names keeps its owner there. An RSC folder only this build
    /// names was dropped by the older build after clearing it, so it is
    /// dropped too (a later enable decides it again).
    /// </summary>
    internal static StorageLocationFolders Merge(StorageLocationFolders current, StorageCompressionFolderRecord old)
    {
        static int Caution(StorageFolderOwner owner) => owner switch
        {
            StorageFolderOwner.User => 2,
            StorageFolderOwner.Uncertain => 1,
            _ => 0,
        };
        var merged = new Dictionary<string, StorageFolderEntry>(StringComparer.Ordinal);
        foreach (var mine in current.Entries)
        {
            if (mine.Owner != StorageFolderOwner.Rsc)
                merged[mine.Name] = mine;
        }
        foreach (var theirs in old.Entries)
        {
            if (merged.TryGetValue(theirs.Name, out var mine) && Caution(mine.Owner) >= Caution(theirs.Owner))
                continue;
            merged[theirs.Name] = theirs;
        }
        return current with { Applied = current.Applied || old.Applied, Entries = merged.Values.OrderBy(entry => entry.Name, StringComparer.Ordinal).ToList() };
    }

    private static bool Save(StorageLayout layout, StorageCompressionLocationsRecord record, StorageLocationFolders entry, StorageCompressionFolderRecord mirror)
    {
        var others = record.Locations.Where(location => !location.Is(entry.CatalogueId, entry.Root)).ToList();
        if (others.Count >= StorageCompressionLocationsRecord.MaximumLocations)
        {
            // Never reset an applied location's entry: drop only one that was never applied.
            var unused = others.FirstOrDefault(location => !location.Applied && location.Entries.Count == 0);
            if (unused is null)
                return false;
            others.Remove(unused);
        }
        others.Add(entry with
        {
            Entries = entry.Entries.OrderBy(known => known.Name, StringComparer.Ordinal).ToList(),
            Cleared = (entry.Cleared ?? []).OrderBy(name => name, StringComparer.Ordinal).ToList(),
        });
        var next = new StorageCompressionLocationsRecord(StorageCompressionLocationsRecord.CurrentFormat, others, mirror);
        try
        {
            // Never larger than its reader's bound; on refusal the existing record stays as it was.
            if (!StorageFiles.WriteWithin(layout.CompressionLocationsPath, next, StorageFiles.MaximumLocationRecordBytes))
                return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return Read(layout, out var back) == StorageReadStatus.Read && back!.Locations.Count == next.Locations.Count &&
            back.Locations.Zip(next.Locations).All(pair => SameLocation(pair.First, pair.Second)) &&
            back.LastMirror is not null && SameRecord(back.LastMirror, mirror);
    }

    private static bool Bound(StorageCompressionFolderRecord record, StorageCommitRecord commit) =>
        record.CatalogueId == commit.CatalogueId && record.Generation == commit.Generation && StorageLayout.SameRoot(record.Root, commit.Root);

    internal static bool SameRecord(StorageCompressionFolderRecord left, StorageCompressionFolderRecord right) =>
        left.Format == right.Format && left.CatalogueId == right.CatalogueId && left.Generation == right.Generation &&
        StorageLayout.SameRoot(left.Root, right.Root) && left.Applied == right.Applied &&
        left.Entries.OrderBy(entry => entry.Name, StringComparer.Ordinal).SequenceEqual(right.Entries.OrderBy(entry => entry.Name, StringComparer.Ordinal));

    private static bool SameLocation(StorageLocationFolders left, StorageLocationFolders right) =>
        left.Is(right.CatalogueId, right.Root) && left.Applied == right.Applied && left.Entries.SequenceEqual(right.Entries) &&
        (left.Cleared ?? []).SequenceEqual(right.Cleared ?? []);

    private static bool Valid(StorageCompressionLocationsRecord record) =>
        record.Format == StorageCompressionLocationsRecord.CurrentFormat && record.Locations is not null &&
        record.Locations.Count <= StorageCompressionLocationsRecord.MaximumLocations &&
        record.Locations.All(location => location is not null && StorageFiles.IsId(location.CatalogueId) &&
            (location.Root is null || StorageDestination.Normalize(location.Root, out _) is not null) && location.Entries is not null &&
            location.Entries.All(entry => entry is not null && StorageCompressionFolders.IsName(entry.Name) && Enum.IsDefined(entry.Owner) &&
                Enum.IsDefined(entry.State)) &&
            location.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() == location.Entries.Count &&
            (location.Cleared ?? []).All(name => StorageCompressionFolders.IsName(name)));
}
