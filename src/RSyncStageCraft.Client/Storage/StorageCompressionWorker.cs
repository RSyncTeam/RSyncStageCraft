using System.Buffers;
using System.Security.Cryptography;

namespace RSyncStageCraft.Core.Storage;

/// <summary>An admitted pass, for <see cref="StorageCompressionWorker.Begin"/>. The record is the Running record the resolver wrote and read back.</summary>
public sealed record StorageCompressionPlan(StorageCompressionRecord Record, string LeaseValue);

public enum StorageCompressionOutcome
{
    Finished,

    /// <summary>A hash mismatch, a file that could not be read back, disk full, low space, or a scope that could not be listed.</summary>
    Stopped,

    /// <summary>An orderly unload between files: the attempt is given back.</summary>
    Cancelled,
}

/// <summary>
/// The load-time pass. It runs only
/// in a load that composed no cache, store or runner, holding the lease (taken
/// by the resolver), the storage record lock and the exclusive in-use lock. Per file
/// it holds one handle through the set, the hash, the timestamp restoration
/// and the on-disk read. A hash mismatch stops the pass and changes nothing
/// further. Cancellation is checked between files only: RSC never interrupts
/// an in-flight native call. When it ends it writes its terminal state (only
/// over its own Running attempt), then releases the lease, then the in-use
/// lock, then the record lock.
/// </summary>
public sealed class StorageCompressionWorker
{
    private const int BufferBytes = 1024 * 1024;

    private readonly StorageLayout layout;
    private readonly StorageCompressionPlan plan;
    private readonly IStorageMoveLease lease;
    private readonly IFileCompression compression;
    private readonly Func<string, long?> freeBytes;
    private StorageLockHold? inUse;
    private StorageLockHold? recordHold;
    private int started;
    private volatile string? progress;

    private StorageCompressionWorker(StorageLayout layout, StorageCompressionPlan plan, IStorageMoveLease lease, IFileCompression compression,
        Func<string, long?> freeBytes)
    {
        this.layout = layout;
        this.plan = plan;
        this.lease = lease;
        this.compression = compression;
        this.freeBytes = freeBytes;
    }

    /// <summary>The worker's step or result, for Settings, Storage. Names no path.</summary>
    public string? Progress => progress;

    /// <summary>The pass's record as admitted.</summary>
    public StorageCompressionRecord Record => plan.Record;

    /// <summary>Test seam: called with a point name and the file's hash at each step of a file; a throw stops the worker there, as a crash would.</summary>
    internal Action<string, string>? Checkpoint { get; set; }

    /// <summary>Test seam: the record writer (a failing terminal write, for the interruption tests).</summary>
    internal Func<StorageLayout, StorageCompressionRecord, bool> Writer { get; set; } = StorageCompressionPass.TryWrite;

    /// <summary>The worker for an admitted pass. The lease is already held (the resolver took it); the worker releases it when it has wholly exited.</summary>
    public static StorageCompressionWorker Begin(StorageLayout layout, StorageCompressionPlan plan, IStorageMoveLease lease, IFileCompression compression,
        Func<string, long?> freeBytes)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(compression);
        ArgumentNullException.ThrowIfNull(freeBytes);
        return new StorageCompressionWorker(layout, plan, lease, compression, freeBytes);
    }

    /// <summary>The worker owns both locks from here and releases them last, in order, when it has wholly exited (after an unload timeout too).</summary>
    public void Own(StorageLockHold exclusiveInUse, StorageLockHold recordLock)
    {
        ArgumentNullException.ThrowIfNull(exclusiveInUse);
        ArgumentNullException.ThrowIfNull(recordLock);
        if (Interlocked.CompareExchange(ref inUse, exclusiveInUse, null) is not null)
            throw new InvalidOperationException("The compression worker already owns its locks.");
        recordHold = recordLock;
    }

    /// <summary>The whole pass. Never throws for a failed step.</summary>
    public async Task<(StorageCompressionOutcome Outcome, string Text)> RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            return (StorageCompressionOutcome.Stopped, "This compression worker has already run.");
        try
        {
            return await Task.Run(() => RunSteps(cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            // Release order (section 5.5): the terminal write is done; then the lease, the in-use lock, and the record lock last.
            StorageMoveLease.Release(lease, plan.LeaseValue);
            Interlocked.Exchange(ref inUse, null)?.Dispose();
            Interlocked.Exchange(ref recordHold, null)?.Dispose();
        }
    }

    private (StorageCompressionOutcome Outcome, string Text) RunSteps(CancellationToken cancellationToken)
    {
        var action = plan.Record.Action;
        var verb = action switch
        {
            StorageCompressionAction.Compress => "compressed",
            StorageCompressionAction.Decompress => "decompressed",
            _ => "verified",
        };
        IReadOnlyList<StorageCompressionFile> files;
        int skipped;
        try
        {
            (files, skipped) = StorageCompressionScope.List(layout, plan.Record.Root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return End(StorageCompressionState.Stopped, new StorageCompressionResult(0, 0, 0, 0, 0, 0, 0, null,
                $"The pass stopped: the files could not be listed ({exception.GetType().Name}). Nothing was changed."));
        }
        var logicalTotal = files.Sum(file => file.Length);
        var margin = Math.Max(StorageStartupResolver.MinimumMarginBytes, logicalTotal / 20);
        int done = 0, changed = 0, already = 0, busy = 0;
        long logical = 0, onDisk = 0;
        StorageCompressionResult Result(string? stopHash, string text) =>
            new(done, changed, already, skipped, busy, logical, onDisk, stopHash, text);

        foreach (var file in files)
        {
            if (cancellationToken.IsCancellationRequested)
                return Cancel(Result(null, $"The pass was stopped at unload after {done} file(s); it runs again at the next load."));
            progress = $"{char.ToUpperInvariant(verb[0])}{verb[1..]} {done} of {files.Count} file(s)…";
            string? hash = null;
            long? fileOnDisk = null;
            var diskFull = false;
            var setFailed = false;
            try
            {
                if (action == StorageCompressionAction.Decompress)
                {
                    var before = compression.OnDiskBytes(file.Path);
                    var free = freeBytes(Path.GetDirectoryName(file.Path)!);
                    var growth = before is { } measured ? Math.Max(0, file.Length - measured) : file.Length;
                    if (free is null || free.Value < growth + margin)
                        return End(StorageCompressionState.Stopped, Result(null,
                            $"The pass stopped (low space) after {done} file(s): there is not enough free space to decompress the next file and keep a margin. " +
                            "Files already decompressed stay valid."));
                }
                var opened = compression.Open(file.Path, write: action != StorageCompressionAction.Verify, out var handle);
                if (opened != CompressionOpen.Opened || handle is null)
                {
                    handle?.Dispose();
                    if (opened == CompressionOpen.Busy)
                        busy++;
                    else
                        skipped++;
                    continue;
                }
                using (handle)
                {
                    if (action != StorageCompressionAction.Verify)
                    {
                        var written = handle.LastWriteTimeUtc;
                        var target = action == StorageCompressionAction.Compress;
                        if (handle.IsCompressed() == target)
                        {
                            already++;
                        }
                        else
                        {
                            switch (handle.Set(target))
                            {
                                case CompressionCall.Done:
                                    changed++;
                                    break;
                                case CompressionCall.DiskFull:
                                    diskFull = true;
                                    break;
                                default:
                                    setFailed = true;
                                    break;
                            }
                        }
                        Checkpoint?.Invoke("set", file.Hash);
                        hash = Hash(handle);
                        Checkpoint?.Invoke("hashed", file.Hash);
                        if (handle.LastWriteTimeUtc != written)
                            handle.LastWriteTimeUtc = written;
                        Checkpoint?.Invoke("restored", file.Hash);
                    }
                    else
                    {
                        hash = Hash(handle);
                        Checkpoint?.Invoke("hashed", file.Hash);
                    }
                    fileOnDisk = handle.OnDiskBytes();
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The handle is closed by now. A file whose timestamp, size or space could not be read stops the pass: it is kept as found.
                return End(StorageCompressionState.Stopped, Result(file.Hash,
                    $"The pass stopped at stored file {Short(file.Hash)} ({exception.GetType().Name}). It was kept as found; the pass changed nothing further."));
            }
            Checkpoint?.Invoke("closed", file.Hash);
            if (hash is null)
                return End(StorageCompressionState.Stopped, Result(file.Hash,
                    $"STOP: stored file {Short(file.Hash)} could not be read back after the change. It was kept as found; the pass changed nothing further."));
            if (!string.Equals(hash, file.Hash, StringComparison.Ordinal))
                return End(StorageCompressionState.Stopped, Result(file.Hash,
                    $"STOP: stored file {Short(file.Hash)} does not match its hash. It was kept as found, not deleted, rewritten or decompressed; " +
                    "the pass changed nothing further."));
            if (diskFull)
                return End(StorageCompressionState.Stopped, Result(null,
                    $"The pass stopped (disk full) after {done} file(s). Files already changed stay valid."));
            if (setFailed)
            {
                // Unchanged and verified: counted as skipped, not as done.
                skipped++;
                continue;
            }
            done++;
            logical += file.Length;
            onDisk += fileOnDisk ?? file.Length;
        }
        return End(StorageCompressionState.Finished, Result(null,
            $"{done} file(s) {verb}: {changed} changed, {already} already so, {skipped} skipped, {busy} busy. " +
            (action == StorageCompressionAction.Verify
                ? "Every file read matched its hash."
                : "Each file matched its hash after the change (read through the system cache; Verify at a later load reads it again).")));
    }

    /// <summary>The terminal write, only over this worker's own Running attempt; otherwise the plugin log keeps the outcome.</summary>
    private (StorageCompressionOutcome, string) End(StorageCompressionState state, StorageCompressionResult result)
    {
        var outcome = state == StorageCompressionState.Finished ? StorageCompressionOutcome.Finished : StorageCompressionOutcome.Stopped;
        var text = result.Text;
        if (!StillOurs())
            text += " (The pass record had changed, so this result was not recorded.)";
        else if (!Writer(layout, plan.Record with { State = state, Result = result }))
            text += " (The result could not be recorded; the next load counts this as an interrupted attempt.)";
        progress = text;
        return (outcome, text);
    }

    /// <summary>An orderly stop between files: Pending again, with the attempt given back.</summary>
    private (StorageCompressionOutcome, string) Cancel(StorageCompressionResult result)
    {
        var text = result.Text;
        if (!StillOurs() ||
            !Writer(layout, plan.Record with { State = StorageCompressionState.Pending, Attempts = plan.Record.Attempts - 1, ProcessId = 0, ProcessStartTicksUtc = 0, Result = result }))
            text += " (The record could not be set back; this attempt counts.)";
        progress = text;
        return (StorageCompressionOutcome.Cancelled, text);
    }

    private bool StillOurs() =>
        StorageCompressionPass.Read(layout, out var current) == StorageReadStatus.Read && current is { State: StorageCompressionState.Running } &&
        current.PassId == plan.Record.PassId && current.Attempts == plan.Record.Attempts && current.ProcessId == plan.Record.ProcessId &&
        current.ProcessStartTicksUtc == plan.Record.ProcessStartTicksUtc;

    /// <summary>SHA-256 through the pass's own handle, with a bounded buffer; null when it cannot be read.</summary>
    private static string? Hash(ICompressionFile handle)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long offset = 0;
            while (true)
            {
                var read = handle.Read(buffer.AsSpan(0, BufferBytes), offset);
                if (read <= 0)
                    break;
                sha.AppendData(buffer, 0, read);
                offset += read;
            }
            return Convert.ToHexStringLower(sha.GetHashAndReset());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string Short(string hash) => hash[..12];
}
