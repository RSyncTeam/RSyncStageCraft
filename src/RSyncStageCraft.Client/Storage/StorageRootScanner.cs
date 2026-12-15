using System.Diagnostics;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Storage;

public enum StorageScanRetention
{
    None,
    /// <summary>Written by this game process.</summary>
    ThisProcess,
    /// <summary>Written by another game process that may still be running.</summary>
    OtherProcessRunning,
    /// <summary>Written by another game process that is positively gone: "Clear the stale retention record" can be offered.</summary>
    Stale,
    Unreadable,
}

/// <summary>
/// The result of scanning a data root. An
/// incomplete scan's figures are lower bounds ("at least"): nothing is stated
/// as usable or under the limit from it, and its figures are never used for
/// anything but display. The cache admits downloads only from its own index.
/// </summary>
public sealed record StorageScanResult
{
    /// <summary>The folder was read in full; false states why in <see cref="IncompleteReason"/>.</summary>
    public required bool Complete { get; init; }
    public string? IncompleteReason { get; init; }

    public string? CatalogueId { get; init; }
    /// <summary>True when the catalogue id file exists but cannot be read.</summary>
    public bool CatalogueIdUnreadable { get; init; }
    public int SavedLooks { get; init; }
    public int UsableLooks { get; init; }
    /// <summary>Looks with a missing or wrong-sized file.</summary>
    public int LooksWithMissingFiles { get; init; }
    /// <summary>Entry files that could not be read as a saved look.</summary>
    public int UnreadableLooks { get; init; }

    public int CacheEntries { get; init; }
    public long CacheBytes { get; init; }
    public long CacheLimitBytes { get; init; }
    public int LeftoverTemporaryFiles { get; init; }
    public long LeftoverTemporaryBytes { get; init; }
    /// <summary>Files in the download cache that are not cache entries.</summary>
    public int ForeignFiles { get; init; }
    public long ForeignBytes { get; init; }
    /// <summary>Entries (files or folders) in the download cache or saved looks that are links or reparse points.</summary>
    public int LinkEntries { get; init; }

    public StorageScanRetention Retention { get; init; }
    /// <summary>The process id the retention record names (0 when none or unreadable).</summary>
    public int RetentionProcessId { get; init; }

    public bool WillCreateSavedLooks { get; init; }
    public bool WillCreateDownloadCache { get; init; }
    public bool WillClaim { get; init; }

    /// <summary>Owner content was found (or the scan stopped early before any was ruled out).</summary>
    public bool HoldsOwnerContent { get; init; }
    /// <summary>A mode already recorded for this root, which a switch keeps.</summary>
    public StorageRootMode? RecordedMode { get; init; }
    /// <summary>The mode a switch would use: the recorded one, else hands-off when the root holds owner content.</summary>
    public StorageRootMode WillBeMode => RecordedMode ?? (HoldsOwnerContent ? StorageRootMode.HandsOff : StorageRootMode.Managed);

    /// <summary>When the scan finished, for "a scan older than 2 minutes runs again".</summary>
    public DateTime FinishedUtc { get; init; }

    /// <summary>The cache would be over its limit (only stated from a complete scan).</summary>
    public bool OverLimit => Complete && CacheBytes + LeftoverTemporaryBytes > CacheLimitBytes;

    /// <summary>The result in plain words, as Settings shows it.</summary>
    public string Describe()
    {
        var atLeast = Complete ? "" : "at least ";
        var lines = new List<string>();
        if (!Complete)
            lines.Add($"Scan incomplete ({IncompleteReason}). Every figure below is a lower bound.");
        if (CatalogueId is null && SavedLooks == 0)
            lines.Add(WillCreateSavedLooks ? "No saved looks here yet." : "No saved looks were found.");
        else if (Complete)
            lines.Add($"{SavedLooks} saved look(s) ({UsableLooks} usable, {LooksWithMissingFiles} with missing files{(UnreadableLooks > 0 ? $", {UnreadableLooks} unreadable" : "")}).");
        else
            lines.Add($"{atLeast}{SavedLooks} saved look(s) found before the scan stopped.");
        var cache = $"Downloads: {atLeast}{Size(CacheBytes)} in {CacheEntries:N0} file(s)";
        if (Complete)
            cache += OverLimit ? $", over the {Size(CacheLimitBytes)} limit" : $", within the {Size(CacheLimitBytes)} limit";
        if (LeftoverTemporaryFiles > 0)
            cache += $", with {atLeast}{LeftoverTemporaryFiles} leftover temporary file(s)";
        lines.Add(cache + ".");
        if (ForeignFiles > 0 || LinkEntries > 0)
            lines.Add($"{atLeast}{ForeignFiles} other file(s) and {LinkEntries} link(s) were found; RSC never uses them.");
        switch (Retention)
        {
            case StorageScanRetention.OtherProcessRunning:
                lines.Add($"A retention record from game process {RetentionProcessId} is here, and that process may still be running: spawn and capture would be refused here.");
                break;
            case StorageScanRetention.Stale:
                lines.Add($"A retention record from game process {RetentionProcessId}, which has ended, is here. It is kept until you clear it.");
                break;
            case StorageScanRetention.ThisProcess:
                lines.Add("A retention record from this game process is here: spawn and capture would be refused until the game restarts.");
                break;
            case StorageScanRetention.Unreadable:
                lines.Add("A retention record here could not be read: spawn and capture would be refused here.");
                break;
        }
        lines.Add(WillBeMode == StorageRootMode.HandsOff
            ? "RSC will not delete anything here: new downloads will stop when it is full, until you choose otherwise."
            : "RSC will manage downloads here as usual (trimming them to the limit).");
        var creates = new List<string>();
        if (WillCreateSavedLooks)
            creates.Add("a saved-looks folder");
        if (WillCreateDownloadCache)
            creates.Add("a download-cache folder");
        if (WillClaim)
            creates.Add("its owner file");
        lines.Add(creates.Count == 0
            ? "Nothing will be moved, copied or deleted."
            : $"Using it creates {string.Join(", ", creates)}. Nothing will be moved, copied or deleted.");
        return string.Join(" ", lines);
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):0.0} GiB",
        >= 1024L * 1024 => $"{bytes / (1024.0 * 1024):0.0} MiB",
        _ => $"{bytes / 1024.0:0.0} KiB",
    };
}

/// <summary>
/// Inspect a data root without modifying it. The scanner creates, writes
/// and deletes nothing and never acquires a lock. Every
/// file is opened read-only with read, write and delete sharing, so it never
/// stops another program from writing, renaming or deleting a file. Links are
/// counted, never followed. It stops at <see cref="MaximumFiles"/> files, at its
/// time bound, when cancelled or on an error, and then says so.
/// </summary>
public sealed class StorageRootScanner
{
    public static readonly TimeSpan DefaultBound = TimeSpan.FromSeconds(60);

    /// <summary>The storage limit on the files one scan reads.</summary>
    public const int MaximumFiles = 500_000;

    private readonly StorageLayout layout;
    private readonly HumanCatalogueProcess process;
    private readonly IProcessPresence presence;

    public StorageRootScanner(StorageLayout layout, HumanCatalogueProcess process, IProcessPresence presence)
    {
        this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
        this.process = process;
        this.presence = presence ?? throw new ArgumentNullException(nameof(presence));
    }

    /// <summary>Test seam: called before each file is read.</summary>
    internal Action<string>? BeforeFile { get; set; }

    /// <summary>
    /// Scans <paramref name="root"/> (already validated and normalized), with
    /// the cache limit the session would use. Never throws for the folder's
    /// state: a failure gives an incomplete result.
    /// </summary>
    public StorageScanResult Scan(string root, long cacheLimitBytes, bool claimed, TimeSpan bound, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var run = new Run(this, bound, cancellationToken);
        var catalogue = Path.Combine(root, StorageLayout.CatalogueFolder);
        var cache = Path.Combine(root, StorageLayout.CacheFolder);
        try
        {
            run.ScanRootLevel(root);
            run.ScanCatalogue(catalogue);
            run.ScanCache(Path.Combine(cache, AppearanceBlobCache.FormatFolder), cache);
        }
        catch (OperationCanceledException)
        {
            run.Stop(cancellationToken.IsCancellationRequested ? "cancelled" : "the time limit was reached");
        }
        catch (ScanLimitException)
        {
            run.Stop($"it stopped after {MaximumFiles:N0} files");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            run.Stop("a folder could not be read");
        }
        var complete = run.Reason is null;
        return new StorageScanResult
        {
            Complete = complete,
            IncompleteReason = run.Reason,
            CatalogueId = run.CatalogueId,
            CatalogueIdUnreadable = run.CatalogueIdUnreadable,
            SavedLooks = run.Looks,
            UsableLooks = run.Usable,
            LooksWithMissingFiles = run.Missing,
            UnreadableLooks = run.UnreadableLooks,
            CacheEntries = run.CacheEntries,
            CacheBytes = run.CacheBytes,
            CacheLimitBytes = cacheLimitBytes,
            LeftoverTemporaryFiles = run.Leftovers,
            LeftoverTemporaryBytes = run.LeftoverBytes,
            ForeignFiles = run.ForeignFiles,
            ForeignBytes = run.ForeignBytes,
            LinkEntries = run.Links,
            Retention = run.Retention,
            RetentionProcessId = run.RetentionProcessId,
            WillCreateSavedLooks = !Directory.Exists(catalogue),
            WillCreateDownloadCache = !Directory.Exists(cache),
            WillClaim = !claimed,
            // An incomplete scan that ruled nothing out counts as holding owner content.
            HoldsOwnerContent = run.OwnerContent || !complete,
            RecordedMode = StorageRootModes.Recorded(layout, root),
            FinishedUtc = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// True when <paramref name="root"/> holds anything other than RSC's own
    /// empty layout, or cannot be read in full.
    /// </summary>
    public bool HoldsOwnerContent(string root, CancellationToken cancellationToken) =>
        Scan(root, AppearanceBlobCache.DefaultLimitBytes, claimed: true, DefaultBound, cancellationToken).HoldsOwnerContent;

    private sealed class ScanLimitException : Exception
    {
    }

    private sealed class Run(StorageRootScanner scanner, TimeSpan bound, CancellationToken cancellationToken)
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private int files;

        public string? Reason { get; private set; }
        public bool OwnerContent { get; private set; }
        public string? CatalogueId { get; private set; }
        public bool CatalogueIdUnreadable { get; private set; }
        public int Looks { get; private set; }
        public int Usable { get; private set; }
        public int Missing { get; private set; }
        public int UnreadableLooks { get; private set; }
        public int CacheEntries { get; private set; }
        public long CacheBytes { get; private set; }
        public int Leftovers { get; private set; }
        public long LeftoverBytes { get; private set; }
        public int ForeignFiles { get; private set; }
        public long ForeignBytes { get; private set; }
        public int Links { get; private set; }
        public StorageScanRetention Retention { get; private set; }
        public int RetentionProcessId { get; private set; }

        public void Stop(string reason) => Reason ??= reason;

        private void Tick(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (clock.Elapsed > bound)
                throw new OperationCanceledException();
            if (++files > MaximumFiles)
                throw new ScanLimitException();
            scanner.BeforeFile?.Invoke(path);
        }

        /// <summary>The root's own entries: RSC's ownership files, its two folders, and anything else (owner content).</summary>
        public void ScanRootLevel(string root)
        {
            var info = new DirectoryInfo(root);
            if (!info.Exists)
                return;
            foreach (var entry in info.EnumerateFileSystemInfos())
            {
                Tick(entry.FullName);
                var name = entry.Name;
                if (name.Equals(StorageLayout.CatalogueFolder, StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(StorageLayout.CacheFolder, StringComparison.OrdinalIgnoreCase))
                {
                    if (StorageFiles.IsLink(entry) || entry is not DirectoryInfo)
                    {
                        Links += StorageFiles.IsLink(entry) ? 1 : 0;
                        OwnerContent = true;
                    }
                    continue;
                }
                if (entry is FileInfo && (name.Equals(StorageLayout.RootOwnerFile, StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(StorageLayout.RootClaimsFile, StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(FileStorageLocks.RootFile, StringComparison.OrdinalIgnoreCase)))
                    continue;
                OwnerContent = true;
                if (StorageFiles.IsLink(entry))
                    Links++;
            }
        }

        /// <summary>saved-looks: its id, each look and whether every file it names is present at its recorded size.</summary>
        public void ScanCatalogue(string catalogue)
        {
            var folder = new DirectoryInfo(catalogue);
            if (!folder.Exists || StorageFiles.IsLink(folder))
                return;
            var blobs = Path.Combine(catalogue, "blobs");
            var entries = Path.Combine(catalogue, "entries");
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                Tick(entry.FullName);
                if (StorageFiles.IsLink(entry))
                {
                    Links++;
                    OwnerContent = true;
                    continue;
                }
                if (entry is FileInfo file && file.Name.Equals(StorageLayout.CatalogueIdFile, StringComparison.OrdinalIgnoreCase))
                {
                    var bytes = ReadShared(file.FullName, 64);
                    var text = bytes is null ? null : System.Text.Encoding.ASCII.GetString(bytes).Trim();
                    if (StorageFiles.IsId(text))
                        CatalogueId = text;
                    else
                        CatalogueIdUnreadable = true;
                    continue;
                }
                if (entry is FileInfo journal && journal.Name.Equals(HumanCatalogueJournal.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    OwnerContent = true;
                    ReadRetention(journal.FullName);
                    continue;
                }
                if (entry is DirectoryInfo && (entry.Name.Equals("blobs", StringComparison.OrdinalIgnoreCase) || entry.Name.Equals("entries", StringComparison.OrdinalIgnoreCase)))
                    continue;
                OwnerContent = true;
            }
            var stored = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(blobs) && !StorageFiles.IsLink(new DirectoryInfo(blobs)))
            {
                foreach (var entry in new DirectoryInfo(blobs).EnumerateFileSystemInfos())
                {
                    Tick(entry.FullName);
                    OwnerContent = true;
                    if (StorageFiles.IsLink(entry))
                    {
                        Links++;
                        continue;
                    }
                    if (entry is FileInfo file && file.Name.EndsWith(HumanCatalogueStore.BlobExtension, StringComparison.OrdinalIgnoreCase))
                        stored[Path.GetFileNameWithoutExtension(file.Name).ToLowerInvariant()] = file.Length;
                }
            }
            if (!Directory.Exists(entries) || StorageFiles.IsLink(new DirectoryInfo(entries)))
                return;
            foreach (var entry in new DirectoryInfo(entries).EnumerateFileSystemInfos())
            {
                Tick(entry.FullName);
                OwnerContent = true;
                if (StorageFiles.IsLink(entry))
                {
                    Links++;
                    continue;
                }
                if (entry is not FileInfo file || !file.Name.EndsWith(HumanCatalogueStore.EntryExtension, StringComparison.OrdinalIgnoreCase))
                    continue;
                var bytes = ReadShared(file.FullName, HumanCatalogueEntryCodec.MaximumEntryBytes);
                var look = bytes is null ? null : HumanCatalogueEntryCodec.TryParse(bytes, out _);
                if (look is null || look.Format == HumanCatalogueEntry.SharedFormat ||
                    !string.Equals(Path.GetFileNameWithoutExtension(file.Name), look.EntryId.ToString("N"), StringComparison.Ordinal))
                {
                    UnreadableLooks++;
                    continue;
                }
                Looks++;
                if (look.Blobs.All(blob => stored.TryGetValue(blob.Hash, out var size) && size == blob.Size))
                    Usable++;
                else
                    Missing++;
            }
        }

        /// <summary>download-cache/v1: entries named by their hash, RSC's temporary files, other files, and links.</summary>
        public void ScanCache(string format, string cache)
        {
            var top = new DirectoryInfo(cache);
            if (!top.Exists || StorageFiles.IsLink(top))
                return;
            foreach (var entry in top.EnumerateFileSystemInfos())
            {
                Tick(entry.FullName);
                if (entry.Name.Equals(AppearanceBlobCache.FormatFolder, StringComparison.OrdinalIgnoreCase) && entry is DirectoryInfo && !StorageFiles.IsLink(entry))
                    continue;
                OwnerContent = true;
                Count(entry, foreign: true);
            }
            // A linked v1 folder was counted above as a link; it is never walked through.
            var formatFolder = new DirectoryInfo(format);
            if (!formatFolder.Exists || StorageFiles.IsLink(formatFolder))
                return;
            var blobs = Path.Combine(format, AppearanceBlobCache.BlobsFolder);
            var temporary = Path.Combine(format, AppearanceBlobCache.TemporaryFolder);
            foreach (var entry in new DirectoryInfo(format).EnumerateFileSystemInfos())
            {
                Tick(entry.FullName);
                if (entry is DirectoryInfo && !StorageFiles.IsLink(entry) &&
                    (entry.Name.Equals(AppearanceBlobCache.BlobsFolder, StringComparison.OrdinalIgnoreCase) ||
                     entry.Name.Equals(AppearanceBlobCache.TemporaryFolder, StringComparison.OrdinalIgnoreCase)))
                    continue;
                OwnerContent = true;
                Count(entry, foreign: true);
            }
            if (Directory.Exists(temporary) && !StorageFiles.IsLink(new DirectoryInfo(temporary)))
            {
                foreach (var entry in new DirectoryInfo(temporary).EnumerateFileSystemInfos())
                {
                    Tick(entry.FullName);
                    OwnerContent = true;
                    if (StorageFiles.IsLink(entry))
                        Links++;
                    else if (entry is FileInfo file)
                    {
                        Leftovers++;
                        LeftoverBytes += file.Length;
                    }
                    else
                        Walk((DirectoryInfo)entry);
                }
            }
            if (Directory.Exists(blobs) && !StorageFiles.IsLink(new DirectoryInfo(blobs)))
                WalkBlobs(new DirectoryInfo(blobs));
        }

        private void WalkBlobs(DirectoryInfo blobs)
        {
            foreach (var entry in blobs.EnumerateFileSystemInfos())
            {
                Tick(entry.FullName);
                OwnerContent = true;
                if (StorageFiles.IsLink(entry))
                {
                    Links++;
                    continue;
                }
                if (entry is FileInfo stray)
                {
                    ForeignFiles++;
                    ForeignBytes += stray.Length;
                    continue;
                }
                var shard = (DirectoryInfo)entry;
                foreach (var item in shard.EnumerateFileSystemInfos())
                {
                    Tick(item.FullName);
                    if (StorageFiles.IsLink(item))
                    {
                        Links++;
                        continue;
                    }
                    if (item is FileInfo file)
                    {
                        if (ContentHash.TryParse(file.Name.ToLowerInvariant(), out var hash) &&
                            string.Equals(hash.Value[..2], shard.Name.ToLowerInvariant(), StringComparison.Ordinal))
                        {
                            CacheEntries++;
                            CacheBytes += file.Length;
                        }
                        else
                        {
                            ForeignFiles++;
                            ForeignBytes += file.Length;
                        }
                    }
                    else
                    {
                        Walk((DirectoryInfo)item);
                    }
                }
            }
        }

        /// <summary>Anything below a folder that is not part of the layout: other files (links counted, never followed).</summary>
        private void Walk(DirectoryInfo folder)
        {
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                Tick(entry.FullName);
                Count(entry, foreign: true);
            }
        }

        private void Count(FileSystemInfo entry, bool foreign)
        {
            if (StorageFiles.IsLink(entry))
            {
                Links++;
                return;
            }
            if (entry is FileInfo file)
            {
                if (foreign)
                {
                    ForeignFiles++;
                    ForeignBytes += file.Length;
                }
                return;
            }
            Walk((DirectoryInfo)entry);
        }

        private void ReadRetention(string file)
        {
            var bytes = ReadShared(file, HumanCatalogueJournal.MaximumJournalBytes);
            if (bytes is null)
            {
                Retention = StorageScanRetention.Unreadable;
                return;
            }
            switch (HumanCatalogueJournal.Inspect(bytes, scanner.process, out _, out var owner, out _))
            {
                case HumanCatalogueJournalState.None:
                    Retention = StorageScanRetention.None;
                    break;
                case HumanCatalogueJournalState.SameProcess:
                    Retention = StorageScanRetention.ThisProcess;
                    break;
                case HumanCatalogueJournalState.Foreign:
                    RetentionProcessId = owner;
                    ProcessPresence answer;
                    try
                    {
                        answer = owner > 0 ? scanner.presence.Query(owner) : ProcessPresence.Unknown;
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        answer = ProcessPresence.Unknown;
                    }
                    Retention = answer == ProcessPresence.Absent ? StorageScanRetention.Stale : StorageScanRetention.OtherProcessRunning;
                    break;
                default:
                    Retention = StorageScanRetention.Unreadable;
                    break;
            }
        }

        /// <summary>Reads at most <paramref name="maximumBytes"/> with read, write and delete sharing; null when it is larger, gone or unreadable.</summary>
        private static byte[]? ReadShared(string file, int maximumBytes)
        {
            try
            {
                using var stream = new FileStream(file, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.ReadWrite | FileShare.Delete,
                });
                if (stream.Length > maximumBytes)
                    return null;
                var buffer = new byte[stream.Length];
                var total = 0;
                int read;
                while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
                    total += read;
                return total == buffer.Length ? buffer : buffer[..total];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
