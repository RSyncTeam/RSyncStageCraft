using System.Text.Json.Serialization;

namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// <c>install-id</c> in the settings folder. It is
/// written create-only, with the canonical path of the settings folder it was
/// issued for, and is never rewritten in place. A settings folder at another
/// path never keeps it.
/// </summary>
public sealed record StorageInstallId(string Format, string Id, string SettingsFolder)
{
    public const string CurrentFormat = "rsc-install-id-1";
}

/// <summary><c>storage-inherited-roots.json</c>, the roots a copied or moved settings folder inherited.</summary>
public sealed record StorageInheritedRoots(string Format, IReadOnlyList<string> Roots)
{
    public const string CurrentFormat = "rsc-storage-inherited-roots-1";
}

/// <summary>One location used, by catalogue id and root (null: the settings folder's older default).</summary>
public sealed record StorageLocationEntry(string CatalogueId, string? Root, long LastUsedUtcTicks);

/// <summary><c>storage-locations.json</c>, every location this installation has used.</summary>
public sealed record StorageLocationList(string Format, IReadOnlyList<StorageLocationEntry> Locations)
{
    public const string CurrentFormat = "rsc-storage-locations-1";

    /// <summary>The list is bounded; the least recently used entries beyond it are dropped.</summary>
    public const int MaximumEntries = 32;
}

/// <summary>One line of a root's claims log. For display and evidence only, never for decisions.</summary>
public sealed record StorageRootClaim(long AtUtcTicks, string InstallId, string? PreviousInstallId, string Action);

/// <summary><c>rsc-root-claims.json</c> in a data root. Bounded; the oldest lines are dropped.</summary>
public sealed record StorageRootClaimLog(string Format, IReadOnlyList<StorageRootClaim> Claims)
{
    public const string CurrentFormat = "rsc-root-claims-1";
    public const int MaximumClaims = 32;
}

/// <summary>What Settings, Storage offers when a load cannot use a data root.</summary>
public enum StorageRootOffer
{
    None,

    ChooseRoot,

    /// <summary>"Choose a data root" or, under D-G, "Take over this data root".</summary>
    TakeOver,

    /// <summary>The new installation's first load stopped after its rename attempts: "Try again".</summary>
    TryAgain,
}

/// <summary>A data root a load could not use, with what Settings offers. <see cref="Root"/> is for Settings, Storage only.</summary>
public sealed record StorageRootIssue(string Root, StorageRootOffer Offer, string Reason);

/// <summary>
/// What <see cref="StorageRootAccess.UseAtLoad"/>
/// decided. <see cref="Hold"/> is the shared <c>rsc-root.lock</c> hold the
/// load keeps while it uses the root. <see cref="Owned"/> is true only while
/// <c>rsc-owner</c> names this installation: background work needs it.
/// </summary>
public sealed record StorageRootUse(StorageLockHold? Hold, bool Owned, string? Refusal, StorageRootOffer Offer);

/// <summary>
/// What root coordination needs from outside the records. The plugin
/// passes one at every load. When a <see cref="StorageStartupContext"/> has
/// none, use the legacy defaults. Skip installation ID and root
/// coordination and use the settings folder as the default for a new installation.
/// Tests without a configured root exercise this path.
/// </summary>
public sealed record StorageRootContext(string DefaultRoot, IStorageRootLocks Locks)
{
    /// <summary>The canonical path of a folder (the final path from an open handle in production); null when it cannot be read.</summary>
    public Func<string, string?> CanonicalFolder { get; init; } = folder =>
    {
        try
        {
            return StorageLayout.Normalize(folder);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    };

    /// <summary>True when the path's volume is NTFS (design section 2.4).</summary>
    public Func<string, bool> IsNtfs { get; init; } = StorageRootAccess.NtfsVolume;

    /// <summary>
    /// Waits between two tries of the shared root lock (250 ms in
    /// production). The load resolves its storage during plugin construction,
    /// never on the game's framework thread.
    /// </summary>
    public Action<TimeSpan> Wait { get; init; } = Thread.Sleep;

    /// <summary>How long a shared open is retried while another installation holds the root exclusive for a moment.</summary>
    public TimeSpan SharedRetry { get; init; } = TimeSpan.FromSeconds(30);

    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
}

/// <summary>
/// This installation's id. Written create-only to
/// <c>install-id</c> with the settings folder's canonical path. A settings
/// folder found at another path (copied or moved) never keeps the id: under
/// the exclusive in-use lock only, the roots it inherited are written first,
/// then the old file is set aside, and only then a fresh id is written.
/// </summary>
public static class StorageIdentity
{
    /// <summary>The copy case needs the exclusive in-use lock, which another load or game of this settings folder holds.</summary>
    public const string Busy =
        "storage busy: this settings folder was copied or moved and needs a new installation id, but another load or game process is using it " +
        "(reload when only one game runs)";

    /// <summary>
    /// What is present, read only: true when the next step needs the
    /// exclusive in-use lock (a copied or moved settings folder, or an
    /// inherited-roots list to rebuild after a crash).
    /// </summary>
    public static bool NeedsExclusive(StorageLayout layout, StorageRootContext roots)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(roots);
        var status = Read(layout, out var record);
        if (status == StorageReadStatus.Unreadable)
            return false;
        if (NeedsRebuild(layout))
            return true;
        if (status == StorageReadStatus.Absent)
            return false;
        var here = roots.CanonicalFolder(layout.ConfigDirectory);
        return here is null || !SamePath(record!.SettingsFolder, here);
    }

    /// <summary>
    /// The id for this load; null when it is in place, otherwise why the load
    /// is unavailable (nothing else was changed).
    /// </summary>
    public static string? Ensure(StorageLayout layout, StorageRootContext roots, bool exclusive, List<string> notes, out string? id)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(notes);
        id = null;
        if (layout.LinkInPath(layout.ConfigDirectory))
            return "the plugin's settings folder is reached through a link; no installation id was read or written";
        var here = roots.CanonicalFolder(layout.ConfigDirectory);
        if (here is null)
            return "the plugin's settings folder's path could not be read; no installation id was read or written";
        try
        {
            if (NeedsRebuild(layout))
            {
                // A fresh id was issued (or is being issued) and the inherited list is gone: rebuild it before any root is checked.
                if (!exclusive)
                    return Busy;
                WriteInherited(layout, Inherited(layout));
                notes.Add("The list of data roots this settings folder inherited was rebuilt.");
            }
            var status = Read(layout, out var record);
            if (status == StorageReadStatus.Unreadable)
                return "the installation id could not be read; nothing was changed";
            if (status == StorageReadStatus.Read && SamePath(record!.SettingsFolder, here))
            {
                id = record.Id;
                return null;
            }
            if (status == StorageReadStatus.Read)
            {
                // Copied or moved: never kept.
                if (!exclusive)
                    return Busy;
                // Step 1: the inherited roots first, flushed, before anything else changes.
                WriteInherited(layout, Inherited(layout));
                // Then the old file is set aside for evidence.
                var aside = Path.Combine(layout.ConfigDirectory, StorageLayout.InstallIdPreviousPrefix + roots.UtcNow().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
                File.Move(layout.InstallIdPath, aside, overwrite: false);
                notes.Add("This settings folder was copied or moved from another place, so it was given a new installation id. " +
                    "Each data root it used before must be taken over in Settings, Storage before it is used again.");
            }
            // Absent (a first id, or the fresh id after a copy): create-only. A racing load that wrote first wins; its id is read back.
            var fresh = new StorageInstallId(StorageInstallId.CurrentFormat, StorageFiles.NewId(), here);
            StorageFiles.WriteCreateOnly(layout.InstallIdPath, fresh);
            if (Read(layout, out var back) != StorageReadStatus.Read || !SamePath(back!.SettingsFolder, here))
                return "the installation id could not be written; nothing else was changed";
            id = back.Id;
            if (back.Id == fresh.Id && status == StorageReadStatus.Absent)
                notes.Add("An installation id was recorded for this settings folder.");
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            id = null;
            return $"the installation id could not be written ({exception.GetType().Name}); nothing else was changed";
        }
    }

    /// <summary>The record, if it can be read and is valid; otherwise Unreadable.</summary>
    public static StorageReadStatus Read(StorageLayout layout, out StorageInstallId? value)
    {
        var status = StorageFiles.Read(layout.InstallIdPath, out value);
        if (status == StorageReadStatus.Read && (value!.Format != StorageInstallId.CurrentFormat || !StorageFiles.IsId(value.Id) ||
            string.IsNullOrEmpty(value.SettingsFolder) || !Path.IsPathFullyQualified(value.SettingsFolder)))
        {
            value = null;
            return StorageReadStatus.Unreadable;
        }
        return status;
    }

    /// <summary>The inherited roots, normalized; empty when there is no list. An unreadable list counts every known root as inherited.</summary>
    public static IReadOnlyList<string> InheritedRoots(StorageLayout layout)
    {
        switch (StorageFiles.Read(layout.InheritedRootsPath, out StorageInheritedRoots? list))
        {
            case StorageReadStatus.Absent:
                return [];
            case StorageReadStatus.Read when list!.Format == StorageInheritedRoots.CurrentFormat && list.Roots is not null &&
                list.Roots.All(root => StorageDestination.Normalize(root, out _) is not null):
                return list.Roots;
            default:
                // Fail closed: no root this installation knows is used without the take-over.
                return Inherited(layout);
        }
    }

    /// <summary>Removes one root from the inherited list once it has been taken over (one atomic rewrite).</summary>
    internal static void Forget(StorageLayout layout, string root)
    {
        if (StorageFiles.Read(layout.InheritedRootsPath, out StorageInheritedRoots? _) == StorageReadStatus.Absent)
            return;
        var remaining = InheritedRoots(layout).Where(listed => !StorageLayout.SameRoot(listed, root)).ToList();
        WriteInherited(layout, remaining);
    }

    /// <summary>A set-aside id is present but the inherited list is not: the list must be rebuilt first.</summary>
    private static bool NeedsRebuild(StorageLayout layout)
    {
        if (File.Exists(layout.InheritedRootsPath) || Directory.Exists(layout.InheritedRootsPath))
            return false;
        try
        {
            return Directory.EnumerateFileSystemEntries(layout.ConfigDirectory, StorageLayout.InstallIdPreviousPrefix + "*").Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Every explicit root the settings folder records: the location record's and the location list's. The older default is private and never inherited.</summary>
    private static List<string> Inherited(StorageLayout layout)
    {
        var roots = new List<string>();
        void Add(string? root)
        {
            if (root is not null && StorageDestination.Normalize(root, out _) is { } full && !roots.Any(listed => StorageLayout.SameRoot(listed, full)))
                roots.Add(full);
        }
        if (StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit) == StorageReadStatus.Read)
            Add(commit!.Root);
        foreach (var entry in StorageKnownLocations.Read(layout))
            Add(entry.Root);
        if (StorageFiles.Read(layout.RedirectPath, out StorageRedirectChoice? redirect) == StorageReadStatus.Read)
            Add(redirect!.Root);
        return roots;
    }

    private static void WriteInherited(StorageLayout layout, IReadOnlyList<string> roots) =>
        StorageFiles.Write(layout.InheritedRootsPath, new StorageInheritedRoots(StorageInheritedRoots.CurrentFormat, roots));

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);
}

/// <summary><c>storage-locations.json</c>. Every Ready load records its location here.</summary>
public static class StorageKnownLocations
{
    /// <summary>The list; empty when absent or unreadable (an unreadable list makes no root known).</summary>
    public static IReadOnlyList<StorageLocationEntry> Read(StorageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (StorageFiles.Read(layout.LocationsPath, out StorageLocationList? list) != StorageReadStatus.Read || list!.Format != StorageLocationList.CurrentFormat ||
            list.Locations is null || list.Locations.Any(entry => entry is null || !StorageFiles.IsId(entry.CatalogueId) ||
                entry.Root is not null && StorageDestination.Normalize(entry.Root, out _) is null))
            return [];
        return list.Locations;
    }

    /// <summary>Records that <paramref name="root"/> was used now with <paramref name="catalogueId"/>; false when the list could not be written.</summary>
    public static bool Touch(StorageLayout layout, string catalogueId, string? root, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var entries = Read(layout).Where(entry => !(entry.CatalogueId == catalogueId && StorageLayout.SameRoot(entry.Root, root))).ToList();
        entries.Add(new StorageLocationEntry(catalogueId, root, utcNow.Ticks));
        var kept = entries.OrderByDescending(entry => entry.LastUsedUtcTicks).Take(StorageLocationList.MaximumEntries).ToList();
        try
        {
            StorageFiles.Write(layout.LocationsPath, new StorageLocationList(StorageLocationList.CurrentFormat, kept));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// A root is known to this installation when the
    /// location record names it or the location list lists it, and the
    /// inherited list does not.
    /// </summary>
    public static bool Known(StorageLayout layout, string root)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (StorageIdentity.InheritedRoots(layout).Any(listed => StorageLayout.SameRoot(listed, root)))
            return false;
        if (StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? commit) == StorageReadStatus.Read && commit!.Root is not null &&
            StorageLayout.SameRoot(commit.Root, root))
            return true;
        return Read(layout).Any(entry => entry.Root is not null && StorageLayout.SameRoot(entry.Root, root));
    }
}

/// <summary>
/// Who may use a data root. <c>rsc-owner</c> in the
/// root names the one installation allowed to use it; <c>rsc-root.lock</c> is
/// the lock every installation that can see the root shares. Every step that
/// needs the exclusive hold runs before the load opens its shared hold:
/// <list type="number">
/// <item>try <c>rsc-root.lock</c> exclusive;</item>
/// <item>with the hold, re-read <c>rsc-owner</c>, make the change, append to the claims log;</item>
/// <item>release the exclusive hold;</item>
/// <item>open <c>rsc-root.lock</c> shared (retried every 250 ms for up to 30 s);</item>
/// <item>re-read <c>rsc-owner</c> and apply the table.</item>
/// </list>
/// The settings folder's older default (root null) is private to its
/// installation, counts as owned, and uses none of this.
/// </summary>
public static class StorageRootAccess
{
    public const string InUseByAnother = "this data root is in use by another installation or game";

    public const string StorageBusy = "storage busy: another installation is changing this data root (try again in a moment)";

    public const string OwnedByAnother = "this data root belongs to another RSC installation";

    public const string NotKnown =
        "this data root has things in it but is not known to this installation (a copied or moved settings folder, or a folder made by hand)";

    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Steps 1 to 5 for a load that uses <paramref name="root"/>: a legacy
    /// root this installation knows is claimed when the exclusive hold can be
    /// had; then the shared hold, and the table. On a refusal nothing is held.
    /// </summary>
    public static StorageRootUse UseAtLoad(StorageLayout layout, StorageRootContext roots, string installId, string root, List<string> notes)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(notes);
        string full;
        try
        {
            full = StorageLayout.Normalize(root);
            if (StorageFiles.LinkInPath(full) || !StorageFiles.IsPlainFolder(full))
                return new StorageRootUse(null, false, "the data root is missing or reached through a link; it was not opened", StorageRootOffer.ChooseRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new StorageRootUse(null, false, $"the data root could not be checked ({exception.GetType().Name})", StorageRootOffer.ChooseRoot);
        }
        var known = StorageKnownLocations.Known(layout, full);
        var wroteOurs = false;

        // Steps 1 to 3: a legacy root this installation knows, with no owner yet, is claimed when nothing else uses it.
        if (known && ReadOwner(full, out _) == StorageReadStatus.Absent)
        {
            using var exclusive = roots.Locks.TryRoot(full, exclusive: true);
            if (exclusive is not null && ReadOwner(full, out _) == StorageReadStatus.Absent && TryReplaceOwner(full, installId))
            {
                wroteOurs = true;
                AppendClaim(full, roots, installId, null, "claimed a legacy data root");
                notes.Add("The data root was claimed for this installation.");
            }
        }

        // Step 4: the shared hold, retried while another installation holds it exclusive for a moment.
        var shared = OpenShared(roots, full);
        if (shared is null)
            return new StorageRootUse(null, false, StorageBusy, StorageRootOffer.None);

        switch (ReadOwner(full, out var owner))
        {
            case StorageReadStatus.Read when owner == installId:
                return new StorageRootUse(shared, true, null, StorageRootOffer.None);
            case StorageReadStatus.Read:
                shared.Dispose();
                return new StorageRootUse(null, false, OwnedByAnother, StorageRootOffer.TakeOver);
            case StorageReadStatus.Absent when wroteOurs:
                // A change landed between releasing the exclusive hold and opening the shared one.
                shared.Dispose();
                return new StorageRootUse(null, false, "the data root changed while loading; nothing was changed (reload the plugin)", StorageRootOffer.None);
            case StorageReadStatus.Absent when known:
                notes.Add("The data root has no owner yet; it is used for saved looks and downloads, with no background storage work, " +
                    "until a load can claim it (when no other game uses it).");
                return new StorageRootUse(shared, false, null, StorageRootOffer.None);
            case StorageReadStatus.Absent:
                shared.Dispose();
                return new StorageRootUse(null, false, NotKnown, StorageRootOffer.TakeOver);
            default:
                shared.Dispose();
                return new StorageRootUse(null, false, "the data root's owner file could not be read; it was not opened", StorageRootOffer.ChooseRoot);
        }
    }

    /// <summary>
    /// Steps 1 to 3 to claim <paramref name="root"/> for this installation:
    /// for a redirect or a migration (design section 2.3), a new
    /// installation's default (2.2), or, with <paramref name="takeOver"/>
    /// (D-G, after the owner's confirmation), a hand-over. An absent root is
    /// created first. Null when this installation owns the root afterwards;
    /// otherwise why not, with nothing changed.
    /// </summary>
    public static string? Claim(StorageLayout layout, StorageRootContext roots, string installId, string root, bool takeOver, string action, List<string> notes)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(notes);
        string full;
        try
        {
            full = StorageLayout.Normalize(root);
            if (StorageFiles.LinkInPath(full))
                return "part of the data root's path is a link, a junction or a file";
            if (File.Exists(full))
                return "the data root is a file";
            if (!Directory.Exists(full))
                Directory.CreateDirectory(full);
            if (!StorageFiles.IsPlainFolder(full) || StorageFiles.LinkInPath(full))
                return "the data root is a link";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"the data root could not be prepared ({exception.GetType().Name})";
        }
        using var exclusive = roots.Locks.TryRoot(full, exclusive: true);
        if (exclusive is null)
            return InUseByAnother;
        string? previous = null;
        switch (ReadOwner(full, out var owner))
        {
            case StorageReadStatus.Read when owner == installId:
                if (takeOver)
                    StorageIdentity.Forget(layout, full);
                return null;
            case StorageReadStatus.Read when !takeOver:
                return OwnedByAnother;
            case StorageReadStatus.Read:
                previous = owner;
                break;
            case StorageReadStatus.Absent when !takeOver && !StorageKnownLocations.Known(layout, full) && !IsEmpty(full, installId):
                return NotKnown;
            case StorageReadStatus.Absent:
                break;
            default:
                if (!takeOver)
                    return "the data root's owner file could not be read";
                break;
        }
        if (!TryReplaceOwner(full, installId))
            return "the data root's owner file could not be replaced; nothing was changed";
        if (takeOver)
            StorageIdentity.Forget(layout, full);
        AppendClaim(full, roots, installId, previous, action);
        notes.Add(takeOver ? "The data root was taken over by this installation." : "The data root was claimed for this installation.");
        return null;
    }

    /// <summary>
    /// "empty", for a data root: absent, or holding
    /// no entries other than <c>rsc-root.lock</c>, <c>rsc-root-claims.json</c>,
    /// and an <c>rsc-owner</c> naming this installation.
    /// </summary>
    public static bool IsEmpty(string root, string installId)
    {
        try
        {
            if (!Directory.Exists(root))
                return !File.Exists(root);
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
            {
                if (entry is not FileInfo file || StorageFiles.IsLink(file))
                    return false;
                var allowed = file.Name switch
                {
                    FileStorageLocks.RootFile or StorageLayout.RootClaimsFile => true,
                    StorageLayout.RootOwnerFile => ReadOwner(root, out var owner) == StorageReadStatus.Read && owner == installId,
                    _ => false,
                };
                if (!allowed)
                    return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary><c>rsc-owner</c>: one install id (32 lowercase hexadecimal characters). A link, a folder or anything else is Unreadable.</summary>
    public static StorageReadStatus ReadOwner(string root, out string? installId)
    {
        installId = null;
        var file = Path.Combine(root, StorageLayout.RootOwnerFile);
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists)
                return Directory.Exists(file) ? StorageReadStatus.Unreadable : StorageReadStatus.Absent;
            if (StorageFiles.IsLink(info) || info.Length is 0 or > 64)
                return StorageReadStatus.Unreadable;
            var text = File.ReadAllText(file).Trim();
            if (!StorageFiles.IsId(text))
                return StorageReadStatus.Unreadable;
            installId = text;
            return StorageReadStatus.Read;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return StorageReadStatus.Unreadable;
        }
    }

    /// <summary>
    /// Replaces <c>rsc-owner</c> with the exclusive hold held: a temporary
    /// file beside it, flushed, then moved over it in one step. A failed move
    /// leaves the temporary file in place and the old owner as it was.
    /// </summary>
    internal static bool TryReplaceOwner(string root, string installId)
    {
        var file = Path.Combine(root, StorageLayout.RootOwnerFile);
        var temporary = Path.Combine(root, $"{StorageLayout.RootOwnerFile}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.ASCII.GetBytes(installId));
                stream.Flush(flushToDisk: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StorageFiles.TryDeleteFile(temporary);
            return false;
        }
        try
        {
            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Left in place, as the design says: a crash or a failed move leaves the old owner or the new one, never neither.
            return false;
        }
        return ReadOwner(root, out var back) == StorageReadStatus.Read && back == installId;
    }

    /// <summary>The claims log, for display; empty when absent or unreadable.</summary>
    public static IReadOnlyList<StorageRootClaim> Claims(string root)
    {
        if (StorageFiles.Read(Path.Combine(root, StorageLayout.RootClaimsFile), out StorageRootClaimLog? log) != StorageReadStatus.Read ||
            log!.Format != StorageRootClaimLog.CurrentFormat || log.Claims is null)
            return [];
        return log.Claims;
    }

    /// <summary>The production NTFS check: the path's volume reports NTFS.</summary>
    public static bool NtfsVolume(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return !string.IsNullOrEmpty(root) && string.Equals(new DriveInfo(root).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A best-effort append; it never decides anything, so a failure is ignored.</summary>
    private static void AppendClaim(string root, StorageRootContext roots, string installId, string? previous, string action)
    {
        try
        {
            var claims = Claims(root).ToList();
            claims.Add(new StorageRootClaim(roots.UtcNow().Ticks, installId, previous, action));
            StorageFiles.Write(Path.Combine(root, StorageLayout.RootClaimsFile),
                new StorageRootClaimLog(StorageRootClaimLog.CurrentFormat, claims.TakeLast(StorageRootClaimLog.MaximumClaims).ToList()));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Steps 4 and 5 only, for a
    /// root this installation owns: the shared hold (retried as a load does),
    /// then the owner read again. Null when it cannot be held or is not owned.
    /// </summary>
    public static StorageLockHold? OpenOwnedShared(StorageRootContext roots, string root, string installId)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var shared = OpenShared(roots, root);
        if (shared is null)
            return null;
        if (ReadOwner(root, out var owner) == StorageReadStatus.Read && owner == installId)
            return shared;
        shared.Dispose();
        return null;
    }

    private static StorageLockHold? OpenShared(StorageRootContext roots, string root)
    {
        var waited = TimeSpan.Zero;
        while (true)
        {
            var hold = roots.Locks.TryRoot(root, exclusive: false);
            if (hold is not null || waited >= roots.SharedRetry)
                return hold;
            roots.Wait(RetryInterval);
            waited += RetryInterval;
        }
    }
}

/// <summary>One attempt to build a new installation's default data root.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StorageFirstLoadState>))]
public enum StorageFirstLoadState
{
    /// <summary>Recorded before its staging folder is made; unfinished until placed and finished, or cleaned up.</summary>
    Building,

    /// <summary>Its staging folder was renamed into place.</summary>
    Placed,

    Finished,

    /// <summary>Its leftover staging folder was removed at the owner's request.</summary>
    CleanedUp,
}

/// <summary>One first-load attempt: its id and its staging folder's exact path.</summary>
public sealed record StorageFirstLoadAttempt(string AttemptId, string Staging, StorageFirstLoadState State);

/// <summary>
/// <c>storage-first-load-attempts.json</c>. <see cref="FailedRenames"/>
/// counts renames into place that failed; at <see cref="Allowance"/> the first
/// load stops, and "Try again" raises the allowance by three.
/// </summary>
public sealed record StorageFirstLoadRecord(
    string Format,
    string InstallId,
    string Root,
    int FailedRenames,
    int Allowance,
    IReadOnlyList<StorageFirstLoadAttempt> Attempts)
{
    public const string CurrentFormat = "rsc-storage-first-load-1";
    public const int AttemptsPerTry = 3;
}

/// <summary>
/// A new installation's first load. It
/// runs under the exclusive in-use lock, as the first location record is written.
/// <list type="number">
/// <item><c>install-id</c> is in place (<see cref="StorageIdentity"/>).</item>
/// <item>The default root, if it exists and is empty, is claimed in place; if
/// it is absent, it is built under a staging name unique to this attempt,
/// recorded first, holding exactly <c>rsc-owner</c>, an empty
/// <c>rsc-root.lock</c> and an empty <c>saved-looks</c>, then renamed into place.</item>
/// <item>The shared root hold, <c>saved-looks</c> and its <c>catalogue-id</c>.</item>
/// <item>The location record last, in the original format with the explicit root.</item>
/// </list>
/// An interrupted first load is resumed. Staging folders are never removed
/// automatically.
/// </summary>
public static class StorageFirstLoad
{
    public const string WaitingForPenumbra =
        "waiting for Penumbra: a new installation's data root is set up once Penumbra's mod folder can be read (reload the plugin when Penumbra is ready)";

    /// <summary>
    /// New only when the settings folder has none of
    /// the storage records or folders, in any state, readable or not.
    /// </summary>
    public static bool IsNew(StorageLayout layout, string sharedHoldFolder)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var present = new[]
        {
            layout.CommitPath, layout.PendingPath, layout.RedirectPath, layout.JournalPath, layout.HistoryPath, layout.HistoryCataloguesPath,
            layout.DefaultCatalogue, layout.DefaultCache, layout.SharedRoot(sharedHoldFolder),
            layout.CompressionPath, layout.CompressionFoldersPath,
            Path.Combine(layout.ConfigDirectory, StorageLayout.CompressionLocationsFile),
            Path.Combine(layout.ConfigDirectory, StorageLayout.CompressionStateFile),
        };
        return !present.Any(path => File.Exists(path) || Directory.Exists(path));
    }

    /// <summary>
    /// The first load at <see cref="StorageRootContext.DefaultRoot"/>, or at
    /// the root the owner chose for it (design section 2.4: "Choose a data
    /// root" when the default cannot be used). Null with
    /// <paramref name="commit"/> and <paramref name="use"/> set when the record
    /// was written and the root is held shared; otherwise why not, with
    /// <paramref name="issue"/> naming what Settings offers.
    /// </summary>
    public static string? Run(StorageStartupContext context, StorageRootContext roots, string installId, List<string> notes,
        out StorageCommitRecord? commit, out StorageRootUse? use, out StorageRootIssue? issue)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(roots);
        var target = Chosen(context.Layout) ?? roots.DefaultRoot;
        var chosen = !StorageLayout.SameRoot(target, roots.DefaultRoot);
        var refusal = RunAt(context, roots, target, installId, notes, out commit, out use, out issue);
        if (!chosen)
            return refusal;
        // The same checks and wording, about the chosen root.
        static string? Relabel(string? text) => text?.Replace("the default data root", "the chosen data root", StringComparison.Ordinal)
            .Replace("The default data root", "The chosen data root", StringComparison.Ordinal);
        if (issue is not null)
            issue = issue with { Reason = Relabel(issue.Reason)! };
        for (var index = 0; index < notes.Count; index++)
            notes[index] = Relabel(notes[index])!;
        return Relabel(refusal);
    }

    /// <summary>The root recorded for this installation's first load (the default, or the one the owner chose); null when none is recorded or it cannot be read.</summary>
    public static string? Chosen(StorageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Read(layout, out var record) == StorageReadStatus.Read ? record!.Root : null;
    }

    /// <summary>
    /// Design section 2.4: "Choose a data root" before the first load has
    /// finished (no location record yet): the next load sets up
    /// <paramref name="root"/> instead of the default, with every check of
    /// 2.1 and 2.2 run there (a root that holds something not this
    /// installation's is then offered for the take-over). Nothing is created
    /// now. Null when recorded, otherwise why not.
    /// </summary>
    public static string? ChooseRoot(StorageLayout layout, string installId, string root, IReadOnlyList<string> forbidden, Func<string?> modFolder,
        Func<string, bool> isLocalFixed)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (StorageFiles.Read(layout.CommitPath, out StorageCommitRecord? _) != StorageReadStatus.Absent)
            return "This installation's data root is already set up; use the locations below instead.";
        if (StorageDestination.Normalize(root, out var normalizeRefusal) is not { } full)
            return normalizeRefusal;
        if (!isLocalFixed(full))
            return "That folder is not on a local fixed drive.";
        if (StorageFiles.LinkInPath(full))
            return "Part of that path is a link, a junction or a file.";
        if (StorageDestination.WithModFolder(forbidden, modFolder, out var modRefusal) is not { } guarded)
            return modRefusal;
        foreach (var other in guarded.Append(layout.ConfigDirectory))
        {
            try
            {
                if (StorageDestination.Overlaps(full, StorageLayout.Normalize(other)))
                    return "That folder overlaps the plugin's settings, the game, Dalamud or Penumbra's mod folder.";
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }
        switch (Read(layout, out var record))
        {
            case StorageReadStatus.Unreadable:
                return "The new installation's setup record could not be read; nothing was recorded.";
            case StorageReadStatus.Absent:
                record = new StorageFirstLoadRecord(StorageFirstLoadRecord.CurrentFormat, installId, full, 0, StorageFirstLoadRecord.AttemptsPerTry, []);
                break;
            default:
                // Earlier attempts stay listed (their folders are never removed automatically); the count starts again for the new root.
                record = record! with { InstallId = installId, Root = full, FailedRenames = 0, Allowance = StorageFirstLoadRecord.AttemptsPerTry };
                break;
        }
        try
        {
            StorageFiles.Write(layout.FirstLoadPath, record);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"The choice could not be saved ({exception.GetType().Name}).";
        }
    }

    private static string? RunAt(StorageStartupContext context, StorageRootContext roots, string target, string installId, List<string> notes,
        out StorageCommitRecord? commit, out StorageRootUse? use, out StorageRootIssue? issue)
    {
        commit = null;
        use = null;
        issue = null;
        var layout = context.Layout;
        if (StorageDestination.Normalize(target, out var normalizeRefusal) is not { } root)
            return "the default data root is not a valid folder path (" + normalizeRefusal?.TrimEnd('.') + ")";
        var refusal = DefaultRootRefusal(context, roots, root);
        if (refusal is not null)
        {
            issue = new StorageRootIssue(root, StorageRootOffer.ChooseRoot, refusal);
            return refusal;
        }
        try
        {
            if (File.Exists(root))
            {
                issue = new StorageRootIssue(root, StorageRootOffer.ChooseRoot, "the default data root is a file");
                return issue.Reason;
            }
            if (!Directory.Exists(root))
            {
                refusal = Build(layout, roots, installId, root, notes, out var tryAgain);
                if (refusal is not null && !Directory.Exists(root))
                {
                    issue = new StorageRootIssue(root, tryAgain ? StorageRootOffer.TryAgain : StorageRootOffer.ChooseRoot, refusal);
                    return refusal;
                }
                // Another installation's root may have appeared meanwhile: it is checked as an existing root below.
            }
            if (!StorageFiles.IsPlainFolder(root) || StorageFiles.LinkInPath(root))
            {
                issue = new StorageRootIssue(root, StorageRootOffer.ChooseRoot, "the default data root is a link");
                return issue.Reason;
            }
            switch (StorageRootAccess.ReadOwner(root, out var owner))
            {
                case StorageReadStatus.Read when owner == installId:
                    // Ours: built just now, or an interrupted first load resumed.
                    break;
                case StorageReadStatus.Read:
                    issue = new StorageRootIssue(root, StorageRootOffer.TakeOver, StorageRootAccess.OwnedByAnother);
                    return "the default data root belongs to another RSC installation";
                case StorageReadStatus.Absent when StorageRootAccess.IsEmpty(root, installId):
                    // An empty root is claimed in place, never rebuilt.
                    var claimed = StorageRootAccess.Claim(layout, roots, installId, root, takeOver: false, "claimed the empty default data root", notes);
                    if (claimed is not null)
                    {
                        issue = new StorageRootIssue(root, StorageRootOffer.ChooseRoot, claimed);
                        return claimed;
                    }
                    break;
                case StorageReadStatus.Absent:
                    issue = new StorageRootIssue(root, StorageRootOffer.TakeOver, "the default data root already holds something and is not this installation's");
                    return issue.Reason;
                default:
                    issue = new StorageRootIssue(root, StorageRootOffer.ChooseRoot, "the default data root's owner file could not be read");
                    return issue.Reason;
            }

            // Step 3: the shared hold, then saved-looks and its catalogue id.
            use = StorageRootAccess.UseAtLoad(layout, roots, installId, root, notes);
            if (use.Refusal is not null)
            {
                issue = new StorageRootIssue(root, use.Offer, use.Refusal);
                var why = use.Refusal;
                use = null;
                return why;
            }
            var catalogue = layout.Catalogue(root);
            if (File.Exists(catalogue) || Directory.Exists(catalogue) && !StorageFiles.IsPlainFolder(catalogue))
                return Release(ref use, "the default data root's saved-looks folder is a file or a link");
            Directory.CreateDirectory(catalogue);
            string id;
            switch (StorageFiles.ReadCatalogueId(catalogue, out var found))
            {
                case StorageReadStatus.Read:
                    id = found!;
                    break;
                case StorageReadStatus.Absent:
                    id = StorageFiles.NewId();
                    StorageFiles.WriteText(Path.Combine(catalogue, StorageLayout.CatalogueIdFile), id);
                    break;
                default:
                    return Release(ref use, "the saved looks' catalogue id at the default data root could not be read");
            }

            // Step 4: the record last, in the original format, with the explicit root.
            commit = new StorageCommitRecord(StorageCommitRecord.CurrentFormat, 1, root, id);
            StorageFiles.Write(layout.CommitPath, commit);
            MarkFinished(layout);
            notes.Add("A new installation: saved looks and downloads are kept in the default data root.");
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            commit = null;
            return Release(ref use, $"the default data root could not be set up ({exception.GetType().Name})");
        }
    }

    /// <summary>The first-load record, if it can be read and is valid.</summary>
    public static StorageReadStatus Read(StorageLayout layout, out StorageFirstLoadRecord? record)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var status = StorageFiles.Read(layout.FirstLoadPath, out record);
        if (status == StorageReadStatus.Read && (record!.Format != StorageFirstLoadRecord.CurrentFormat || !StorageFiles.IsId(record.InstallId) ||
            record.Attempts is null || record.FailedRenames < 0 || record.Allowance < StorageFirstLoadRecord.AttemptsPerTry ||
            StorageDestination.Normalize(record.Root, out _) is null ||
            record.Attempts.Any(attempt => attempt is null || !StorageFiles.IsId(attempt.AttemptId) || !Path.IsPathFullyQualified(attempt.Staging) ||
                !Enum.IsDefined(attempt.State))))
        {
            record = null;
            return StorageReadStatus.Unreadable;
        }
        return status;
    }

    /// <summary>"Try again": three more rename attempts. Null when recorded, otherwise why not.</summary>
    public static string? TryAgain(StorageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (Read(layout, out var record) != StorageReadStatus.Read)
            return "There is no first-load attempt to try again.";
        try
        {
            StorageFiles.Write(layout.FirstLoadPath, record! with { Allowance = record.FailedRenames + StorageFirstLoadRecord.AttemptsPerTry });
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"It could not be recorded ({exception.GetType().Name}).";
        }
    }

    /// <summary>This installation's unfinished staging folders that still exist (for Settings, Storage, which lists them).</summary>
    public static IReadOnlyList<StorageFirstLoadAttempt> Unfinished(StorageLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (Read(layout, out var record) != StorageReadStatus.Read)
            return [];
        return record!.Attempts.Where(attempt => attempt.State == StorageFirstLoadState.Building && Directory.Exists(attempt.Staging)).ToList();
    }

    /// <summary>
    /// Null when "Remove unfinished setup folder"
    /// may be offered for <paramref name="staging"/>; otherwise why it is only
    /// listed. Every check runs again at the moment of removal.
    /// </summary>
    public static string? RemovalRefusal(StorageLayout layout, string installId, string staging)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (Read(layout, out var record) != StorageReadStatus.Read || record!.InstallId != installId)
            return "RSC has no record of this folder as one of this installation's setup attempts";
        var attempt = record.Attempts.FirstOrDefault(listed => listed.State == StorageFirstLoadState.Building &&
            string.Equals(StorageLayout.Normalize(listed.Staging), StorageLayout.Normalize(staging), StringComparison.OrdinalIgnoreCase));
        if (attempt is null)
            return "RSC has no record of this folder as one of this installation's unfinished setup attempts";
        // The name the attempt was made with, for whichever root it was made for (a later "Choose a data root" keeps earlier attempts listed).
        var name = Path.GetFileName(StorageLayout.Normalize(attempt.Staging));
        if (!name.StartsWith('.') || !name.EndsWith($"-new-{installId}-{attempt.AttemptId}", StringComparison.Ordinal) || name.Length <= $".-new-{installId}-{attempt.AttemptId}".Length)
            return "the folder's name does not carry this installation's id and its attempt's id";
        return Contents(attempt.Staging, installId, requireAll: false);
    }

    /// <summary>"Remove unfinished setup folder", after the owner's confirmation: every check again, then only the recorded items. Null when removed.</summary>
    public static string? Remove(StorageLayout layout, string installId, string staging)
    {
        var refusal = RemovalRefusal(layout, installId, staging);
        if (refusal is not null)
            return refusal;
        try
        {
            var full = StorageLayout.Normalize(staging);
            StorageFiles.TryDeleteFile(Path.Combine(full, StorageLayout.RootOwnerFile));
            StorageFiles.TryDeleteFile(Path.Combine(full, FileStorageLocks.RootFile));
            StorageFiles.TryRemoveEmptyFolder(Path.Combine(full, StorageLayout.CatalogueFolder));
            Directory.Delete(full, recursive: false);
            if (Read(layout, out var record) == StorageReadStatus.Read)
            {
                StorageFiles.Write(layout.FirstLoadPath, record! with
                {
                    Attempts = record.Attempts.Select(attempt => string.Equals(StorageLayout.Normalize(attempt.Staging), full, StringComparison.OrdinalIgnoreCase)
                        ? attempt with { State = StorageFirstLoadState.CleanedUp }
                        : attempt).ToList(),
                });
            }
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return $"the folder could not be removed ({exception.GetType().Name}); it was left in place";
        }
    }

    /// <summary>The checks any data root must pass, for the default (design section 2.4): local fixed NTFS, no link, not overlapping the protected folders.</summary>
    private static string? DefaultRootRefusal(StorageStartupContext context, StorageRootContext roots, string root)
    {
        if (!context.IsLocalFixed(root))
            return "the default data root is not on a local fixed drive";
        if (!roots.IsNtfs(root))
            return "the default data root is not on an NTFS drive";
        if (StorageFiles.LinkInPath(root))
            return "part of the default data root's path is a link, a junction or a file";
        if (StorageDestination.WithModFolder(context.Forbidden, context.ModFolder, out var modRefusal) is not { } guarded)
            return modRefusal!.TrimEnd('.');
        foreach (var other in guarded.Append(context.Layout.ConfigDirectory))
        {
            try
            {
                if (StorageDestination.Overlaps(root, StorageLayout.Normalize(other)))
                    return "the default data root overlaps the plugin's settings, the game, Dalamud or Penumbra's mod folder";
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }
        return null;
    }

    /// <summary>
    /// Builds the default root under a staging name unique to this attempt,
    /// recorded first, then renames it into place. A complete staging folder
    /// from the last attempt is reused. Null when renamed into place.
    /// </summary>
    private static string? Build(StorageLayout layout, StorageRootContext roots, string installId, string root, List<string> notes, out bool tryAgain)
    {
        tryAgain = false;
        var status = Read(layout, out var record);
        if (status == StorageReadStatus.Unreadable)
            return "the new installation's setup record could not be read; nothing was created";
        record ??= new StorageFirstLoadRecord(StorageFirstLoadRecord.CurrentFormat, installId, root, 0, StorageFirstLoadRecord.AttemptsPerTry, []);
        if (record.InstallId != installId || !StorageLayout.SameRoot(record.Root, root))
            record = record with { InstallId = installId, Root = root };
        if (record.FailedRenames >= record.Allowance)
        {
            tryAgain = true;
            return $"the new data root could not be put in place after {record.FailedRenames} tries (something, such as antivirus or the indexer, " +
                "held its folder); use Try again in Settings, Storage";
        }
        var last = record.Attempts.LastOrDefault();
        var parentFolder = Path.GetDirectoryName(root);
        StorageFirstLoadAttempt attempt;
        // A staging folder is resumed only for the root it was made for (another root's, after a new choice, stays listed).
        if (last is { State: StorageFirstLoadState.Building } && parentFolder is not null &&
            string.Equals(StorageLayout.Normalize(last.Staging), Path.Combine(parentFolder, StagingName(root, installId, last.AttemptId)), StringComparison.OrdinalIgnoreCase) &&
            Contents(last.Staging, installId, requireAll: true) is null)
        {
            // Resumed: the last staging folder holds exactly its full contents, so its rename is retried.
            attempt = last;
        }
        else
        {
            var attemptId = StorageFiles.NewId();
            var parent = Path.GetDirectoryName(root) ?? throw new IOException("The default data root has no parent.");
            attempt = new StorageFirstLoadAttempt(attemptId, Path.Combine(parent, StagingName(root, installId, attemptId)), StorageFirstLoadState.Building);
            // Recorded before the folder is made, so a leftover is always one of this installation's recorded attempts.
            record = record with { Attempts = [.. record.Attempts, attempt] };
            StorageFiles.Write(layout.FirstLoadPath, record);
            if (StorageFiles.LinkInPath(parent))
                return "part of the default data root's path is a link, a junction or a file";
            Directory.CreateDirectory(attempt.Staging);
            if (!StorageRootAccess.TryReplaceOwner(attempt.Staging, installId))
                return "the new data root's owner file could not be written; nothing else was created";
            // Every handle inside the staging folder is closed before the rename.
            using (new FileStream(Path.Combine(attempt.Staging, FileStorageLocks.RootFile), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }
            Directory.CreateDirectory(Path.Combine(attempt.Staging, StorageLayout.CatalogueFolder));
        }
        try
        {
            Directory.Move(attempt.Staging, root);
        }
        catch (IOException exception)
        {
            record = record with { FailedRenames = record.FailedRenames + 1 };
            StorageFiles.Write(layout.FirstLoadPath, record);
            tryAgain = record.FailedRenames >= record.Allowance;
            return $"the new data root could not be put in place ({exception.GetType().Name}); the next load tries again";
        }
        StorageFiles.Write(layout.FirstLoadPath, record with
        {
            Attempts = record.Attempts.Select(listed => listed.AttemptId == attempt.AttemptId ? listed with { State = StorageFirstLoadState.Placed } : listed).ToList(),
        });
        notes.Add("The default data root was created for this installation.");
        return null;
    }

    private static void MarkFinished(StorageLayout layout)
    {
        if (Read(layout, out var record) != StorageReadStatus.Read)
            return;
        StorageFiles.Write(layout.FirstLoadPath, record! with
        {
            Attempts = record.Attempts.Select(attempt => attempt.State == StorageFirstLoadState.Placed ? attempt with { State = StorageFirstLoadState.Finished } : attempt).ToList(),
        });
    }

    /// <summary>The staging name: <c>.&lt;root name&gt;-new-&lt;install id&gt;-&lt;attempt id&gt;</c>, beside the root.</summary>
    internal static string StagingName(string root, string installId, string attemptId) =>
        $".{Path.GetFileName(StorageLayout.Normalize(root))}-new-{installId}-{attemptId}";

    /// <summary>
    /// Null when the staging folder holds only its recorded items (all of
    /// them, with <paramref name="requireAll"/>): an <c>rsc-owner</c> naming
    /// this installation, an empty <c>rsc-root.lock</c>, an empty
    /// <c>saved-looks</c>; no link on its path or inside it.
    /// </summary>
    private static string? Contents(string staging, string installId, bool requireAll)
    {
        try
        {
            var full = StorageLayout.Normalize(staging);
            if (StorageFiles.LinkInPath(full) || !StorageFiles.IsPlainFolder(full))
                return "the folder is missing or reached through a link";
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in new DirectoryInfo(full).EnumerateFileSystemInfos())
            {
                if (StorageFiles.IsLink(entry))
                    return "the folder holds a link";
                var recorded = entry.Name switch
                {
                    StorageLayout.RootOwnerFile => entry is FileInfo && StorageRootAccess.ReadOwner(full, out var owner) == StorageReadStatus.Read && owner == installId,
                    FileStorageLocks.RootFile => entry is FileInfo { Length: 0 },
                    StorageLayout.CatalogueFolder => entry is DirectoryInfo folder && !folder.EnumerateFileSystemInfos().Any(),
                    _ => false,
                };
                if (!recorded)
                    return "the folder holds something RSC did not record for it";
                seen.Add(entry.Name);
            }
            return requireAll && seen.Count != 3 ? "the folder is not complete" : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return $"the folder could not be checked ({exception.GetType().Name})";
        }
    }

    private static string Release(ref StorageRootUse? use, string why)
    {
        use?.Hold?.Dispose();
        use = null;
        return why;
    }
}
