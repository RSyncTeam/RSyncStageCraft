using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// The owner's stored-file
/// actions and the rules other work reads. Each change is one write to the
/// state record under the record lock; nothing here touches a stored file,
/// so nothing here needs a reload.
/// </summary>
public static class StorageWork
{
    /// <summary>
    /// 4.5: work at a location pauses while any retention record could name
    /// one of its files: either retention journal (this or another game
    /// process's, or one that cannot be read) or this process's marker. The
    /// shared-look journal lives in the settings folder, so it pauses every
    /// location's work. Read only: nothing is cleared here. Null when work may run.
    /// </summary>
    public static string? RetentionPause(StorageLayout layout, StorageCommitRecord commit, HumanCatalogueProcess process, string sharedHoldFolder,
        Func<bool> retentionMarkerSet)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(commit);
        ArgumentNullException.ThrowIfNull(retentionMarkerSet);
        foreach (var (root, what) in new[] { (layout.Catalogue(commit.Root), "saved-look"), (layout.SharedRoot(sharedHoldFolder), "shared-look") })
        {
            switch (HumanCatalogueJournal.Probe(root, process, out _, out _, out _))
            {
                case HumanCatalogueJournalState.None:
                    break;
                case HumanCatalogueJournalState.Foreign:
                    return what + " files may still be held by another game process";
                case HumanCatalogueJournalState.Unreadable:
                    return what + " files' retention record could not be read";
                default:
                    return what + " files are still kept from an earlier load of this game process (restart the game)";
            }
        }
        return retentionMarkerSet() ? "saved-look files are still held in this game process (restart the game)" : null;
    }

    /// <summary>The location's state as recorded, or null when the record cannot be read.</summary>
    public static StorageLocationState? Location(StorageLayout layout, StorageCommitRecord commit) =>
        StorageCompressionStates.Current(layout)?.LocationOrNew(commit.CatalogueId, commit.Root);

    /// <summary>
    /// The one-time notice on upgrade. Shown when a legacy folder record
    /// was applied and the setting is on now, until the owner confirms (or
    /// turns the setting on in this build).
    /// </summary>
    public static bool NeedsUpgradeConfirmation(StorageLayout layout, bool settingOn)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (!settingOn || StorageCompressionStates.Current(layout) is not { } record || record.ExistingFilesConfirmed)
            return false;
        return StorageCompressionFolders.Read(layout, out var folders) == StorageReadStatus.Read && folders!.Applied ||
            StorageCompressionLocations.Read(layout, out var locations) == StorageReadStatus.Read && locations!.Locations.Any(location => location.Applied);
    }

    /// <summary>Existing files may be compressed in the background from now on.</summary>
    public static string? ConfirmExistingFiles(StorageLayout layout, IStorageLocks locks) =>
        StorageCompressionStates.Change(layout, locks, record => record with { ExistingFilesConfirmed = true }, out _);

    /// <summary>
    /// 4.4: "Decompress stored files", after the owner's confirmation and
    /// after the setting was turned off. Refused while a STOP is raised at
    /// the location, or when RSC's records name none of its folders there.
    /// <paramref name="stillCurrent"/>,
    /// when given, is the committed Off token's check, called under the record
    /// lock before anything is changed; false changes nothing and returns
    /// <see cref="Superseded"/>, so an older request never lands after a newer On.
    /// </summary>
    public static string? RequestDecompression(StorageLayout layout, IStorageLocks locks, StorageCommitRecord commit, Func<bool>? stillCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(commit);
        if (StorageCompressionLocations.RscFolders(layout, commit.CatalogueId, commit.Root, decompression: true).Count == 0)
            return "RSC's records name none of the folders at this data root as RSC's; there is nothing it may decompress";
        var superseded = false;
        var failure = ChangeLocation(layout, locks, commit, location =>
        {
            if (stillCurrent is not null && !stillCurrent())
            {
                superseded = true;
                return null;
            }
            return location.Stop is not null ? null : location with { Wanted = StorageWorkMode.Decompress };
        }, location => location.Stop is not null ? StopRefusal : null);
        return failure ?? (superseded ? Superseded : null);
    }

    /// <summary>4.4: "Stop decompression": the work ends between files; any entry it leaves is cancelled as in 4.3.</summary>
    public static string? StopDecompression(StorageLayout layout, IStorageLocks locks, StorageCommitRecord commit) =>
        ChangeLocation(layout, locks, commit, location => location.Wanted == StorageWorkMode.Decompress ? location with { Wanted = StorageWorkMode.None } : null, null);

    /// <summary>The refusal when the preference authority no longer reads the application's token; nothing was changed.</summary>
    public const string Superseded = "a newer compression choice was saved; this one was not applied";

    /// <summary>
    /// "Compress RSC files" turned on or off: recorded for display; the worker reads the setting itself.
    /// <paramref name="stillCurrent"/>, when given, is called under the
    /// record lock before anything is changed; false changes nothing and
    /// returns <see cref="Superseded"/>. <paramref name="confirms"/> false (a
    /// migrated On, addendum A3) never sets <c>ExistingFilesConfirmed</c>, so
    /// the legacy notice still asks.
    /// </summary>
    public static string? SettingChanged(StorageLayout layout, IStorageLocks locks, StorageCommitRecord commit, bool on, Func<bool>? stillCurrent = null,
        bool confirms = true)
    {
        var superseded = false;
        var failure = StorageCompressionStates.Change(layout, locks, record =>
        {
            if (stillCurrent is not null && !stillCurrent())
            {
                superseded = true;
                return null;
            }
            var location = record.LocationOrNew(commit.CatalogueId, commit.Root);
            // Turning compression on stops a decompression first, so the two never run against each other; this build's own choice confirms D-A.
            var wanted = on ? StorageWorkMode.Compress : location.Wanted == StorageWorkMode.Compress ? StorageWorkMode.None : location.Wanted;
            var confirmed = record.ExistingFilesConfirmed || on && confirms;
            // The same application resumed at a later load or after a peer's commit writes nothing when
            // the record already says so.
            if (record.Location(commit.CatalogueId, commit.Root) is not null && location.Wanted == wanted && confirmed == record.ExistingFilesConfirmed)
                return null;
            return record.With(location with { Wanted = wanted }) with { ExistingFilesConfirmed = confirmed };
        }, out _);
        return failure ?? (superseded ? Superseded : null);
    }

    /// <summary>"Check stored files": re-hashed when idle. A hash STOP is cleared by a check that finds every file matching.</summary>
    public static string? RequestCheck(StorageLayout layout, IStorageLocks locks, StorageCommitRecord commit) =>
        ChangeLocation(layout, locks, commit, location => location with { CheckRequested = true }, null);

    /// <summary>
    /// 4.7: the owner's explicit reset of an interrupt STOP. It removes that
    /// file's entry, so its count starts again. Never offered for a hash STOP,
    /// which a check clears.
    /// </summary>
    public static string? ResetInterrupt(StorageLayout layout, IStorageLocks locks, StorageCommitRecord commit) =>
        ChangeLocation(layout, locks, commit, location => location.Stop is { Kind: StorageStopKind.Interrupt, Hash: { } hash }
            ? location.WithoutHash(hash) with { Stop = null }
            : null, location => location.Stop is { Kind: StorageStopKind.Interrupt } ? null : "no file interrupts the work here");

    /// <summary>
    /// After "Remove these saved looks" (the store's own removal), the
    /// STOP and the file's entry go once the file is gone from both the
    /// saved looks and the download cache. A file still present keeps them.
    /// </summary>
    public static string? AfterRemoval(StorageLayout layout, IStorageLocks locks, StorageCommitRecord commit, StorageStopMarker? expected = null) =>
        ChangeLocation(layout, locks, commit, location =>
        {
            if (location.Stop is not { Hash: { } hash } || expected is not null && !StorageCompressionStates.SameStop(expected, location.Stop))
                return null;
            var store = Path.Combine(layout.Catalogue(commit.Root), StorageCompressionScope.StoreBlobs, hash + StorageCompressionScope.StoreBlobExtension);
            var cache = Path.Combine(layout.Cache(commit.Root), StorageCompressionScope.CacheFormat, StorageCompressionScope.CacheBlobs, hash[..2], hash);
            return File.Exists(store) || File.Exists(cache) ? null : location.WithoutHash(hash) with { Stop = null };
        }, null);

    /// <summary>The STOP's saved looks as the store lists them now (label and short id), for "Remove these saved looks".</summary>
    public static (IReadOnlyList<(string Label, string ShortId)> Looks, int Unreadable) StopLooks(StorageLayout layout, StorageCommitRecord commit)
    {
        if (Location(layout, commit)?.Stop is not { Hash: { } hash })
            return ([], 0);
        return HumanCatalogueStore.UsingReadOnly(layout.Catalogue(commit.Root), hash);
    }

    /// <summary>
    /// 4.7 and 5.3: a migration and "Clear old downloads" are refused at a
    /// location with a STOP; a migration also while any file entry remains
    /// there. Null when allowed. Fail closed when the record cannot be read.
    /// </summary>
    public static string? Refusal(StorageLayout layout, string catalogueId, string? root, bool entriesToo)
    {
        if (StorageCompressionStates.Current(layout) is not { } record)
            return StorageCompressionStates.Unreadable;
        if (record.Location(catalogueId, root) is not { } location)
            return null;
        if (location.Stop is not null)
            return "stored-file work at that location is stopped (see Settings, Storage)";
        if (entriesToo && location.Entries.Count != 0)
            return "stored-file work at that location has unfinished file entries; let it finish, or remove the stop, first";
        return null;
    }

    public const string StopRefusal = "stored-file work at this data root is stopped; resolve the stop in Settings, Storage first";

    private static string? ChangeLocation(StorageLayout layout, IStorageLocks locks, StorageCommitRecord commit,
        Func<StorageLocationState, StorageLocationState?> change, Func<StorageLocationState, string?>? refusal)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(locks);
        ArgumentNullException.ThrowIfNull(commit);
        string? refused = null;
        var failure = StorageCompressionStates.Change(layout, locks, record =>
        {
            var location = record.LocationOrNew(commit.CatalogueId, commit.Root);
            refused = refusal?.Invoke(location);
            if (refused is not null)
                return null;
            var next = change(location);
            return next is null ? null : record.With(next);
        }, out _);
        return failure ?? refused;
    }
}
