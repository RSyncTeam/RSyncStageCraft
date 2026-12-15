using System.Text.Json.Serialization;

namespace RSyncStageCraft.Core.Storage;

/// <summary>Who may clear a folder's compression attribute.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StorageFolderOwner>))]
public enum StorageFolderOwner
{
    /// <summary>RSC set it, and may clear it.</summary>
    Rsc,

    /// <summary>It was compressed before RSC enabled the setting; never cleared.</summary>
    User,

    /// <summary>RSC cannot tell who compressed it; never cleared.</summary>
    Uncertain,
}

/// <summary>Where an entry's sequence is. Each state is written before its action.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StorageFolderState>))]
public enum StorageFolderState
{
    Creating,
    Setting,
    Set,
    Clearing,
}

/// <summary>One folder, by a fixed relative name (never a path).</summary>
public sealed record StorageFolderEntry(string Name, StorageFolderOwner Owner, StorageFolderState State);

/// <summary>
/// <c>storage-compression-folders.json</c>, format
/// <c>rsc-storage-compression-folders-1</c>, bound to the commit record.
/// <see cref="Applied"/> is false in a fresh record: the first enable then
/// records an already compressed folder as the user's; later, one with no
/// entry is uncertain.
/// </summary>
public sealed record StorageCompressionFolderRecord(
    string Format,
    string CatalogueId,
    long Generation,
    string? Root,
    bool Applied,
    IReadOnlyList<StorageFolderEntry> Entries)
{
    public const string CurrentFormat = "rsc-storage-compression-folders-1";
}

/// <summary>
/// The "Compress new files" setting, applied to
/// the active layout's folders at a Ready load, after the cache's constructor
/// has created its folders and before any RSC write is in flight.
/// <list type="bullet">
/// <item>While the setting has never been on (no record), nothing is touched, written or called.</item>
/// <item>Every read-modify-write is made under the storage record lock; if it is held elsewhere, nothing is done at this load.</item>
/// <item>A record that does not name the active layout, or cannot be read, is never acted on: it is replaced by an empty one.</item>
/// <item>An entry is authoritative; a shard's owner is never inferred from its parent; intent is written before each action;
/// children are set before the parent, and the parent is cleared first.</item>
/// <item>The saved-look store creates its blobs folder only when it is first built, after this runs. With the setting
/// on, a missing blobs folder is created here first (intent written before), so the store's first write inherits the
/// attribute at this load, with no extra reload. The store accepts the folder as it finds it.</item>
/// </list>
/// </summary>
public static class StorageCompressionFolders
{
    public const string CatalogueBlobs = "catalogue:blobs";
    public const string CacheBlobs = "cache:v1/blobs";
    public const string CacheTemporary = "cache:v1/tmp";
    public const string ShardPrefix = "cache:v1/blobs/";

    /// <summary>The note when another load or game process holds the record lock (the running process retries on it).</summary>
    public const string LockBusyNote = "Folder compression was not applied at this load: storage compression is in use by another load or game process.";

    /// <summary>
    /// The note when the preference
    /// authority no longer reads the application's token. Nothing was changed;
    /// it is never shown as applied.
    /// </summary>
    public const string SupersededNote = "Folder compression was not changed: a newer compression choice was saved.";

    /// <summary>The fixed folders, in the order they are set (after the shards): the parent of the shards last.</summary>
    private static readonly string[] SetOrder = [CacheTemporary, CatalogueBlobs, CacheBlobs];

    /// <summary>
    /// Applies the setting to the active layout's folders. Returns the notes
    /// for Settings, Storage (relative names, never paths).
    /// <paramref name="writer"/> is a test seam (it must read back).
    /// <paramref name="stillCurrent"/>, when given, is called once after
    /// the record lock is taken and before anything is changed (it reads the
    /// preference authority without the lock, which is never taken twice);
    /// false ends the application with <see cref="SupersededNote"/>.
    /// </summary>
    public static IReadOnlyList<string> Apply(StorageLayout layout, bool settingOn, IFileCompression? compression, IStorageLocks locks,
        Func<StorageLayout, StorageCompressionFolderRecord, bool>? writer = null, Func<string, bool>? isLocalFixed = null, bool perLocation = false,
        Func<bool>? stillCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(locks);
        writer ??= TryWrite;
        var notes = new List<string>();
        // Never on: no record, so nothing is touched, written or called.
        if (!settingOn && !File.Exists(layout.CompressionFoldersPath) && !Directory.Exists(layout.CompressionFoldersPath))
            return notes;
        if (compression is null)
        {
            notes.Add("Folder compression is not available in this build; no folder was changed.");
            return notes;
        }
        using var hold = locks.TryRecord();
        if (hold is null)
        {
            notes.Add(LockBusyNote);
            return notes;
        }
        if (stillCurrent is not null && !stillCurrent())
        {
            notes.Add(SupersededNote);
            return notes;
        }
        if (StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit) != StorageReadStatus.Read)
        {
            notes.Add("Folder compression was not applied: the storage location record could not be read.");
            return notes;
        }
        if (!StorageFiles.IsConfirmedCatalogue(layout, layout.Catalogue(commit!.Root), commit.CatalogueId))
        {
            notes.Add("Folder compression was not applied: the saved looks folder could not be confirmed.");
            return notes;
        }
        // The location's own entry is mirrored into the legacy record first, and taken back after.
        if (perLocation && !StorageCompressionLocations.Before(layout, commit!, writer, notes))
            return notes;
        try
        {
            ApplyLocked(layout, commit!, settingOn, compression, writer, isLocalFixed, notes);
        }
        finally
        {
            if (perLocation)
                StorageCompressionLocations.After(layout, commit!, notes);
        }
        return notes;
    }

    private static void ApplyLocked(StorageLayout layout, StorageCommitRecord commit, bool settingOn, IFileCompression compression,
        Func<StorageLayout, StorageCompressionFolderRecord, bool> writer, Func<string, bool>? isLocalFixed, List<string> notes)
    {
        var status = Read(layout, out var existing);
        if (status == StorageReadStatus.Absent)
        {
            existing = Empty(commit);
        }
        else if (status == StorageReadStatus.Unreadable || !Bound(existing!, commit))
        {
            notes.Add(status == StorageReadStatus.Unreadable
                ? "The folder compression record could not be read; no folder was cleared, and it was started again."
                : "Folders of an earlier storage location were left as they were; the folder compression record was started again.");
            existing = Empty(commit);
            if (!writer(layout, existing))
            {
                notes.Add("The folder compression record could not be written; no folder was changed.");
                return;
            }
        }
        var run = new Run(layout, commit.Root, compression, writer, notes);
        if (settingOn)
        {
            foreach (var folder in new[] { layout.Catalogue(commit.Root), layout.Cache(commit.Root) }.Where(Directory.Exists))
            {
                // Check for a local fixed drive before inspecting the volume.
                if (isLocalFixed is not null && !isLocalFixed(folder))
                {
                    notes.Add("Folder compression was not applied: the storage location is not on a local fixed drive.");
                    return;
                }
                if (compression.VolumeRefusal(folder) is { } refusal)
                {
                    notes.Add("Folder compression was not applied: " + refusal.TrimEnd('.') + ".");
                    return;
                }
            }
            run.Enable(existing!);
        }
        else
        {
            run.Disable(existing!);
        }
    }

    /// <summary>How an <see cref="Apply"/> carrying a token ended: Applied, Superseded or Busy.</summary>
    public static StoragePreferenceStep Outcome(IReadOnlyList<string> notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        return notes.Contains(LockBusyNote) ? StoragePreferenceStep.Busy
            : notes.Contains(SupersededNote) ? StoragePreferenceStep.Superseded
            : StoragePreferenceStep.Applied;
    }

    /// <summary>The record, if it can be read and every entry is one of the fixed names; otherwise Unreadable.</summary>
    public static StorageReadStatus Read(StorageLayout layout, out StorageCompressionFolderRecord? value)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var status = StorageFiles.Read(layout.CompressionFoldersPath, out value);
        if (status == StorageReadStatus.Read && !Valid(value!))
        {
            value = null;
            return StorageReadStatus.Unreadable;
        }
        return status;
    }

    /// <summary>True for the fixed names only: the three folders and the 256 shards.</summary>
    public static bool IsName(string? name) =>
        name is CatalogueBlobs or CacheBlobs or CacheTemporary ||
        name is not null && name.StartsWith(ShardPrefix, StringComparison.Ordinal) && StorageCompressionScope.IsShard(name[ShardPrefix.Length..]);

    /// <summary>A name's folder, recomputed from the layout for the active root (never stored).</summary>
    public static string PathOf(StorageLayout layout, string? root, string name) => name switch
    {
        CatalogueBlobs => Path.Combine(layout.Catalogue(root), StorageCompressionScope.StoreBlobs),
        CacheBlobs => Path.Combine(layout.Cache(root), StorageCompressionScope.CacheFormat, StorageCompressionScope.CacheBlobs),
        CacheTemporary => Path.Combine(layout.Cache(root), StorageCompressionScope.CacheFormat, StorageCompressionScope.CacheTemporary),
        _ when IsName(name) => Path.Combine(layout.Cache(root), StorageCompressionScope.CacheFormat, StorageCompressionScope.CacheBlobs, name[ShardPrefix.Length..]),
        _ => throw new ArgumentException("Not a folder name of the compression record.", nameof(name)),
    };

    internal static bool TryWrite(StorageLayout layout, StorageCompressionFolderRecord record)
    {
        try
        {
            StorageFiles.Write(layout.CompressionFoldersPath, record);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return Read(layout, out var back) == StorageReadStatus.Read && Same(back!, record);
    }

    private static bool Same(StorageCompressionFolderRecord left, StorageCompressionFolderRecord right) =>
        left.Format == right.Format && left.CatalogueId == right.CatalogueId && left.Generation == right.Generation &&
        StorageLayout.SameRoot(left.Root, right.Root) && left.Applied == right.Applied && left.Entries.SequenceEqual(right.Entries);

    private static StorageCompressionFolderRecord Empty(StorageCommitRecord commit) =>
        new(StorageCompressionFolderRecord.CurrentFormat, commit.CatalogueId, commit.Generation, commit.Root, false, []);

    private static bool Bound(StorageCompressionFolderRecord record, StorageCommitRecord commit) =>
        record.CatalogueId == commit.CatalogueId && record.Generation == commit.Generation && StorageLayout.SameRoot(record.Root, commit.Root);

    private static bool Valid(StorageCompressionFolderRecord record) =>
        record.Format == StorageCompressionFolderRecord.CurrentFormat && StorageFiles.IsId(record.CatalogueId) && record.Generation >= 1 &&
        (record.Root is null || StorageDestination.Normalize(record.Root, out _) is not null) && record.Entries is not null &&
        record.Entries.All(entry => entry is not null && IsName(entry.Name) && Enum.IsDefined(entry.Owner) && Enum.IsDefined(entry.State)) &&
        record.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() == record.Entries.Count;

    /// <summary>One application: the record as it stands, each phase one intent write, its actions, then one result write.</summary>
    private sealed class Run(StorageLayout layout, string? root, IFileCompression compression,
        Func<StorageLayout, StorageCompressionFolderRecord, bool> writer, List<string> notes)
    {
        private StorageCompressionFolderRecord current = null!;
        private Dictionary<string, StorageFolderEntry> entries = null!;

        internal void Enable(StorageCompressionFolderRecord start)
        {
            Load(start);
            // Recovery: an interrupted clear is finished (the setting is on again; step 3 may set the folder again as RSC's).
            var clearing = entries.Values.Where(entry => entry.State == StorageFolderState.Clearing).Select(entry => entry.Name).ToList();
            if (clearing.Count != 0 && !Clear(clearing))
                return;

            // Step 1: what already exists with no entry, with no native call. Compressed: the user's on a first run, uncertain later.
            var firstRun = !current.Applied;
            var found = firstRun;
            foreach (var name in ExistingNames())
            {
                if (entries.TryGetValue(name, out var known))
                {
                    // Recovery: the store's blobs folder appeared after its intent write and before its owner was
                    // recorded (the run stopped in between). Its owner is decided from the folder as it is now.
                    if (name == CatalogueBlobs && known.State == StorageFolderState.Creating)
                    {
                        var decided = BlobsOwnerFromFolder(known);
                        // RSC's stays Creating, so step 3 sets it; any other owner keeps the folder as it is.
                        entries[name] = new StorageFolderEntry(name, decided,
                            decided == StorageFolderOwner.Rsc ? StorageFolderState.Creating : StorageFolderState.Set);
                        found = true;
                        continue;
                    }
                    // Recovery: a folder created under another owner's entry is in place.
                    if (known is { State: StorageFolderState.Creating, Owner: not StorageFolderOwner.Rsc })
                    {
                        entries[name] = known with { State = StorageFolderState.Set };
                        found = true;
                    }
                    continue;
                }
                if (compression.IsFolderCompressed(PathOf(layout, root, name)) == true)
                {
                    entries[name] = new StorageFolderEntry(name, firstRun ? StorageFolderOwner.User : StorageFolderOwner.Uncertain, StorageFolderState.Set);
                    found = true;
                }
            }
            if (found && !Save(applied: true, "the folders found could not be recorded; no folder was changed"))
                return;

            // Step 1b: the saved-look store's blobs folder, created before the store's first write.
            if (!CreateStoreBlobs())
                return;

            // Step 2: the missing shards, intent first. A shard under a parent RSC does not own is never RSC's.
            var blobs = PathOf(layout, root, CacheBlobs);
            if (Plain(blobs))
            {
                var parentOwner = entries.TryGetValue(CacheBlobs, out var parent) ? parent.Owner : StorageFolderOwner.Rsc;
                var missing = StorageCompressionScope.ShardNames().Select(shard => ShardPrefix + shard)
                    .Where(name => !Directory.Exists(PathOf(layout, root, name)) && !File.Exists(PathOf(layout, root, name))).ToList();
                if (missing.Count != 0)
                {
                    foreach (var name in missing)
                        entries[name] = new StorageFolderEntry(name, entries.TryGetValue(name, out var known) ? known.Owner : parentOwner, StorageFolderState.Creating);
                    if (!Save(applied: true, "the shard folders to create could not be recorded; no folder was created"))
                        return;
                    var created = false;
                    foreach (var name in missing)
                    {
                        try
                        {
                            Directory.CreateDirectory(PathOf(layout, root, name));
                            // Created under the entry: a folder that inherits a compression RSC does not own is set as it stands.
                            if (entries[name].Owner != StorageFolderOwner.Rsc)
                            {
                                entries[name] = entries[name] with { State = StorageFolderState.Set };
                                created = true;
                            }
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            notes.Add($"Folder {name} could not be created ({exception.GetType().Name}).");
                        }
                    }
                    if (created && !Save(applied: true, "the created shard folders could not be recorded"))
                        return;
                }
            }

            // Step 3: children before parents. A folder with no entry that is not compressed becomes RSC's; an RSC entry not yet set is set (again).
            var targets = new List<string>();
            foreach (var name in Ordered(ExistingNames()))
            {
                if (entries.TryGetValue(name, out var entry))
                {
                    if (entry.Owner == StorageFolderOwner.Rsc && entry.State != StorageFolderState.Set)
                        targets.Add(name);
                }
                else if (compression.IsFolderCompressed(PathOf(layout, root, name)) == false)
                {
                    targets.Add(name);
                }
            }
            if (targets.Count != 0)
            {
                foreach (var name in targets)
                    entries[name] = new StorageFolderEntry(name, StorageFolderOwner.Rsc, StorageFolderState.Setting);
                if (!Save(applied: true, "the folders to set could not be recorded; no folder was changed"))
                    return;
                var failed = 0;
                foreach (var name in targets)
                {
                    var path = PathOf(layout, root, name);
                    if (Plain(path) && compression.SetFolder(path, on: true))
                        entries[name] = entries[name] with { State = StorageFolderState.Set };
                    else
                        failed++;
                }
                if (!Save(applied: true, "the folders set could not be recorded; the next load records them again"))
                    return;
                if (failed != 0)
                    notes.Add($"{failed} folder(s) could not be set to compress new files; the next load tries again.");
            }
            foreach (var entry in entries.Values.Where(entry => entry.Owner == StorageFolderOwner.Uncertain).OrderBy(entry => entry.Name, StringComparer.Ordinal))
                notes.Add($"Folder {entry.Name}: RSC cannot tell whether it set this folder's compression; it was left as it is.");
            var set = entries.Values.Count(entry => entry.Owner == StorageFolderOwner.Rsc && entry.State == StorageFolderState.Set);
            notes.Add($"New files are compressed: {set} folder(s) set by RSC, {entries.Values.Count(entry => entry.Owner == StorageFolderOwner.User)} " +
                "already compressed before (left as they are).");
        }

        internal void Disable(StorageCompressionFolderRecord start)
        {
            Load(start);
            // An RSC entry being created whose folder never appeared is dropped; one that exists is RSC's and is cleared.
            var dropped = false;
            foreach (var entry in entries.Values.ToList())
            {
                if (entry.Owner == StorageFolderOwner.Rsc && !Directory.Exists(PathOf(layout, root, entry.Name)))
                {
                    entries.Remove(entry.Name);
                    dropped = true;
                }
            }
            if (dropped && !Save(current.Applied, "the folder compression record could not be written; no folder was changed"))
                return;
            var targets = entries.Values.Where(entry => entry.Owner == StorageFolderOwner.Rsc).Select(entry => entry.Name).ToList();
            if (targets.Count != 0)
                Clear(targets);
            var kept = entries.Values.Count(entry => entry.Owner != StorageFolderOwner.Rsc);
            if (kept != 0)
                notes.Add($"{kept} folder(s) RSC did not set (or cannot tell) keep their compression.");
        }

        /// <summary>
        /// Creates the saved-look store's missing blobs folder under a Creating entry written first
        /// with an owner RSC never sets or clears (uncertain, or the user's), then decides its owner from
        /// the new folder itself (<see cref="BlobsOwnerFromFolder"/>); RSC's only when it is not compressed,
        /// and then step 3 sets it at this load. A run that stops in between leaves the intent: step 1 of
        /// the next enable decides the owner from the folder, and a disable leaves the folder as it is.
        /// The owner is decided again at every load that has to create the folder.
        /// False only when the record could not be written (the run stops, as at every other step).
        /// </summary>
        private bool CreateStoreBlobs()
        {
            var catalogue = layout.Catalogue(root);
            var path = PathOf(layout, root, CatalogueBlobs);
            if (!Plain(catalogue) || Directory.Exists(path) || File.Exists(path))
                return true;
            entries.TryGetValue(CatalogueBlobs, out var known);
            // Intent first, as uncertain (never set or cleared): if the run stops after the folder appears, step 1 of a
            // later enable decides its owner from the folder as it is, and a disable leaves it as it is.
            entries[CatalogueBlobs] = new StorageFolderEntry(CatalogueBlobs, known?.Owner == StorageFolderOwner.User ? StorageFolderOwner.User : StorageFolderOwner.Uncertain,
                StorageFolderState.Creating);
            if (!Save(applied: true, "the saved looks' blobs folder to create could not be recorded; no folder was created"))
                return false;
            try
            {
                Directory.CreateDirectory(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The entry stays Creating with no folder: a later enable creates it again and decides its owner again.
                notes.Add($"Folder {CatalogueBlobs} could not be created ({exception.GetType().Name}).");
                return true;
            }
            var owner = BlobsOwnerFromFolder(known);
            // RSC's: Creating, so step 3 sets it at this load. Otherwise it is kept as it is.
            entries[CatalogueBlobs] = new StorageFolderEntry(CatalogueBlobs, owner,
                owner == StorageFolderOwner.Rsc ? StorageFolderState.Creating : StorageFolderState.Set);
            return Save(applied: true, "the created blobs folder could not be recorded");
        }

        /// <summary>
        /// The owner of the store's blobs folder RSC has just created, read from the folder itself:
        /// not compressed, RSC's; compressed, it inherited a compression RSC never set (the user's, or the
        /// entry's own owner if that is not RSC's; uncertain if it was RSC's); unreadable, uncertain.
        /// </summary>
        private StorageFolderOwner BlobsOwnerFromFolder(StorageFolderEntry? known) => compression.IsFolderCompressed(PathOf(layout, root, CatalogueBlobs)) switch
        {
            false => StorageFolderOwner.Rsc,
            true when known is { Owner: StorageFolderOwner.User } => StorageFolderOwner.User,
            true when known is null => StorageFolderOwner.User,
            true => StorageFolderOwner.Uncertain,
            null => StorageFolderOwner.Uncertain,
        };

        /// <summary>Clears RSC's folders, parents first: intent, the calls, then the entries removed.</summary>
        private bool Clear(List<string> names)
        {
            var ordered = Ordered(names).Reverse().ToList();
            foreach (var name in ordered)
                entries[name] = entries[name] with { State = StorageFolderState.Clearing };
            if (!Save(current.Applied, "the folders to clear could not be recorded; no folder was changed"))
                return false;
            var failed = 0;
            foreach (var name in ordered)
            {
                var path = PathOf(layout, root, name);
                if (!Directory.Exists(path) && !File.Exists(path))
                    entries.Remove(name);
                else if (Plain(path) && compression.SetFolder(path, on: false))
                    entries.Remove(name);
                else
                    failed++;
            }
            if (!Save(current.Applied, "the cleared folders could not be recorded; the next load clears them again"))
                return false;
            if (failed != 0)
                notes.Add($"{failed} folder(s) could not be cleared; the next load tries again.");
            return true;
        }

        private void Load(StorageCompressionFolderRecord start)
        {
            current = start;
            entries = start.Entries.ToDictionary(entry => entry.Name, StringComparer.Ordinal);
        }

        private bool Save(bool applied, string failure)
        {
            var next = current with { Applied = applied, Entries = entries.Values.OrderBy(entry => entry.Name, StringComparer.Ordinal).ToList() };
            if (!writer(layout, next))
            {
                notes.Add("Folder compression: " + failure + ".");
                return false;
            }
            current = next;
            return true;
        }

        /// <summary>The fixed folders and shards that exist now as plain folders reached without a link.</summary>
        private IEnumerable<string> ExistingNames()
        {
            var names = new List<string>();
            foreach (var name in SetOrder)
            {
                if (Plain(PathOf(layout, root, name)))
                    names.Add(name);
            }
            if (names.Contains(CacheBlobs))
            {
                foreach (var shard in StorageCompressionScope.ShardNames())
                {
                    if (Plain(PathOf(layout, root, ShardPrefix + shard)))
                        names.Add(ShardPrefix + shard);
                }
            }
            return names;
        }

        /// <summary>Children before parents: the shards, then the cache's temporary folder, the store's blobs, and the shards' parent last.</summary>
        private static IEnumerable<string> Ordered(IEnumerable<string> names)
        {
            var list = names.ToList();
            return list.Where(name => name.StartsWith(ShardPrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)
                .Concat(SetOrder.Where(list.Contains));
        }

        private bool Plain(string path) => StorageFiles.IsPlainFolder(path) && !layout.LinkInPath(path);
    }
}
