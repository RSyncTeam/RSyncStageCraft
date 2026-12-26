using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// The stages of Upload and of Upload &amp; Publish. Ready
/// is never a stage: it is only the outcome
/// <see cref="HumanLookUploadPublishStatus.Ready"/>, shown by the existing line.
/// </summary>
public enum HumanLookUploadStage
{
    /// <summary>The package is built and its files written or held.</summary>
    PreparingPackage,
    /// <summary>The first commit request, which also learns which files are missing.</summary>
    CheckingServer,
    /// <summary>Missing files are prepared and sent, one at a time.</summary>
    UploadingFiles,
    /// <summary>The final commit request.</summary>
    Finishing,
    /// <summary>A confirmed upload; the catalogue is read to confirm the bundle is the account's own.</summary>
    CheckingOwnership,
    Publishing,
    /// <summary>Published (or already published); the list is reloaded and the look chosen.</summary>
    Refreshing,
}

/// <summary>
/// One stage of an upload run, as shown under the Upload &amp; Publish
/// button. <see cref="Missing"/> is the number of files the server named
/// missing (-1 before it is known) of <see cref="Total"/> files in the
/// bundle. <see cref="File"/> is the current file's own progress during U3.
/// </summary>
public sealed record HumanLookUploadProgress(
    HumanLookUploadStage Stage, int Total = 0, int Missing = -1, AppearanceUploadProgress? File = null, bool AlreadyPublished = false)
{
    public long? EstimatedNewBytes { get; init; }
    /// <summary>The current file's own fraction during U3 (wire bytes of its envelope), or null.</summary>
    public double? FileFraction => Stage == HumanLookUploadStage.UploadingFiles &&
        File is { Stage: AppearanceUploadFileStage.Sending or AppearanceUploadFileStage.WaitingForServer, TotalBytes: { } total } file && total > 0
            ? Math.Clamp((double)file.SentBytes / total, 0, 1)
            : null;

    /// <summary>The stage line. No stage says Ready; U3 at 100 % is still U3.</summary>
    public string Text => Stage switch
    {
        HumanLookUploadStage.PreparingPackage => "Preparing the look's files…",
        HumanLookUploadStage.CheckingServer => "Checking which files the server needs…",
        HumanLookUploadStage.UploadingFiles => UploadingText(),
        HumanLookUploadStage.Finishing => "Finishing the upload (waiting for the server)…",
        HumanLookUploadStage.CheckingOwnership => "Uploaded. Checking it is your own…",
        HumanLookUploadStage.Publishing => "Publishing to the group…",
        HumanLookUploadStage.Refreshing => AlreadyPublished
            ? "Already published. Refreshing the list for Actors…"
            : "Published. Refreshing the list for Actors…",
        _ => string.Empty,
    };

    private string UploadingText()
    {
        var already = Missing >= 0 && Total > Missing ? $" ({Total - Missing} file(s) were already on the server)" : string.Empty;
        if (File is not { } file)
            return $"Uploading {Math.Max(Missing, 0)} file(s)…{already}";
        var of = $"file {file.FileIndex} of {file.FileCount}";
        return file.Stage switch
        {
            AppearanceUploadFileStage.WaitingToPrepare => $"Waiting to prepare {of}…{already}",
            AppearanceUploadFileStage.Preparing => $"Preparing {of}…{already}",
            AppearanceUploadFileStage.WaitingForServer => $"Uploaded {of}; waiting for the server…{already}",
            _ => FileFraction is { } fraction
                ? $"Uploading {of} ({(int)Math.Floor(fraction * 100)} %){already}"
                : $"Uploading {of}…{already}",
        };
    }
}

/// <summary>What the Upload &amp; Publish line shows: the running stage, else the last outcome line.</summary>
public sealed record HumanUploadState(HumanLookUploadProgress? Stage, string? Last, object? Run);

/// <summary>
/// The upload run's stage and its outcome, published as one immutable
/// record (any thread). <see cref="Begin"/> starts a run at U1 and returns
/// that run's sink; <see cref="End"/> clears the stage and sets the outcome in
/// one write, so no read sees a finished stage beside a new outcome, or the
/// reverse. A sink of an ended or replaced run writes nothing.
/// </summary>
public sealed class HumanUploadView
{
    private HumanUploadState state = new(null, null, null);

    public HumanUploadState Current => Volatile.Read(ref state);

    /// <summary>The last outcome line (the existing "Last upload:" text), or null.</summary>
    public string? Last => Current.Last;

    public Action<HumanLookUploadProgress> Begin()
    {
        var run = new object();
        var before = Volatile.Read(ref state);
        Volatile.Write(ref state, new HumanUploadState(new HumanLookUploadProgress(HumanLookUploadStage.PreparingPackage), before.Last, run));
        return progress => Report(run, progress);
    }

    public void End(string line) => Volatile.Write(ref state, new HumanUploadState(null, line, null));

    private void Report(object run, HumanLookUploadProgress progress)
    {
        var current = Volatile.Read(ref state);
        if (!ReferenceEquals(current.Run, run))
            return;
        // One compare-and-swap: a concurrent End wins, and this report is dropped.
        Interlocked.CompareExchange(ref state, current with { Stage = progress }, current);
    }
}
