namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// A pending "Clear old downloads" request, format
/// <c>rsc-storage-clear-old-downloads-1</c>, for the download cache of a
/// location other than the active one. <see cref="NoOlderBuildConfirmed"/>:
/// for the settings folder's older default only, the owner confirmed that no
/// build without storage coordination is installed.
/// </summary>
public sealed record StorageClearDownloadsRequest(string Format, string CatalogueId, string? Root, bool NoOlderBuildConfirmed)
{
    public const string CurrentFormat = "rsc-storage-clear-old-downloads-1";
}

/// <summary>
/// "Clear old downloads". An old root keeps its
/// download cache (up to its limit, 20 GiB by default) after a redirect; this deletes that cache's
/// files. It deletes files, so it is guarded like a move:
/// <list type="bullet">
/// <item>it is recorded now and carried out only at a load, under the
/// exclusive in-use lock, holding the maintenance byte with no slot held;</item>
/// <item>it is refused while that location has a STOP, while any retention
/// journal or marker could name a file of that cache, and for the settings
/// folder's older default while an older build without storage coordination might use it, unless
/// the owner confirms none is installed;</item>
/// <item>every path is checked for links, and only the cache's own files are
/// deleted: hash-named files in its shard folders and the files in its
/// temporary folder. Folders are left in place.</item>
/// </list>
/// </summary>
public static class StorageClearDownloads
{
    public const string OlderBuildRefusal =
        "the settings folder's older download cache may still be used by a build older than S1; confirm that none is installed first";

    public static StorageReadStatus Read(StorageLayout layout, out StorageClearDownloadsRequest? value)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var status = StorageFiles.Read(layout.ClearDownloadsPath, out value);
        if (status == StorageReadStatus.Read && (value!.Format != StorageClearDownloadsRequest.CurrentFormat || !StorageFiles.IsId(value.CatalogueId) ||
            value.Root is not null && StorageDestination.Normalize(value.Root, out _) is null))
        {
            value = null;
            return StorageReadStatus.Unreadable;
        }
        return status;
    }

    /// <summary>The old cache's size in bytes (its own files only), for Settings; null when it cannot be read or is reached through a link.</summary>
    public static long? Size(StorageLayout layout, string? root)
    {
        ArgumentNullException.ThrowIfNull(layout);
        try
        {
            return Files(layout, root)?.Sum(file => file.Length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Records the request for the next load. Null when recorded, otherwise why not (nothing written).</summary>
    public static string? Request(StorageLayout layout, StorageCommitRecord active, string catalogueId, string? root, bool noOlderBuildConfirmed,
        string? installId)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(active);
        if (StorageLayout.SameRoot(root, active.Root))
            return "That is the active data root's download cache; use \"Clear unused\" for it.";
        if (!StorageKnownLocations.Read(layout).Any(location => location.CatalogueId == catalogueId && StorageLayout.SameRoot(location.Root, root)))
            return "That location is not in the list of locations used.";
        if (root is null && !noOlderBuildConfirmed)
            return char.ToUpperInvariant(OlderBuildRefusal[0]) + OlderBuildRefusal[1..] + ".";
        if (Ownership(layout, root, installId) is { } owner)
            return char.ToUpperInvariant(owner[0]) + owner[1..] + ".";
        if (StorageWork.Refusal(layout, catalogueId, root, entriesToo: false) is { } work)
            return char.ToUpperInvariant(work[0]) + work[1..] + ".";
        try
        {
            StorageFiles.Write(layout.ClearDownloadsPath, new StorageClearDownloadsRequest(StorageClearDownloadsRequest.CurrentFormat, catalogueId, root, noOlderBuildConfirmed));
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"The request could not be saved ({exception.GetType().Name}).";
        }
    }

    /// <summary>Withdraws a pending request; true when none remains.</summary>
    public static bool Withdraw(StorageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        StorageFiles.TryDeleteFile(layout.ClearDownloadsPath);
        return !File.Exists(layout.ClearDownloadsPath) && !Directory.Exists(layout.ClearDownloadsPath);
    }

    /// <summary>
    /// At a load, with the location record in place: a pending request is
    /// carried out only when <paramref name="allowStart"/> (the exclusive
    /// in-use lock and the record lock are held, nothing postponed). A refusal
    /// keeps the request, with a note; a request that was carried out is removed.
    /// </summary>
    internal static void AtLoad(StorageStartupContext context, StorageCommitRecord active, bool allowStart, bool postponed, List<string> notes)
    {
        var layout = context.Layout;
        var status = Read(layout, out var request);
        if (status == StorageReadStatus.Absent)
            return;
        if (status == StorageReadStatus.Unreadable)
        {
            notes.Add("The \"Clear old downloads\" request could not be read; nothing was deleted. Ask again in Settings, Storage.");
            StorageFiles.TryDeleteFile(layout.ClearDownloadsPath);
            return;
        }
        if (!allowStart)
        {
            notes.Add(postponed
                ? "Clearing old downloads was postponed: saved looks or downloads are in use by another load or game process. The request stays pending."
                : "Clearing old downloads waits for a load that can use the storage alone. The request stays pending.");
            return;
        }
        var refusal = Refusal(context, active, request!);
        if (refusal is not null)
        {
            notes.Add($"Old downloads were not cleared: {refusal}. The request stays pending; withdraw it in Settings, Storage.");
            return;
        }
        // Design 2.1: another root's files only under its exclusive root lock, so no other installation is using or taking it over.
        using var rootLock = request!.Root is { } oldRoot ? context.Roots!.Locks.TryRoot(oldRoot, exclusive: true) : null;
        if (request.Root is not null && rootLock is null)
        {
            notes.Add("Old downloads were not cleared: that data root is in use by another installation or game. The request stays pending.");
            return;
        }
        if (Ownership(layout, request.Root, context.InstallId) is { } owner)
        {
            notes.Add($"Old downloads were not cleared: {owner}. The request stays pending; withdraw it in Settings, Storage.");
            return;
        }
        // The maintenance byte with no slot held: no stored-file work and no other new-build load is using the storage.
        using var maintenance = context.Slots!.TryMaintenance();
        if (maintenance is null || context.Slots.OtherSlotsInUse(ownSlot: -1))
        {
            notes.Add("Old downloads were not cleared: stored files are in use by another load or game process. The request stays pending.");
            return;
        }
        int removed = 0, failed = 0;
        long bytes = 0;
        IReadOnlyList<FileInfo>? files;
        try
        {
            files = Files(layout, request!.Root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            notes.Add($"Old downloads were not cleared: the old cache could not be listed ({exception.GetType().Name}). The request stays pending.");
            return;
        }
        if (files is null)
        {
            notes.Add("Old downloads were not cleared: the old cache is reached through a link. The request stays pending.");
            return;
        }
        foreach (var file in files)
        {
            try
            {
                // Each file is checked again just before it is deleted.
                if (StorageFiles.IsLink(file) || layout.LinkInPath(file.DirectoryName!))
                {
                    failed++;
                    continue;
                }
                var length = file.Length;
                file.Delete();
                removed++;
                bytes += length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }
        StorageFiles.TryDeleteFile(layout.ClearDownloadsPath);
        notes.Add($"Old downloads were cleared: {removed} file(s), {bytes} byte(s)" + (failed == 0 ? "." : $"; {failed} file(s) could not be removed and were left."));
    }

    private static string? Refusal(StorageStartupContext context, StorageCommitRecord active, StorageClearDownloadsRequest request)
    {
        var layout = context.Layout;
        if (context.Slots is null || context.Roots is null)
            return "this build cannot check the storage slots";
        if (StorageLayout.SameRoot(request.Root, active.Root))
            return "that is the active data root's download cache";
        if (request.Root is null && !request.NoOlderBuildConfirmed)
            return OlderBuildRefusal;
        if (StorageWork.Refusal(layout, request.CatalogueId, request.Root, entriesToo: false) is { } work)
            return work;
        var location = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, 1, request.Root, request.CatalogueId);
        if (StorageWork.RetentionPause(layout, location, context.Process, context.SharedHoldFolder, context.RetentionMarkerSet) is { } retention)
            return retention;
        return null;
    }

    /// <summary>
    /// Design 2.1: another data root's cache is cleared only while its owner
    /// file names this installation and the root is not on the inherited list
    /// (a copied settings folder's roots need the take-over first). The
    /// settings folder's older default belongs to this settings folder.
    /// </summary>
    private static string? Ownership(StorageLayout layout, string? root, string? installId)
    {
        if (root is null)
            return null;
        if (installId is null)
            return "this installation's identity is not known at this load";
        if (StorageIdentity.InheritedRoots(layout).Any(inherited => StorageLayout.SameRoot(inherited, root)))
            return "that data root came with a copied settings folder; take it over first";
        return StorageRootAccess.ReadOwner(root, out var owner) switch
        {
            StorageReadStatus.Read when owner == installId => null,
            StorageReadStatus.Read => StorageRootAccess.OwnedByAnother,
            StorageReadStatus.Absent => "that data root has no owner file naming this installation",
            _ => "that data root's owner file could not be read",
        };
    }

    /// <summary>The cache's own files at a root: hash-named files in its shard folders, and the files in its temporary folder. Null when reached through a link.</summary>
    private static IReadOnlyList<FileInfo>? Files(StorageLayout layout, string? root)
    {
        var cache = layout.Cache(root);
        if (!Directory.Exists(cache))
            return [];
        var format = Path.Combine(cache, StorageCompressionScope.CacheFormat);
        var blobs = Path.Combine(format, StorageCompressionScope.CacheBlobs);
        var temporary = Path.Combine(format, StorageCompressionScope.CacheTemporary);
        foreach (var folder in new[] { cache, format, blobs, temporary })
        {
            if (Directory.Exists(folder) && (layout.LinkInPath(folder) || !StorageFiles.IsPlainFolder(folder)))
                return null;
        }
        var found = new List<FileInfo>();
        if (Directory.Exists(blobs))
        {
            foreach (var shard in new DirectoryInfo(blobs).EnumerateDirectories())
            {
                if (StorageFiles.IsLink(shard) || !StorageCompressionScope.IsShard(shard.Name))
                    continue;
                found.AddRange(shard.EnumerateFiles().Where(file => !StorageFiles.IsLink(file) && StorageCompressionScope.IsHash(file.Name) &&
                    file.Name.StartsWith(shard.Name, StringComparison.Ordinal)));
            }
        }
        if (Directory.Exists(temporary))
            found.AddRange(new DirectoryInfo(temporary).EnumerateFiles().Where(file => !StorageFiles.IsLink(file)));
        return found;
    }
}
