using System.Buffers;
using System.Security.Cryptography;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// The texture converter, as the plugin binds it to Penumbra's
/// <c>ConvertTextureFile</c> (Penumbra.Api 5.15.1) with <c>Bc7Tex</c> and
/// mipmaps. The Client stays IPC-free; tests use a fake.
/// </summary>
public interface IHumanTextureConverter
{
    /// <summary>Null when a conversion can be started now; otherwise why not (P1: the save is refused with it).</summary>
    string? Unavailable();

    /// <summary>
    /// Starts one conversion of <paramref name="inputFile"/> into
    /// <paramref name="outputFile"/> (always a different path). May throw
    /// synchronously; the returned task ends when the conversion has finished
    /// or failed. It cannot be cancelled.
    /// </summary>
    Task Start(string inputFile, string outputFile);
}

/// <summary>Truthful progress: the current file's short name and the completed and total counts. No percentage and no estimate.</summary>
public sealed record HumanBc7Progress(string CurrentFile, int Completed, int Total);

/// <summary>What a BC7 save's capture needs besides the plan (memory only).</summary>
/// <param name="Session">The session the save captured; the lease takes its own use of it and stays bound to its root.</param>
/// <param name="Process">This game process, for the ownership record and the same-process sweep check.</param>
/// <param name="Detacher">Unload: keeps a handle open until the game exits (production: <see cref="HumanCatalogueHoldSet.DetachHandle"/>).</param>
/// <param name="BudgetBytes">The temporary budget across every workspace, kept ones included.</param>
/// <param name="FreeBytes">
/// The free space at a folder (production: the volume's available bytes). Required: a missing reader, or a reading
/// that is unknown (null), refuses the conversion. Tests pass an explicit reading.
/// </param>
public sealed record HumanBc7Context(
    IHumanTextureConverter Converter,
    StorageSession? Session,
    string CatalogueRoot,
    string CatalogueId,
    HumanCatalogueProcess Process,
    Func<FileStream, bool> Detacher,
    IProgress<HumanBc7Progress>? Progress = null,
    long BudgetBytes = HumanBc7Conversion.DefaultBudgetBytes,
    Func<string, long?>? FreeBytes = null)
{
    internal Action<HumanBc7Lease>? OnWorkspaceAttached { get; init; }

    /// <summary>Test seam only: handed to the lease, called at each settlement step on the settling thread (production: null).</summary>
    internal Action<HumanBc7Lease, HumanBc7SettleStep>? SettleStep { get; init; }

    /// <summary>Test seam only: called at each construction step on the saving thread (production: null).</summary>
    internal Action<HumanBc7ConstructionStep>? ConstructionStep { get; init; }

    public override string ToString() => "BC7 context";
}

/// <summary>
/// A conversion's result: the plan to import (converted files read from the
/// workspace), the counts and the lease whose consumer hold the caller must
/// release after its last read of the workspace; or the refusal (no lease).
/// </summary>
/// <param name="Swept">The save's sweep of <c>convert/</c>, once it ran: what it removed and what it kept (reported by the capture, on a refusal too).</param>
/// <param name="Cleanup">A refused save's own workspace: its cleanup's outcome once settled; null when there was none, or it is still held.</param>
/// <param name="StillHeld">A refused save's own workspace is still held (a Penumbra conversion still running): kept, cleaned when it ends.</param>
/// <param name="KeptUntilExit">A refused save's own lease was detached at unload: its files are kept until the game exits.</param>
/// <param name="Skipped">Each texture kept as it is, with its group and reason (a decided save only; empty on a refusal).</param>
/// <param name="OtherFiles">The stored files that are not textures, unchanged. <c>Kept</c> is these plus <c>Skipped</c>.</param>
public sealed record HumanBc7Result(HumanCataloguePlan? Plan, string? Refusal, int Converted, int Kept, HumanBc7Lease? Lease,
    HumanBc7SweepResult? Swept = null, HumanBc7CleanupOutcome? Cleanup = null, bool StillHeld = false, bool KeptUntilExit = false,
    IReadOnlyList<HumanBc7Skip>? Skipped = null, int OtherFiles = 0)
{
    public int SkippedOf(HumanBc7SkipKind kind) => Skipped?.Count(skip => skip.Kind == kind) ?? 0;

    public override string ToString() => Refusal is null ? $"BC7: {Converted} converted, {Kept} kept" : "BC7 refused";
}

/// <summary>
/// Prepare a BC7 save in a private workspace. Determine which files qualify,
/// acquire the lease, create the workspace, then convert
/// one file at a time, validates each output, and re-hashes every converted
/// original before anything is imported. The returned lease's consumer hold
/// is the caller's: it is released only when the save no longer reads the
/// workspace (after the entry write, or after a refusal and its unwind).
/// </summary>
public static class HumanBc7Conversion
{
    /// <summary>The 512 MiB budget includes retained workspaces.</summary>
    public const long DefaultBudgetBytes = 512L * 1024 * 1024;

    public const string BusyRefusal = "a texture conversion is still finishing";

    public const string ReloadRefusal =
        "a texture conversion from before RSC was reloaded may still hold files; BC7 is available again after the game restarts";

    public const string StoppedRefusal = "the conversion was stopped";

    public const string FreeSpaceUnknown = "the free disk space could not be read; nothing was converted";

    private const int BufferBytes = 81920;

    /// <summary>The most per-texture detail lines a save reports; the rest are counted in one closing line.</summary>
    public const int MaximumDetailLines = 32;

    /// <summary>The compact result for the Saved looks panel: the converted and kept texture counts.</summary>
    public static string Compact(HumanBc7Result result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return $"BC7: {result.Converted} texture(s) converted, {result.Skipped?.Count ?? 0} kept";
    }

    /// <summary>
    /// Summarize each BC7 save in one line with the converted count, the kept textures by group, and the other files. The
    /// groups answer "why was nothing converted" without a per-file list (<see cref="Details"/> has that).
    /// </summary>
    public static string Summary(HumanBc7Result result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var kept = result.Skipped?.Count ?? 0;
        return $"BC7: {result.Converted} texture(s) converted; {kept} texture(s) kept as they are " +
            $"({result.SkippedOf(HumanBc7SkipKind.AlreadyCompressed)} already compressed, {result.SkippedOf(HumanBc7SkipKind.Unsupported)} unsupported " +
            $"format or use, {result.SkippedOf(HumanBc7SkipKind.Invalid)} invalid, {result.SkippedOf(HumanBc7SkipKind.ResourceBound)} over a resource bound); " +
            $"{result.OtherFiles} other file(s) unchanged";
    }

    /// <summary>
    /// Each kept texture's own reason (the game path's file name only, never a local path), at most
    /// <see cref="MaximumDetailLines"/>, then one line counting the rest. Ordered by name, then reason.
    /// </summary>
    public static IReadOnlyList<string> Details(HumanBc7Result result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var skipped = (result.Skipped ?? []).OrderBy(skip => skip.Name, StringComparer.Ordinal).ThenBy(skip => skip.Reason, StringComparer.Ordinal).ToList();
        var lines = skipped.Take(MaximumDetailLines).Select(skip => $"BC7 kept {skip.Name}: {skip.Reason}").ToList();
        if (skipped.Count > MaximumDetailLines)
            lines.Add($"BC7 kept {skipped.Count - MaximumDetailLines} more texture(s), not listed");
        return lines;
    }

    /// <summary>
    /// The budget refusal, with what is kept. A workspace still in use is released when its conversion ends (or, if kept
    /// at an unload, when the game exits); one not proven RSC's own is never deleted automatically.
    /// </summary>
    public static string FullRefusal(long keptBytes, long budgetBytes) =>
        $"the conversion workspace's budget ({budgetBytes} bytes) does not fit the next texture: {keptBytes} byte(s) are in the saved looks " +
        "folder's convert folder: this save's converted textures so far, and any workspace kept there (still in use, or not proven RSC's own " +
        "and never deleted automatically)";

    private static long? FreeSpace(HumanBc7Context context, string folder)
    {
        if (context.FreeBytes is not { } read)
            return null;
        try
        {
            return read(folder);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>The start of every BC7 workspace report line (path-free), which a refused save's caller shows.</summary>
    public const string WorkspaceLinePrefix = "BC7 workspace: ";

    /// <summary>The lines a BC7 save reports beside its outcome (counts and bytes only, never a path).</summary>
    public static IEnumerable<string> Report(HumanBc7Result result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Swept is { } swept && (swept.Held + swept.Unproven + swept.Failed > 0 || !swept.Measured))
            yield return $"BC7 workspace: {swept.Held} still in use, {swept.Unproven} not proven RSC's own, {swept.Failed} not fully removed; " +
                $"{(swept.Measured ? "" : "at least ")}{swept.KeptBytes} byte(s) kept in the saved looks folder's convert folder";
        if (result.KeptUntilExit)
            yield return "BC7 workspace: this save's own files are kept until the game exits (RSC was unloaded during the conversion)";
        else if (result.StillHeld)
            yield return "BC7 workspace: this save's own files are kept until Penumbra's running conversion ends, then removed";
        else if (result.Cleanup is { } cleanup && OwnCleanupLine(cleanup) is { } line)
            yield return line;
    }

    /// <summary>
    /// A save's own cleanup, when it did not remove everything; null when it did. Only a held or failed cleanup is tried
    /// again; an unproven workspace is never deleted automatically.
    /// </summary>
    public static string? OwnCleanupLine(HumanBc7CleanupOutcome outcome) => outcome switch
    {
        HumanBc7CleanupOutcome.Held => "BC7 workspace: this save's own files are still in use; they are kept and counted, and a later BC7 save removes them once released",
        HumanBc7CleanupOutcome.Failed => "BC7 workspace: this save's own files could not all be removed; they are kept and counted, and the next BC7 save tries again",
        HumanBc7CleanupOutcome.Unproven => "BC7 workspace: this save's own files could not be proven RSC's own; they are kept and counted, and never deleted automatically",
        _ => null,
    };

    /// <summary>
    /// Converts <paramref name="plan"/>'s eligible textures. With nothing
    /// eligible, the plan is returned unchanged with no lease and no converter
    /// call (a normal skip). Any failure after that refuses: a file is
    /// never silently kept unconverted.
    /// </summary>
    public static async Task<HumanBc7Result> ConvertAsync(HumanCataloguePlan plan, HumanBc7Context context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(context);
        var attempt = new Attempt();
        var result = await ConvertCoreAsync(plan, context, attempt, cancellationToken).ConfigureAwait(false);
        // Report only this workspace after releasing the save. Cleanup may have finished, or Penumbra may
        // still be writing the texture and holding the workspace.
        if (result.Refusal is not null && attempt.Lease is { } lease)
            result = lease.IsSettled ? result with { Cleanup = lease.Outcome }
                : lease.IsDetached ? result with { KeptUntilExit = true }
                : result with { StillHeld = true };
        return result;
    }

    /// <summary>The lease a conversion created, for the report after its consumer hold was released.</summary>
    private sealed class Attempt
    {
        public HumanBc7Lease? Lease { get; set; }
    }

    private static async Task<HumanBc7Result> ConvertCoreAsync(HumanCataloguePlan plan, HumanBc7Context context, Attempt attempt,
        CancellationToken cancellationToken)
    {
        // A refusal carries no lease: the refused save reads nothing more, so its consumer hold is released below. It carries
        // the sweep's findings once the sweep ran.
        HumanBc7SweepResult? swept = null;
        HumanBc7Result Refuse(string refusal) => new(null, refusal, 0, 0, null, swept);

        // Check each stored file's uses (every game path that maps it), then its own header. A kept texture is
        // never a refusal: it keeps its group and reason.
        var uses = HumanBc7Eligibility.TextureUses(plan.Paths);
        var candidates = new List<(AppearanceBlobRef Blob, string Source, HumanTexHeader Header, string Name)>();
        var skipped = new List<HumanBc7Skip>();
        var otherFiles = 0;
        foreach (var (blob, source) in plan.Files)
        {
            if (!uses.TryGetValue(blob.Hash, out var use))
            {
                otherFiles++;
                continue;
            }
            if (ReadHeader(source, out var length) is not { } header || length != blob.Size)
            {
                skipped.Add(new HumanBc7Skip(use.Name, HumanBc7SkipKind.Invalid, "its header could not be read, or its length is not the captured file's"));
                continue;
            }
            var kept = HumanTexFile.Classify(header, length);
            // An already compressed texture says so, whatever its use; otherwise a conflicting use comes before the layout.
            if (kept is { Kind: HumanBc7SkipKind.AlreadyCompressed } compressed)
                skipped.Add(new HumanBc7Skip(use.Name, compressed.Kind, compressed.Reason));
            else if (use.UseProblem is { } problem)
                skipped.Add(new HumanBc7Skip(use.Name, HumanBc7SkipKind.Unsupported, problem));
            else if (kept is { } other)
                skipped.Add(new HumanBc7Skip(use.Name, other.Kind, other.Reason));
            else
                candidates.Add((blob, source, header, use.Name));
        }
        var notConverted = plan.Files.Count - candidates.Count;
        if (candidates.Count == 0)
            return new HumanBc7Result(plan, null, 0, notConverted, null, Skipped: skipped, OtherFiles: otherFiles);

        // A required conversion that cannot run refuses the save.
        if (context.Converter.Unavailable() is { } unavailable)
            return Refuse(unavailable);
        // A lease detached at an earlier unload of this game process may still be written by Penumbra, on any root.
        if (HumanBc7Gate.DetachedInThisProcess)
            return Refuse(ReloadRefusal);
        if (!HumanBc7Gate.TryReserve())
            return Refuse(BusyRefusal);
        HumanBc7Lease? lease = null;
        var attached = false;
        var handedOver = false;
        try
        {
            context.ConstructionStep?.Invoke(HumanBc7ConstructionStep.Reserved);
            var convertFolder = HumanBc7Workspaces.Folder(context.CatalogueRoot);
            if (StorageFiles.LinkInPath(context.CatalogueRoot) || !StorageFiles.IsPlainFolder(context.CatalogueRoot))
                return Refuse("the saved looks folder is not a plain folder");
            Directory.CreateDirectory(convertFolder);
            // The sweep first: settled workspaces go, and a lease this game process kept from an earlier load refuses BC7.
            // Sweep on the first eligible BC7 save. Until then, leftover files count toward the workspace budget.
            // When a lease settles, it cleans up only its own workspace.
            swept = HumanBc7Workspaces.Sweep(convertFolder, context.CatalogueId, context.Process);
            if (swept.HeldByThisProcess)
                return Refuse(ReloadRefusal);

            lease = CreateLease(convertFolder, context);
            if (lease is null)
                return Refuse("the conversion workspace could not be created");
            attempt.Lease = lease;
            context.ConstructionStep?.Invoke(HumanBc7ConstructionStep.BeforeAttach);
            HumanBc7Gate.Attach(lease);
            attached = true;
            context.OnWorkspaceAttached?.Invoke(lease);

            var converted = new Dictionary<ContentHash, (AppearanceBlobRef Blob, string Output)>();
            for (var index = 0; index < candidates.Count; index++)
            {
                // Cancel stops before the next file; so does an unload that began before the lease was attached (no copy,
                // no conversion: the lease settles once this save releases it).
                cancellationToken.ThrowIfCancellationRequested();
                if (lease.NativeStopped)
                    return Refuse(StoppedRefusal);
                var (blob, source, header, name) = candidates[index];
                context.Progress?.Report(new HumanBc7Progress(name, index, candidates.Count));
                // Note 4: the budget and free space, before the next copy and output are written (kept workspaces included).
                // Admission fails closed. An incomplete measurement, or an unknown free
                // space, refuses before the next copy; nothing kept there is changed to make room.
                // This texture's own output bound (an output that passes validation is never longer), not the cap's.
                var needed = blob.Size + HumanTexFile.OutputBytesBound(header.Width, header.Height);
                var measured = HumanBc7Workspaces.Measure(convertFolder);
                if (measured.Problem is { } incomplete)
                    return Refuse($"the conversion workspace could not be measured in full ({incomplete}); nothing was converted and nothing there was changed");
                if (measured.Bytes + needed > context.BudgetBytes)
                    return Refuse(FullRefusal(measured.Bytes, context.BudgetBytes));
                if (FreeSpace(context, convertFolder) is not { } free)
                    return Refuse(FreeSpaceUnknown);
                if (free < needed)
                    return Refuse("there is not enough free disk space for the conversion");

                var input = HumanBc7Workspaces.InputPath(lease.Workspace, index);
                var output = HumanBc7Workspaces.OutputPath(lease.Workspace, index);
                if (!await CopyVerifiedAsync(source, input, blob, cancellationToken).ConfigureAwait(false))
                    return Refuse("a mod file changed during the capture");

                // Note 1: the native writer's hold is taken before the converter is invoked.
                if (lease.TryAddNative() is not { } native)
                    return Refuse(StoppedRefusal);
                Task task;
                try
                {
                    task = context.Converter.Start(input, output) ?? Task.FromException(new InvalidOperationException("no task"));
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // A synchronous throw: nothing is running, so the native hold ends now.
                    native.Dispose();
                    return Refuse($"Penumbra could not convert a texture ({exception.GetType().Name})");
                }
                // The hold ends when the task ends, however it ends. Exactly once (the holder releases once). An already-completed
                // task releases it here; otherwise on the thread pool, so a settlement's file work never runs on the thread that
                // completed Penumbra's task (it may be the framework thread).
                if (task.IsCompleted)
                    native.Dispose();
                else
                    _ = task.ContinueWith(static (_, state) => ((IDisposable)state!).Dispose(), native, CancellationToken.None,
                        TaskContinuationOptions.None, TaskScheduler.Default);
                try
                {
                    await task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    return Refuse($"Penumbra could not convert a texture ({exception.GetType().Name})");
                }

                // Validation reads the output while the consumer still holds the lease.
                if (ReadHeader(output, out var outputLength) is not { } outputHeader)
                    return Refuse("Penumbra's converted texture could not be read");
                if (HumanTexFile.OutputProblem(header, outputHeader, outputLength) is { } problem)
                    return Refuse($"Penumbra's converted texture is not valid: {problem}");
                if (outputLength > AppearanceLimits.MaximumBlobBytes)
                    return Refuse("Penumbra's converted texture is too large");
                var hashed = await HashAsync(output, cancellationToken).ConfigureAwait(false);
                if (hashed is null || hashed.Size != outputLength)
                    return Refuse("Penumbra's converted texture could not be read");
                converted[blob.Hash] = (hashed, output);
                // This copy is never read again (step 4 re-hashes the originals, not the copies), and Penumbra's task has
                // ended. Removing it now leaves the workspace holding only the outputs the import reads, so the next texture's
                // admission is not charged for finished inputs. A copy that cannot be removed stays, and is measured and counted.
                TryDelete(input);
                context.Progress?.Report(new HumanBc7Progress(name, index + 1, candidates.Count));
            }

            // Step 4: every converted original is re-hashed before any import.
            foreach (var (blob, source, _, _) in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var again = await HashAsync(source, cancellationToken).ConfigureAwait(false);
                if (again is null || again != blob)
                    return Refuse("a mod file changed during the capture");
            }
            handedOver = true;
            return new HumanBc7Result(Converted(plan, converted), null, converted.Count, notConverted, lease, swept, Skipped: skipped, OtherFiles: otherFiles);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Refuse($"the conversion workspace could not be used ({exception.GetType().Name})");
        }
        finally
        {
            // A save that ends before it has a lease frees the reservation; one with a lease frees it when the lease is settled.
            if (lease is null)
                HumanBc7Gate.Free(null);
            // A refusal, a cancellation or a failure here: nothing reads the workspace any more, so the consumer's hold ends.
            // A running native writer keeps the lease until its task ends. On success the caller releases it after the entry write.
            else
            {
                if (!handedOver)
                    lease.Consumer.Dispose();
                // A lease created but never attached (an exception before Attach): its settlement cannot end the reservation,
                // so the reservation ends here, after the lease has been released.
                if (!attached)
                    HumanBc7Gate.Free(null);
            }
        }
    }

    /// <summary>
    /// "Publication order": the lock created new and shared, its ownership
    /// record written and flushed, then the workspace folder (which must not
    /// exist), then <c>owner.json</c> (Converting). Null on any failure; what
    /// was created is left to the sweep.
    /// </summary>
    private static HumanBc7Lease? CreateLease(string convertFolder, HumanBc7Context context)
    {
        var id = StorageFiles.NewId();
        var hold = FileStorageLocks.TryCreateNewShared(HumanBc7Workspaces.LockPath(convertFolder, id));
        if (hold is null)
            return null;
        var ownership = new HumanBc7Ownership(HumanBc7Ownership.CurrentFormat, id, context.CatalogueId, context.Process.Id,
            context.Process.StartTicksUtc);
        StorageSessionUse? use = null;
        try
        {
            if (!HumanBc7Workspaces.WriteOwnership(hold, ownership))
            {
                hold.Dispose();
                return null;
            }
            if (context.Session is { } session)
            {
                // The lease's own use: it keeps the captured root's session (and its root hold) until the lease is settled.
                use = session.TryUse();
                if (use is null)
                {
                    hold.Dispose();
                    return null;
                }
            }
            var workspace = HumanBc7Workspaces.WorkspacePath(convertFolder, id);
            if (Directory.Exists(workspace) || File.Exists(workspace))
            {
                use?.Dispose();
                hold.Dispose();
                return null;
            }
            context.ConstructionStep?.Invoke(HumanBc7ConstructionStep.WorkspaceCreating);
            Directory.CreateDirectory(workspace);
            HumanBc7Workspaces.WriteOwnerState(workspace, new HumanBc7OwnerState(HumanBc7OwnerState.CurrentFormat, id, context.CatalogueId,
                context.Process.Id, context.Process.StartTicksUtc, HumanBc7OwnerState.Converting));
            return new HumanBc7Lease(hold, use, convertFolder, ownership, context.Detacher, settled => HumanBc7Gate.Free(settled), context.SettleStep);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            use?.Dispose();
            hold.Dispose();
            return null;
        }
    }

    /// <summary>The plan with each converted file's game paths pointing at its converted blob, read from the workspace.</summary>
    private static HumanCataloguePlan Converted(HumanCataloguePlan plan, IReadOnlyDictionary<ContentHash, (AppearanceBlobRef Blob, string Output)> converted)
    {
        var paths = plan.Paths.Select(path => path.Blob is { } text && ContentHash.TryParse(text, out var hash) && converted.TryGetValue(hash, out var to)
            ? path with { Blob = to.Blob.Hash.Value }
            : path).ToList();
        var files = plan.Files.Select(file => converted.TryGetValue(file.Blob.Hash, out var to) ? (Blob: to.Blob, Source: to.Output) : file)
            .DistinctBy(file => file.Blob.Hash).OrderBy(file => file.Blob.Hash.Value, StringComparer.Ordinal).ToList();
        var counts = plan.Counts with { Files = files.Count, Bytes = files.Sum(file => file.Blob.Size) };
        return plan with { Paths = paths, Files = files, Counts = counts };
    }

    /// <summary>Deletes this save's own finished input copy, best effort: a failure leaves it to the lease's cleanup.</summary>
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

    /// <summary>The header of <paramref name="file"/> and its length, or null when it cannot be read.</summary>
    private static HumanTexHeader? ReadHeader(string file, out long length)
    {
        length = 0;
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || StorageFiles.IsLink(info))
                return null;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            length = stream.Length;
            var header = new byte[HumanTexFile.HeaderBytes];
            if (length < header.Length)
                return null;
            stream.ReadExactly(header);
            return HumanTexFile.ReadHeader(header);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Copies <paramref name="source"/> to the new file <paramref name="target"/>, hashing as it goes; false when the copy is not <paramref name="expected"/>.</summary>
    private static async Task<bool> CopyVerifiedAsync(string source, string target, AppearanceBlobRef expected, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferBytes, FileOptions.Asynchronous);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > expected.Size)
                    return false;
                sha.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            return total == expected.Size &&
                ContentHash.TryParse(Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), out var hash) && hash == expected.Hash;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The file's content hash and size, or null when it cannot be read (or is empty, or over the limit).</summary>
    private static async Task<AppearanceBlobRef?> HashAsync(string file, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, BufferBytes), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > AppearanceLimits.MaximumBlobBytes)
                    return null;
                sha.AppendData(buffer, 0, read);
            }
            if (total == 0 || !ContentHash.TryParse(Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), out var hash))
                return null;
            return new AppearanceBlobRef(hash, total);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
