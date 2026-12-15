using System.Text.Json;
using System.Text.RegularExpressions;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// "Files and holds": the ownership record a save writes into
/// its lease lock (<c>convert/&lt;id&gt;.lock</c>) right after creating it. The
/// lock outlives the workspace, so ownership stays provable to the end of cleanup.
/// </summary>
public sealed record HumanBc7Ownership(string Format, string Id, string CatalogueId, int ProcessId, long ProcessStartTicksUtc)
{
    public const string CurrentFormat = "rsc-bc7-lease-1";
}

/// <summary><c>owner.json</c> in the workspace: the same fields and the state.</summary>
public sealed record HumanBc7OwnerState(string Format, string Id, string CatalogueId, int ProcessId, long ProcessStartTicksUtc, string State)
{
    public const string CurrentFormat = "rsc-bc7-workspace-1";
    public const string Converting = "Converting";
    public const string Ready = "Ready";
}

public enum HumanBc7CleanupOutcome
{
    /// <summary>The workspace (if any) and its lock were removed.</summary>
    Deleted,

    /// <summary>Step 1 was refused: a lease holder, or another cleanup, holds the lock. Nothing was touched.</summary>
    Held,

    /// <summary>Ownership was not proven: everything was kept and is reported.</summary>
    Unproven,

    /// <summary>A delete failed: what remains was kept, and is retried at the next sweep.</summary>
    Failed,
}

/// <summary>
/// A sweep's result: what it removed and kept, and whether this game process still holds a lease from an earlier load.
/// <paramref name="KeptBytes"/> is a lower bound unless <paramref name="Measured"/>.
/// </summary>
public sealed record HumanBc7SweepResult(int Deleted, int Held, int Unproven, int Failed, long KeptBytes, bool HeldByThisProcess, bool Measured = true)
{
    public static HumanBc7SweepResult Empty { get; } = new(0, 0, 0, 0, 0, false);
}

/// <summary>
/// Everything in <c>convert/</c>, measured for budget admission: complete, or
/// not. An incomplete measurement refuses a new conversion and changes nothing.
/// </summary>
/// <param name="Bytes">The bytes counted (complete only when <paramref name="Complete"/>).</param>
/// <param name="Problem">Why the measurement is incomplete (no path); null when complete.</param>
public sealed record HumanBc7Measurement(long Bytes, string? Problem)
{
    public bool Complete => Problem is null;
}

/// <summary>
/// "Cleanup procedure" and "The sweep". Everything lives in
/// <c>convert/</c> under the catalogue root of the session a save captured:
/// <c>&lt;id&gt;.lock</c> (the lease lock, holding the ownership record) and
/// the workspace <c>&lt;id&gt;/</c>. Cleanup opens only an <b>existing</b> lock,
/// exclusively; it never creates one, and a folder with no lock is never deleted.
/// </summary>
public static class HumanBc7Workspaces
{
    public const string FolderName = "convert";
    public const string LockExtension = ".lock";
    public const string OwnerFile = "owner.json";

    /// <summary>The bound on both ownership records (they are a few hundred bytes).</summary>
    public const int MaximumRecordBytes = 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4,
    };

    // RSC's fixed names in a workspace: the owner record and its write's temporary name, and each file's input and output.
    private static readonly Regex KnownName = new(@"\A(?:owner\.json|owner\.json\.[0-9a-f]{32}\.tmp|(?:in|out)-[0-9]{1,4}\.tex)\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary><c>convert/</c> under <paramref name="catalogueRoot"/>.</summary>
    public static string Folder(string catalogueRoot) => Path.Combine(catalogueRoot, FolderName);

    public static string LockPath(string convertFolder, string id) => Path.Combine(convertFolder, id + LockExtension);

    public static string WorkspacePath(string convertFolder, string id) => Path.Combine(convertFolder, id);

    public static string InputPath(string workspace, int index) => Path.Combine(workspace, $"in-{index}.tex");

    public static string OutputPath(string workspace, int index) => Path.Combine(workspace, $"out-{index}.tex");

    /// <summary>Writes <paramref name="ownership"/> into the held lock's own stream, flushed to disk. False when it does not fit or fails.</summary>
    public static bool WriteOwnership(StorageLockHold hold, HumanBc7Ownership ownership)
    {
        ArgumentNullException.ThrowIfNull(hold);
        ArgumentNullException.ThrowIfNull(ownership);
        if (FileStorageLocks.StreamOf(hold) is not { } stream)
            return false;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(ownership, Options);
        if (bytes.Length > MaximumRecordBytes)
            return false;
        try
        {
            stream.Position = 0;
            stream.SetLength(0);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>The ownership record in a held lock's stream; null when it is empty. Throws nothing: an unreadable record is <paramref name="unreadable"/>.</summary>
    internal static HumanBc7Ownership? ReadOwnership(FileStream stream, out bool unreadable)
    {
        unreadable = false;
        try
        {
            if (stream.Length == 0)
                return null;
            if (stream.Length > MaximumRecordBytes)
            {
                unreadable = true;
                return null;
            }
            var bytes = new byte[stream.Length];
            stream.Position = 0;
            stream.ReadExactly(bytes);
            var value = JsonSerializer.Deserialize<HumanBc7Ownership>(bytes, Options);
            if (value is null || value.Format != HumanBc7Ownership.CurrentFormat || !StorageFiles.IsId(value.Id) ||
                string.IsNullOrEmpty(value.CatalogueId))
            {
                unreadable = true;
                return null;
            }
            return value;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or
            ObjectDisposedException)
        {
            unreadable = true;
            return null;
        }
    }

    /// <summary>Publishes <c>owner.json</c> by an atomic rename (a temporary name first, then moved over).</summary>
    public static void WriteOwnerState(string workspace, HumanBc7OwnerState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!StorageFiles.WriteWithin(Path.Combine(workspace, OwnerFile), state, MaximumRecordBytes))
            throw new IOException("The workspace's owner record is too large.");
    }

    /// <summary>
    /// The cleanup procedure for one id, against <paramref name="convertFolder"/>
    /// of the captured root only:
    /// 1. the existing lock, opened exclusively (refused: <see cref="HumanBc7CleanupOutcome.Held"/>);
    /// 2. ownership proven from the lock's record and the folder's contents;
    /// 3. the workspace deleted, file by file, with the lock still held;
    /// 4. the lock closed, then deleted.
    /// </summary>
    public static HumanBc7CleanupOutcome Cleanup(string convertFolder, string id, string catalogueId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(convertFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogueId);
        if (!StorageFiles.IsId(id) || StorageFiles.LinkInPath(convertFolder) || !StorageFiles.IsPlainFolder(convertFolder))
            return HumanBc7CleanupOutcome.Unproven;
        var lockPath = LockPath(convertFolder, id);
        var workspace = WorkspacePath(convertFolder, id);
        var hold = FileStorageLocks.TryOpenExistingExclusive(lockPath);
        if (hold is null)
        {
            if (File.Exists(lockPath))
                return HumanBc7CleanupOutcome.Held;
            // Neither the lock nor the workspace exists: a sweep that won finished this id already (nothing to prove or keep).
            // A workspace with no lock is never proven, and is kept.
            return Directory.Exists(workspace) || File.Exists(workspace) ? HumanBc7CleanupOutcome.Unproven : HumanBc7CleanupOutcome.Deleted;
        }
        var outcome = HumanBc7CleanupOutcome.Deleted;
        try
        {
            var ownership = ReadOwnership(FileStorageLocks.StreamOf(hold)!, out var unreadable);
            var folder = new DirectoryInfo(workspace);
            if (ownership is null)
            {
                // An empty record with no folder is a crash right after create-new; anything else is not proven.
                if (unreadable || folder.Exists || File.Exists(workspace))
                    return HumanBc7CleanupOutcome.Unproven;
            }
            else
            {
                if (ownership.Id != id || ownership.CatalogueId != catalogueId)
                    return HumanBc7CleanupOutcome.Unproven;
                if (File.Exists(workspace))
                    return HumanBc7CleanupOutcome.Unproven;
                if (folder.Exists)
                {
                    if (Problem(folder, ownership) is not null)
                        return HumanBc7CleanupOutcome.Unproven;
                    if (!DeleteWorkspace(folder))
                        return outcome = HumanBc7CleanupOutcome.Failed;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The workspace could not be read (or a delete failed outside DeleteWorkspace): everything left is kept and reported.
            return HumanBc7CleanupOutcome.Unproven;
        }
        finally
        {
            hold.Dispose();
        }
        // Step 4: the lock is closed above, then deleted. Another cleanup that opened it in between makes this refuse harmlessly.
        try
        {
            File.Delete(lockPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return File.Exists(lockPath) ? HumanBc7CleanupOutcome.Held : HumanBc7CleanupOutcome.Deleted;
        }
        return outcome;
    }

    /// <summary>Null when the workspace holds only RSC's fixed names, no link and no subfolder, and its owner record (if present) agrees.</summary>
    private static string? Problem(DirectoryInfo folder, HumanBc7Ownership ownership)
    {
        if (StorageFiles.IsLink(folder))
            return "the workspace is a link";
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo || StorageFiles.IsLink(entry) || !KnownName.IsMatch(entry.Name))
                return "an unexpected entry";
        }
        var owner = Path.Combine(folder.FullName, OwnerFile);
        switch (StorageFiles.Read(owner, out HumanBc7OwnerState? state, MaximumRecordBytes))
        {
            case StorageReadStatus.Absent:
                return null;
            case StorageReadStatus.Read when state!.Format == HumanBc7OwnerState.CurrentFormat && state.Id == ownership.Id &&
                                             state.CatalogueId == ownership.CatalogueId && state.ProcessId == ownership.ProcessId &&
                                             state.ProcessStartTicksUtc == ownership.ProcessStartTicksUtc &&
                                             state.State is HumanBc7OwnerState.Converting or HumanBc7OwnerState.Ready:
                return null;
            default:
                return "the owner record disagrees";
        }
    }

    /// <summary>Each file (link-checked), then the folder. False on the first failure; what remains stays.</summary>
    private static bool DeleteWorkspace(DirectoryInfo folder)
    {
        try
        {
            foreach (var file in folder.EnumerateFiles().OrderBy(file => file.Name == OwnerFile ? 1 : 0).ThenBy(file => file.Name, StringComparer.Ordinal))
            {
                if (StorageFiles.IsLink(file))
                    return false;
                file.Delete();
            }
            folder.Delete(recursive: false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The sweep: the cleanup procedure for every id in <paramref name="convertFolder"/>,
    /// as a lock or as a folder. A lock it cannot open whose record names
    /// <paramref name="process"/> is a lease this game process kept from an
    /// earlier load (<see cref="HumanBc7SweepResult.HeldByThisProcess"/>).
    /// Kept bytes count everything left in <c>convert/</c>.
    /// </summary>
    public static HumanBc7SweepResult Sweep(string convertFolder, string catalogueId, HumanCatalogueProcess process)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(convertFolder);
        if (!Directory.Exists(convertFolder))
            return HumanBc7SweepResult.Empty;
        if (StorageFiles.LinkInPath(convertFolder) || !StorageFiles.IsPlainFolder(convertFolder))
            return new HumanBc7SweepResult(0, 0, 1, 0, 0, false, Measured: false);
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        int deleted = 0, held = 0, unproven = 0, failed = 0;
        var heldHere = false;
        try
        {
            foreach (var entry in new DirectoryInfo(convertFolder).EnumerateFileSystemInfos())
            {
                var name = entry is FileInfo && entry.Name.EndsWith(LockExtension, StringComparison.Ordinal)
                    ? entry.Name[..^LockExtension.Length]
                    : entry.Name;
                if (StorageFiles.IsId(name))
                    ids.Add(name);
                else
                    unproven++;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new HumanBc7SweepResult(0, 0, 1, 0, BytesIn(convertFolder), false, Measured: false);
        }
        foreach (var id in ids)
        {
            // Removed meanwhile (a settlement finished it after the listing): not this sweep's removal, and not counted.
            if (!File.Exists(LockPath(convertFolder, id)) && !Directory.Exists(WorkspacePath(convertFolder, id)) &&
                !File.Exists(WorkspacePath(convertFolder, id)))
                continue;
            HumanBc7CleanupOutcome outcome;
            try
            {
                outcome = Cleanup(convertFolder, id, catalogueId);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // One unreadable leftover never stops the sweep: it is kept and counted.
                outcome = HumanBc7CleanupOutcome.Unproven;
            }
            switch (outcome)
            {
                case HumanBc7CleanupOutcome.Deleted:
                    deleted++;
                    break;
                case HumanBc7CleanupOutcome.Held:
                    held++;
                    heldHere |= HeldBy(LockPath(convertFolder, id), process);
                    break;
                case HumanBc7CleanupOutcome.Unproven:
                    unproven++;
                    break;
                default:
                    failed++;
                    break;
            }
        }
        var measured = Measure(convertFolder);
        return new HumanBc7SweepResult(deleted, held, unproven, failed, measured.Bytes, heldHere, measured.Complete);
    }

    /// <summary>
    /// A held lock's record, read through a handle that shares read and
    /// write (as the lease does), names <paramref name="process"/>. Used only
    /// to refuse BC7, never to delete.
    /// </summary>
    internal static bool HeldBy(string lockPath, HumanCatalogueProcess process)
    {
        try
        {
            var info = new FileInfo(lockPath);
            if (!info.Exists || StorageFiles.IsLink(info) || info.Length > MaximumRecordBytes)
                return false;
            using var stream = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var ownership = ReadOwnership(stream, out _);
            return ownership is not null && ownership.ProcessId == process.Id && ownership.ProcessStartTicksUtc == process.StartTicksUtc;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The deepest folder level measured below <c>convert/</c> (RSC's own layout uses one).</summary>
    public const int MeasureDepth = 8;

    /// <summary>The most entries measured below <c>convert/</c>.</summary>
    public const int MeasureEntries = 4096;

    /// <summary>
    /// A lower bound of the bytes under <paramref name="convertFolder"/>, for
    /// reports only: what <see cref="Measure"/> counted, complete or not.
    /// </summary>
    public static long BytesIn(string convertFolder) => Measure(convertFolder).Bytes;

    /// <summary>
    /// Every file under
    /// <paramref name="convertFolder"/>, at any depth (to <see cref="MeasureDepth"/>
    /// and <see cref="MeasureEntries"/>), counted without following a link. The
    /// measurement is incomplete (and admission refuses) when anything cannot
    /// be read, a link or other special entry is found (its content is not
    /// knowable without following it), or a bound is passed. Reads only.
    /// </summary>
    public static HumanBc7Measurement Measure(string convertFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(convertFolder);
        long total = 0;
        var entries = 0;
        try
        {
            if (File.Exists(convertFolder))
                return new HumanBc7Measurement(0, "the conversion folder is a file");
            if (!Directory.Exists(convertFolder))
                return new HumanBc7Measurement(0, null);
            if (StorageFiles.LinkInPath(convertFolder) || !StorageFiles.IsPlainFolder(convertFolder))
                return new HumanBc7Measurement(0, "the conversion folder is a link");
            var pending = new Stack<(DirectoryInfo Folder, int Depth)>();
            pending.Push((new DirectoryInfo(convertFolder), 0));
            while (pending.Count > 0)
            {
                var (folder, depth) = pending.Pop();
                foreach (var entry in folder.EnumerateFileSystemInfos())
                {
                    if (++entries > MeasureEntries)
                        return new HumanBc7Measurement(total, "the conversion folder holds too many entries to measure");
                    if (StorageFiles.IsLink(entry) || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        return new HumanBc7Measurement(total, "the conversion folder holds a link");
                    switch (entry)
                    {
                        case FileInfo file:
                            total += file.Length;
                            break;
                        case DirectoryInfo inner when depth + 1 <= MeasureDepth:
                            pending.Push((inner, depth + 1));
                            break;
                        case DirectoryInfo:
                            return new HumanBc7Measurement(total, "the conversion folder is nested too deeply to measure");
                        default:
                            return new HumanBc7Measurement(total, "the conversion folder holds an entry that cannot be measured");
                    }
                }
            }
            return new HumanBc7Measurement(total, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new HumanBc7Measurement(total, $"the conversion folder could not be read in full ({exception.GetType().Name})");
        }
    }
}
