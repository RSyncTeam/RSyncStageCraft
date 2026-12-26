using System.Buffers;
using System.Security.Cryptography;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Core.Actors.Humans;

public enum HumanCatalogueImportStatus
{
    /// <summary>Copied, and the copy's hash and size are the expected ones.</summary>
    Stored,
    /// <summary>The same content was already stored, and was verified by a full re-hash.</summary>
    AlreadyStored,
    /// <summary>The source's content is not what the plan hashed (it changed, or it was replaced).</summary>
    SourceChanged,
    SourceUnreadable,
    /// <summary>The store does not have room within its limit; nothing is evicted.</summary>
    Full,
    /// <summary>A stored file with this name does not verify; it is reported and kept, never replaced or deleted.</summary>
    StoredFileDamaged,
    StoreUnavailable,
}

/// <summary>One entry as <see cref="HumanCatalogueStore.List"/> reports it: no path and no stored data.</summary>
public sealed record HumanCatalogueListing(
    string Label, string ShortId, DateTimeOffset CapturedUtc, int GamePaths, int Files, long Bytes, int Outside, bool Complete,
    HumanCatalogueSkeleton? Skeleton, HumanCatalogueVersions Versions, int? ProfileBones = null);

/// <summary>One read-only selection for the exact catalogue session and stop shown to the player.</summary>
internal sealed record RemovalPreview(StorageSession Session, StorageStopMarker Stop,
    IReadOnlyList<(Guid EntryId, string Label)> Targets);

/// <summary>How one saved-look deletion ended. Counts only.</summary>
public sealed record HumanCatalogueDeleteResult(bool Deleted, string? Refusal, int Removed, int Kept, int NotRemoved);

/// <summary>The catalogue as listed: its entries, entry files that could not be read, and stored files no entry names.</summary>
public sealed record HumanCatalogueList(IReadOnlyList<HumanCatalogueListing> Entries, int UnreadableEntries, int OrphanFiles, long UsedBytes, long LimitBytes);

/// <summary>
/// The local catalogue store. It is not the disposable
/// appearance cache and shares nothing with it.
/// <list type="bullet">
/// <item><c>blobs/&lt;sha-256&gt;.blob</c>: raw copies of the owner's mod
/// files, named by content. A file is copied to a temporary name while it is
/// hashed, then renamed; a copy whose hash or size is not the planned one is
/// removed and the capture is refused.</item>
/// <item><c>entries/&lt;entry id&gt;.json</c>: one entry each, written to a
/// temporary name and renamed without overwriting. Only
/// <see cref="RenameAsync"/> replaces an entry file, with exactly its label
/// changed.</item>
/// <item>Nothing is ever evicted, replaced or deleted, apart from this
/// store's own temporary files (removed at startup and on failure) and
/// Two operations change saved looks. Use <see cref="RenameAsync"/>
/// (one entry's label) and <see cref="DeleteAsync"/> (one entry and the
/// stored files that no other entry names). A capture that does not fit
/// within the configured limit (20 GiB by default) is refused.
/// Files that no entry
/// names are only counted.</item>
/// <item>The folder and its two subfolders are never used through a link.</item>
/// </list>
/// One capture at a time: every write is serialized by the store.
/// A capture, an upload or publication of a saved look, and
/// every hold on a stored file each keep one use of the store
/// (<see cref="UseAsync"/>); a delete is admitted only when there is none,
/// and a use started during a delete waits for it.
/// </summary>
public sealed class HumanCatalogueStore
{
    /// <summary>Called after a blob or entry file is published under its final name (the owning session's change signal).</summary>
    public Action? Committed { get; init; }

    /// <summary>
    /// Saved looks have a 20 GiB limit (21,474,836,480 bytes). They are never evicted. A capture
    /// that does not fit is refused. It counts the distinct stored files' logical bytes, and is separate from the download
    /// cache's limit and from the server's account quota.
    /// </summary>
    public const long DefaultLimitBytes = 20L * 1024 * 1024 * 1024;

    internal const string BlobExtension = ".blob";
    internal const string EntryExtension = ".json";
    internal const string TemporaryExtension = ".tmp";
    private const int BufferBytes = 81920;

    private readonly string blobs;
    private readonly string entries;
    private readonly SemaphoreSlim writer = new(1, 1);
    // Uses are taken only under the writer, so a delete holding it sees every use that started before it.
    private int uses;

    /// <summary>Creates the folders if needed and removes this store's leftover temporary files (RSC's own names only).</summary>
    /// <exception cref="IOException">The folder or a subfolder is a link, or cannot be prepared.</exception>
    public HumanCatalogueStore(string root, long limitBytes = DefaultLimitBytes)
        : this(root, limitBytes, readOnly: false, removeLeftovers: true)
    {
    }

    /// <summary>
    /// As above, but leftover
    /// temporary files (RSC's own names only) are removed only when
    /// <paramref name="removeLeftovers"/> is true (a managed root at load). A
    /// hands-off or prospective store keeps them;
    /// <see cref="RemoveLeftoverTemporaryFiles"/> removes them on request.
    /// </summary>
    public HumanCatalogueStore(string root, long limitBytes, bool removeLeftovers)
        : this(root, limitBytes, readOnly: false, removeLeftovers: removeLeftovers)
    {
    }

    /// <summary>
    /// Lists a catalogue without preparing it, for a storage move's
    /// verification: nothing is created, cleaned or written, and a missing
    /// subfolder lists as empty.
    /// </summary>
    /// <exception cref="IOException">The folder does not exist, or it or a subfolder is a link.</exception>
    public static HumanCatalogueList ListReadOnly(string root, long limitBytes = DefaultLimitBytes) =>
        new HumanCatalogueStore(root, limitBytes, readOnly: true, removeLeftovers: false).List();

    private HumanCatalogueStore(string root, long limitBytes, bool readOnly, bool removeLeftovers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limitBytes);
        Root = Path.GetFullPath(root);
        LimitBytes = limitBytes;
        blobs = Path.Combine(Root, "blobs");
        entries = Path.Combine(Root, "entries");
        if (readOnly)
        {
            if (!Directory.Exists(Root))
                throw new IOException("The catalogue folder does not exist.");
            foreach (var folder in new[] { Root, blobs, entries }.Where(Directory.Exists))
                RefuseLink(folder);
            return;
        }
        foreach (var folder in new[] { Root, blobs, entries })
        {
            Directory.CreateDirectory(folder);
            RefuseLink(folder);
        }
        if (removeLeftovers)
            RemoveLeftoverTemporaryFiles();
    }

    // Live data root: every temporary name this store handed out, so removing
    // leftovers never takes a live one (thread-safe; a name per temporary file).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> issuedTemporary =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private string NewTemporary(string folder, string stem)
    {
        var path = Path.Combine(folder, $"{stem}.{Guid.NewGuid():N}{TemporaryExtension}");
        issuedTemporary.TryAdd(path, 0);
        return path;
    }

    /// <summary>
    /// This store's leftover temporary files (in its blobs and entries folders,
    /// with the temporary extension, not handed out by this instance). With
    /// <paramref name="ownNamesOnly"/>, only the names this store makes
    /// (<see cref="IsOwnTemporaryName"/>).
    /// </summary>
    public IReadOnlyList<string> LeftoverTemporaryFiles(bool ownNamesOnly = false)
    {
        var found = new List<string>();
        foreach (var (folder, stemLength) in new[] { (blobs, ContentHash.HexLength), (entries, 32) })
        {
            if (!Directory.Exists(folder))
                continue;
            RefuseLink(folder);
            foreach (var leftover in Directory.EnumerateFiles(folder, "*" + TemporaryExtension))
            {
                if (ownNamesOnly && !IsOwnTemporaryName(Path.GetFileName(leftover), stemLength))
                    continue;
                if (!issuedTemporary.ContainsKey(leftover))
                    found.Add(leftover);
            }
        }
        return found;
    }

    /// <summary>
    /// A name <see cref="NewTemporary"/> makes,
    /// exactly: the stem (a blob's hash, 64 lowercase hex, in the blobs folder;
    /// an entry id, 32 lowercase hex, in the entries folder), a GUID (32
    /// lowercase hex) and <see cref="TemporaryExtension"/>.
    /// </summary>
    internal static bool IsOwnTemporaryName(string fileName, int stemLength)
    {
        if (!fileName.EndsWith(TemporaryExtension, StringComparison.Ordinal))
            return false;
        var parts = fileName[..^TemporaryExtension.Length].Split('.');
        return parts.Length == 2 && IsLowerHex(parts[0], stemLength) && IsLowerHex(parts[1], 32);
    }

    private static bool IsLowerHex(string text, int length) =>
        text.Length == length && text.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>
    /// Removes this store's leftover temporary files: at construction on a
    /// managed root at load, after a switch makes a managed root current, or by
    /// "Remove leftover temporary files". Match only names generated by this store
    /// inside its own folders (<see cref="IsOwnTemporaryName"/>). At startup and during
    /// explicit cleanup, leave unknown names untouched. Never delete a
    /// file in use by this instance or follow a link.
    /// Returns how many were removed.
    /// </summary>
    public int RemoveLeftoverTemporaryFiles()
    {
        var removed = 0;
        foreach (var leftover in LeftoverTemporaryFiles(ownNamesOnly: true))
        {
            // A link with this name is removed itself, never its target.
            try
            {
                File.Delete(leftover);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Kept: removed by a later request or load.
            }
        }
        return removed;
    }

    public string Root { get; }

    public long LimitBytes { get; }

    /// <summary>Every stored file and entry file, in bytes (temporary files excluded).</summary>
    public long UsedBytes() =>
        Files(blobs, "*" + BlobExtension).Concat(Files(entries, "*" + EntryExtension))
            .Sum(file => new FileInfo(file).Length);

    // A read-only listing may find a subfolder missing; it lists as empty (a prepared store always has both).
    private static IEnumerable<string> Files(string folder, string pattern) =>
        Directory.Exists(folder) ? Directory.EnumerateFiles(folder, pattern) : Enumerable.Empty<string>();

    /// <summary>
    /// The bytes still to be copied for <paramref name="files"/> (those not
    /// already stored), and whether they and an entry of
    /// <paramref name="entryBytes"/> fit within the limit together. Checked
    /// before any copy, so a capture that cannot fit copies nothing (D6:
    /// refused, never evicted). Each import re-checks.
    /// </summary>
    public (bool Fits, long Missing) Room(IEnumerable<AppearanceBlobRef> files, long entryBytes)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentOutOfRangeException.ThrowIfNegative(entryBytes);
        long missing = 0;
        foreach (var file in files.DistinctBy(file => file.Hash))
        {
            if (!File.Exists(BlobFile(file.Hash)))
                missing += file.Size;
        }
        var used = UsedBytes();
        return (missing <= LimitBytes && used <= LimitBytes - missing && entryBytes <= LimitBytes - missing - used, missing);
    }

    /// <summary>
    /// Copies <paramref name="sourceFile"/> into the store as <paramref name="expected"/>.
    /// The source is read once, through one handle, and hashed while it is
    /// copied; only a copy with exactly the expected hash and size is kept.
    /// An existing stored file of that name is re-hashed in full and kept
    /// whatever the result.
    /// </summary>
    public async Task<HumanCatalogueImportStatus> ImportAsync(string sourceFile, AppearanceBlobRef expected, CancellationToken cancellationToken)
    {
        // Foreground operations wait only for the background worker to release its current file.
        using var storageActivity = await StorageActivityGate.Shared.EnterAsync(cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        ArgumentNullException.ThrowIfNull(expected);
        if (!expected.IsValid)
            throw new ArgumentException("not a valid blob", nameof(expected));
        await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var final = BlobFile(expected.Hash);
            if (File.Exists(final))
                return !IsLink(final) && await VerifyAsync(final, expected, cancellationToken).ConfigureAwait(false)
                    ? HumanCatalogueImportStatus.AlreadyStored
                    : HumanCatalogueImportStatus.StoredFileDamaged;
            long used;
            try
            {
                used = UsedBytes();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return HumanCatalogueImportStatus.StoreUnavailable;
            }
            if (used > LimitBytes - expected.Size)
                return HumanCatalogueImportStatus.Full;
            var temporary = NewTemporary(blobs, expected.Hash.Value);
            HumanCatalogueImportStatus status;
            try
            {
                status = await CopyAsync(sourceFile, temporary, expected, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Cancelled: no partial copy stays behind.
                TryDelete(temporary);
                throw;
            }
            if (status != HumanCatalogueImportStatus.Stored)
            {
                TryDelete(temporary);
                return status;
            }
            try
            {
                File.Move(temporary, final, overwrite: false);
                Committed?.Invoke();
                return HumanCatalogueImportStatus.Stored;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                TryDelete(temporary);
                return HumanCatalogueImportStatus.StoreUnavailable;
            }
        }
        finally
        {
            writer.Release();
        }
    }

    /// <summary>
    /// Writes <paramref name="entry"/> as a new, immutable entry file. Refused
    /// (false, with the reason) if its label is already used, if any file it
    /// names is not stored with its size, or if it does not fit within the limit.
    /// </summary>
    public async Task<(bool Written, string? Refusal)> WriteEntryAsync(HumanCatalogueEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var bytes = HumanCatalogueEntryCodec.Serialize(entry);
        if (bytes.Length > HumanCatalogueEntryCodec.MaximumEntryBytes)
            return (false, "the entry is too large");
        await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (existing, _) = ReadEntries();
            if (existing.Any(other => HumanCatalogueLabel.Same(other.Label, entry.Label)))
                return (false, "that label is already used");
            if (existing.Any(other => other.EntryId == entry.EntryId))
                return (false, "that entry id is already used");
            foreach (var blob in entry.Blobs)
            {
                var file = new FileInfo(BlobFile(Hash(blob.Hash)));
                if (!file.Exists || file.Length != blob.Size)
                    return (false, "a file of the entry is not stored");
            }
            if (UsedBytes() > LimitBytes - bytes.Length)
                return (false, "the catalogue is full");
            var final = Path.Combine(entries, entry.EntryId.ToString("N") + EntryExtension);
            var temporary = NewTemporary(entries, entry.EntryId.ToString("N"));
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, FileOptions.Asynchronous))
                {
                    await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, final, overwrite: false);
                Committed?.Invoke();
                return (true, null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                TryDelete(temporary);
                return (false, "the entry could not be written");
            }
            catch
            {
                TryDelete(temporary);
                throw;
            }
        }
        finally
        {
            writer.Release();
        }
    }

    /// <summary>
    /// The one entry with <paramref name="label"/> (ignoring case),
    /// read and checked as <see cref="List"/> reads it, or null with the
    /// reason. Read only: nothing in the store is written, renamed or deleted.
    /// </summary>
    public HumanCatalogueEntry? FindEntry(string label, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(label);
        var (found, unreadable) = ReadEntries();
        var matches = found.Where(entry => HumanCatalogueLabel.Same(entry.Label, label)).ToList();
        refusal = matches.Count switch
        {
            1 => null,
            0 when unreadable > 0 => $"no readable entry has that label ({unreadable} entry file(s) could not be read)",
            0 => "no entry has that label",
            _ => "more than one entry has that label",
        };
        return refusal is null ? matches[0] : null;
    }

    /// <summary>
    /// One use of the store, for a capture, an upload or
    /// publication of a saved look, or a hold. It is taken under the store's
    /// write lock, so one started while a delete runs waits for that delete;
    /// disposing it releases it, once. A delete is refused while any is kept.
    /// </summary>
    public async Task<IDisposable> UseAsync(CancellationToken cancellationToken)
    {
        await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref uses);
            return new Use(this);
        }
        finally
        {
            writer.Release();
        }
    }

    /// <summary>The uses kept now (a capture, an upload or publication, a hold).</summary>
    public int Uses => Volatile.Read(ref uses);

    private sealed class Use(HumanCatalogueStore store) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                Interlocked.Decrement(ref store.uses);
        }
    }

    /// <summary>
    /// One held lease on a stored file. The file is opened once,
    /// for reading, sharing only reading (so nothing can write, replace or
    /// delete it while held), re-hashed in full through that handle, and kept
    /// open. A missing, linked, resized or damaged file is reported, never
    /// replaced or deleted.
    /// </summary>
    public async Task<(HumanCatalogueHold? Hold, string? Problem)> HoldAsync(HumanCatalogueBlob blob, CancellationToken cancellationToken)
    {
        using var storageActivity = await StorageActivityGate.Shared.EnterAsync(cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(blob);
        if (!ContentHash.TryParse(blob.Hash, out var hash))
            return (null, "has no valid hash");
        // The hold keeps one use of the store until it is disposed; released here if no hold results.
        var use = await UseAsync(cancellationToken).ConfigureAwait(false);
        var file = BlobFile(hash);
        FileStream stream;
        try
        {
            if (!File.Exists(file))
            {
                use.Dispose();
                return (null, "is missing");
            }
            if (IsLink(file))
            {
                use.Dispose();
                return (null, "is a link");
            }
            stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, FileOptions.SequentialScan);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            use.Dispose();
            return (null, "could not be opened");
        }
        catch
        {
            use.Dispose();
            throw;
        }
        var kept = false;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            if (stream.Length != blob.Size)
                return (null, "has the wrong size");
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
                sha.AppendData(buffer, 0, read);
            if (!string.Equals(Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), hash.Value, StringComparison.Ordinal))
                return (null, "does not verify");
            stream.Position = 0;
            kept = true;
            return (HumanCatalogueHold.Stored(hash.Value, blob.Size, file, stream, use), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, "could not be read");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (!kept)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                use.Dispose();
            }
        }
    }

    /// <summary>
    /// Renames one saved look. Under the write lock: the label
    /// is checked (the capture's rules, unique ignoring case among the other
    /// entries), the entry with <paramref name="label"/> is read and checked
    /// as <see cref="List"/> reads it, and its file is written again with
    /// only the label changed: to a temporary file, decoded again and
    /// compared, then moved over the old file. On any failure the old file
    /// stays as it was. The entry id, files, Glamourer state, skeleton
    /// summary and profile are unchanged; nothing outside the entry file is
    /// written, and nothing reaches the server.
    /// </summary>
    public async Task<(bool Renamed, string? Refusal)> RenameAsync(string label, string newLabelText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(label);
        if (HumanCatalogueLabel.Normalize(newLabelText, out var labelRefusal) is not { } newLabel)
            return (false, labelRefusal);
        await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (found, unreadable) = ReadEntries();
            var matches = found.Where(entry => HumanCatalogueLabel.Same(entry.Label, label)).ToList();
            if (matches.Count != 1)
                return (false, matches.Count == 0
                    ? unreadable > 0 ? $"no readable saved look has that name ({unreadable} entry file(s) could not be read)" : "no saved look has that name"
                    : "more than one saved look has that name");
            var entry = matches[0];
            if (string.Equals(entry.Label, newLabel, StringComparison.Ordinal))
                return (false, "the new name is the current name");
            if (found.Any(other => other.EntryId != entry.EntryId && HumanCatalogueLabel.Same(other.Label, newLabel)))
                return (false, "that name is already used");
            var renamed = entry with { Label = newLabel };
            var bytes = HumanCatalogueEntryCodec.Serialize(renamed);
            if (bytes.Length > HumanCatalogueEntryCodec.MaximumEntryBytes)
                return (false, "the entry is too large");
            var final = Path.Combine(entries, entry.EntryId.ToString("N") + EntryExtension);
            var temporary = NewTemporary(entries, entry.EntryId.ToString("N"));
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, FileOptions.Asynchronous))
                {
                    await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }
                // The written file decodes to exactly the renamed entry before it replaces the old one.
                var decoded = HumanCatalogueEntryCodec.TryParse(await File.ReadAllBytesAsync(temporary, cancellationToken).ConfigureAwait(false), out _);
                if (decoded is null || !HumanCatalogueEntryCodec.Serialize(decoded).AsSpan().SequenceEqual(bytes) ||
                    !HumanCatalogueEntryCodec.Serialize(decoded with { Label = entry.Label }).AsSpan()
                        .SequenceEqual(HumanCatalogueEntryCodec.Serialize(entry)))
                {
                    TryDelete(temporary);
                    return (false, "the renamed entry did not read back; nothing was changed");
                }
                File.Move(temporary, final, overwrite: true);
                Committed?.Invoke();
                return (true, null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                TryDelete(temporary);
                return (false, "the entry could not be written; nothing was changed");
            }
            catch
            {
                TryDelete(temporary);
                throw;
            }
        }
        finally
        {
            writer.Release();
        }
    }

    /// <summary>
    /// Deletes one saved look, confirmed in the UI. Under the
    /// write lock, in one step:
    /// <list type="number">
    /// <item>Admission: refused while any use is kept (a capture, an upload
    /// or publication, a hold); a use started now waits for the lock.</item>
    /// <item>Every entry file is read first. One that cannot be read or
    /// decoded refuses the delete (it might name a shared file), as does an
    /// entry matching <paramref name="shortId"/> and
    /// <paramref name="label"/> other than exactly one.</item>
    /// <item>The entry file is deleted; if that fails, nothing is removed.</item>
    /// <item>Each stored file this entry named that no other entry names is
    /// deleted; one that cannot be is counted, never retried.</item>
    /// </list>
    /// Never touched: files no entry named before, other entries, the
    /// appearance cache, server entries, publications and placed actors.
    /// </summary>
    public async Task<HumanCatalogueDeleteResult> DeleteAsync(string shortId, string label, CancellationToken cancellationToken)
    {
        using var storageActivity = await StorageActivityGate.Shared.EnterAsync(cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(shortId);
        ArgumentNullException.ThrowIfNull(label);
        static HumanCatalogueDeleteResult Refused(string why) => new(false, why, 0, 0, 0);
        await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Uses > 0)
                return Refused("a save, an upload or a held file is using the saved looks; nothing was removed");
            var (found, unreadable) = ReadEntries();
            if (unreadable > 0)
                return Refused($"{unreadable} saved-look file(s) could not be read, and one might use the same files; nothing was removed");
            var matches = found.Where(entry => entry.ShortId == shortId && HumanCatalogueLabel.Same(entry.Label, label)).ToList();
            if (matches.Count != 1)
                return Refused(matches.Count == 0
                    ? "no saved look has that name and id (it may have been renamed or deleted); nothing was removed"
                    : "more than one saved look has that name and id; nothing was removed");
            return DeleteLocked(matches[0], found);
        }
        finally
        {
            writer.Release();
        }
    }

    private HumanCatalogueDeleteResult DeleteLocked(HumanCatalogueEntry entry, List<HumanCatalogueEntry> found)
    {
        var others = found.Where(other => other.EntryId != entry.EntryId)
            .SelectMany(other => other.Blobs.Select(blob => blob.Hash)).ToHashSet(StringComparer.Ordinal);
        try
        {
            File.Delete(Path.Combine(entries, entry.EntryId.ToString("N") + EntryExtension));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(false, "the saved look's file could not be deleted; nothing was removed", 0, 0, 0);
        }
        int removed = 0, kept = 0, notRemoved = 0;
        foreach (var hash in entry.Blobs.Select(blob => blob.Hash).Distinct(StringComparer.Ordinal))
        {
            if (others.Contains(hash))
            {
                kept++;
                continue;
            }
            if (!ContentHash.TryParse(hash, out var parsed))
            {
                notRemoved++;
                continue;
            }
            var file = BlobFile(parsed);
            try
            {
                if (!File.Exists(file))
                    continue;
                File.Delete(file);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                notRemoved++;
            }
        }
        return new HumanCatalogueDeleteResult(true, null, removed, kept, notRemoved);
    }

    // A recovery confirmation is a grant over specific entries in one session.
    // The historical labels on a stop are only a hint and never authorize deletion.
    private static HumanCatalogueEntry[] Referring(IEnumerable<HumanCatalogueEntry> entries, string hash) =>
        entries.Where(entry => entry.Blobs.Any(blob => blob.Hash == hash)).OrderBy(entry => entry.EntryId).ToArray();

    internal RemovalPreview? PreviewRemoval(StorageSession session, StorageStopMarker stop)
    {
        if (stop.Hash is not { } hash)
            return null;
        var (found, unreadable) = ReadEntries();
        if (unreadable != 0)
            return null;
        var targets = Referring(found, hash).Select(entry => (entry.EntryId, entry.Label)).ToArray();
        return targets.Length == 0 ? null : new RemovalPreview(session, stop, Array.AsReadOnly(targets));
    }

    internal async Task<(bool Complete, IReadOnlyList<string> Lines)> RemoveConfirmedAsync(RemovalPreview preview, StorageSession session,
        StorageLayout layout, IStorageLocks locks, IStorageSlots slots, int ownSlot, CancellationToken cancellationToken)
    {
        const string changed = "Nothing removed. The saved looks, location or stop changed or could not be verified. Review again.";
        if (!ReferenceEquals(preview.Session, session) || !ReferenceEquals(this, session.Store()) || preview.Stop.Hash is not { } hash)
            return (false, [changed]);
        using var activity = await StorageActivityGate.Shared.EnterAsync(cancellationToken).ConfigureAwait(false);
        await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The writer covers this instance. New plugin loads must pass the
            // maintenance byte after taking their slot, before accessing storage.
            using var maintenance = slots.TryMaintenance();
            if (maintenance is null || ownSlot is < 0 or >= FileStorageSlots.Slots || slots.OtherSlotsInUse(ownSlot))
                return (false, ["Nothing removed. Another load may be using storage. Review again when it is free."]);
            using var record = locks.TryRecord();
            if (record is null || Uses != 0 ||
                !StorageCompressionStates.SameStop(preview.Stop, StorageWork.Location(layout, session.Commit)?.Stop))
                return (false, [changed]);
            var (found, unreadable) = ReadEntries();
            var targets = Referring(found, hash);
            if (unreadable != 0 || targets.Length == 0 ||
                !targets.Select(entry => (entry.EntryId, entry.Label)).SequenceEqual(preview.Targets))
                return (false, [changed]);

            cancellationToken.ThrowIfCancellationRequested();
            var lines = new List<string>();
            foreach (var entry in targets)
            {
                var result = DeleteLocked(entry, found);
                if (!result.Deleted)
                {
                    lines.Add($"Removal stopped at {entry.Label} ({entry.ShortId}): {result.Refusal}");
                    return (false, lines);
                }
                found.Remove(entry);
                lines.Add(HumanCatalogueManageCommand.Deleted(entry.Label, entry.ShortId, result));
                if (result.NotRemoved != 0)
                    return (false, lines);
            }
            return (true, lines);
        }
        finally
        {
            writer.Release();
        }
    }


    /// <summary>
    /// The saved looks that name the stored file
    /// <paramref name="hash"/>, by label and short id, read only; and how many
    /// entry files could not be read (one of them might name it too).
    /// </summary>
    public static (IReadOnlyList<(string Label, string ShortId)> Looks, int Unreadable) UsingReadOnly(string root, string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        var store = new HumanCatalogueStore(root, DefaultLimitBytes, readOnly: true, removeLeftovers: false);
        var (found, unreadable) = store.ReadEntries();
        var looks = found.Where(entry => entry.Blobs.Any(blob => string.Equals(blob.Hash, hash, StringComparison.Ordinal)))
            .OrderBy(entry => entry.CapturedUtc).ThenBy(entry => entry.EntryId)
            .Select(entry => (entry.Label, entry.ShortId)).ToList();
        return (looks, unreadable);
    }

    /// <summary>True if an entry already uses <paramref name="label"/> (ignoring case).</summary>
    public bool HasLabel(string label) => ReadEntries().Entries.Any(entry => HumanCatalogueLabel.Same(entry.Label, label));

    /// <summary>
    /// Every entry, with completeness: each file it names is stored with its
    /// size (not re-hashed here; a spawn re-verifies). No path is reported.
    /// </summary>
    public HumanCatalogueList List()
    {
        var (found, unreadable) = ReadEntries();
        var stored = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var file in Files(blobs, "*" + BlobExtension))
            stored[Path.GetFileNameWithoutExtension(file)] = new FileInfo(file).Length;
        var named = new HashSet<string>(StringComparer.Ordinal);
        var listings = new List<HumanCatalogueListing>(found.Count);
        foreach (var entry in found.OrderBy(entry => entry.CapturedUtc).ThenBy(entry => entry.EntryId))
        {
            var complete = true;
            foreach (var blob in entry.Blobs)
            {
                named.Add(blob.Hash);
                complete &= stored.TryGetValue(blob.Hash, out var size) && size == blob.Size;
            }
            listings.Add(new HumanCatalogueListing(entry.Label, entry.ShortId, entry.CapturedUtc, entry.Paths.Count, entry.Counts.Files,
                entry.Counts.Bytes, entry.Counts.Outside, complete, entry.Skeleton, entry.Versions, entry.ProfileCounts?.Bones));
        }
        return new HumanCatalogueList(listings, unreadable, stored.Keys.Count(hash => !named.Contains(hash)), UsedBytes(), LimitBytes);
    }

    private (List<HumanCatalogueEntry> Entries, int Unreadable) ReadEntries()
    {
        var found = new List<HumanCatalogueEntry>();
        var unreadable = 0;
        foreach (var file in Files(entries, "*" + EntryExtension))
        {
            HumanCatalogueEntry? entry = null;
            try
            {
                var info = new FileInfo(file);
                if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.Length <= HumanCatalogueEntryCodec.MaximumEntryBytes)
                    entry = HumanCatalogueEntryCodec.TryParse(File.ReadAllBytes(file), out _);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
            // The file name must be the entry's own id. HV-6: a received entry is
            // never written here, so one found in this folder is unreadable.
            if (entry is not null && entry.Format != HumanCatalogueEntry.SharedFormat &&
                Path.GetFileNameWithoutExtension(file) == entry.EntryId.ToString("N"))
                found.Add(entry);
            else
                unreadable++;
        }
        return (found, unreadable);
    }

    private string BlobFile(ContentHash hash) => Path.Combine(blobs, hash.Value + BlobExtension);

    private static ContentHash Hash(string text) =>
        ContentHash.TryParse(text, out var hash) ? hash : throw new ArgumentException("not a content hash", nameof(text));

    private static async Task<HumanCatalogueImportStatus> CopyAsync(string source, string temporary, AppearanceBlobRef expected, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            FileStream input;
            try
            {
                input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferBytes,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return HumanCatalogueImportStatus.SourceUnreadable;
            }
            await using (input)
            {
                FileStream output;
                try
                {
                    output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, FileOptions.Asynchronous);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return HumanCatalogueImportStatus.StoreUnavailable;
                }
                await using (output)
                {
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    long total = 0;
                    while (true)
                    {
                        int read;
                        try
                        {
                            read = await input.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            return HumanCatalogueImportStatus.SourceUnreadable;
                        }
                        if (read == 0)
                            break;
                        total += read;
                        // Never more than the planned size: a grown file has changed.
                        if (total > expected.Size)
                            return HumanCatalogueImportStatus.SourceChanged;
                        sha.AppendData(buffer, 0, read);
                        try
                        {
                            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            return HumanCatalogueImportStatus.StoreUnavailable;
                        }
                    }
                    if (total != expected.Size ||
                        !string.Equals(Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), expected.Hash.Value, StringComparison.Ordinal))
                        return HumanCatalogueImportStatus.SourceChanged;
                    try
                    {
                        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                        output.Flush(flushToDisk: true);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        return HumanCatalogueImportStatus.StoreUnavailable;
                    }
                }
            }
            return HumanCatalogueImportStatus.Stored;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>A full re-hash of a stored file. Unreadable counts as not verified.</summary>
    private static async Task<bool> VerifyAsync(string file, AppearanceBlobRef expected, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != expected.Size)
                return false;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
                sha.AppendData(buffer, 0, read);
            return string.Equals(Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), expected.Hash.Value, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // A stored file that is a link is never followed: it counts as damaged (kept, not replaced).
    private static bool IsLink(string file)
    {
        var info = new FileInfo(file);
        return info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0;
    }

    private static void RefuseLink(string folder)
    {
        var info = new DirectoryInfo(folder);
        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A catalogue folder is a link.");
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
