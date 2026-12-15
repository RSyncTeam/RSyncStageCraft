using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// One human's download, as published in the host's snapshot. Only the
/// current file's whole percent and the received size in tenths of a MiB are
/// kept, so a tick does not republish the snapshot for every chunk; raw counts
/// stay in the pipeline. <see cref="FilePercent"/> is null when the server
/// declared no length for the current file.
/// </summary>
public sealed record HumanDownloadStatus(
    AppearanceDownloadStage Stage, int FileIndex, int FileCount, int Finished, int Cached, int? FilePercent, long ReceivedTenthsMiB)
{
    public static HumanDownloadStatus Of(AppearanceDownloadProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        int? percent = progress.TotalBytes is { } total && total > 0
            ? (int)Math.Clamp(progress.ReceivedBytes * 100 / total, 0, 100)
            : null;
        return new(progress.Stage, progress.FileIndex, progress.FileCount, progress.Finished, progress.Cached, percent,
            Math.Max(progress.ReceivedBytes, 0) * 10 / (1024 * 1024));
    }

    /// <summary>
    /// The Download bar's value in [0, 1], or null while there is no reliable
    /// total (before the manifest is read). Files finished, plus the current
    /// file's part only while it downloads with a declared length, and the
    /// whole file once received and being verified (the bar never drops back).
    /// It measures the download only: checking a cached file and preparing add nothing.
    /// </summary>
    public double? Fraction
    {
        get
        {
            if (FileCount <= 0)
                return null;
            var part = Stage == AppearanceDownloadStage.Verifying ? 1
                : Stage == AppearanceDownloadStage.Downloading && FilePercent is { } percent ? percent / 100.0 : 0;
            return Math.Clamp((Math.Min(Finished, FileCount) + part) / FileCount, 0, 1);
        }
    }

    /// <summary>The bar's label: the download only, never Ready or done.</summary>
    public string BarLabel
    {
        get
        {
            var cached = Cached > 0 ? $", {Cached} cached" : string.Empty;
            if (Stage == AppearanceDownloadStage.Done)
                return $"Downloaded {FileCount} of {FileCount} files{cached}";
            var received = Stage == AppearanceDownloadStage.Downloading && FilePercent is null
                ? $", {ReceivedTenthsMiB / 10}.{ReceivedTenthsMiB % 10} MiB received"
                : string.Empty;
            return $"Download: file {Math.Max(FileIndex, 1)} of {FileCount}{cached}{received}";
        }
    }

    public string Short => Stage switch
    {
        AppearanceDownloadStage.ReadingManifest => "preparing",
        AppearanceDownloadStage.Checking => Finished > 0 && Finished == Cached ? $"cached, checking {FileIndex}/{FileCount}" : $"checking {FileIndex}/{FileCount}",
        AppearanceDownloadStage.Downloading => $"downloading {FileIndex}/{FileCount}",
        AppearanceDownloadStage.Verifying => $"checking {FileIndex}/{FileCount}",
        _ => "preparing",
    };

    /// <summary>The full stage line (the heading and Object controls).</summary>
    public string Full
    {
        get
        {
            var cached = Cached > 0 ? $"; {Cached} file(s) already cached" : string.Empty;
            return Stage switch
            {
                AppearanceDownloadStage.ReadingManifest => "Fetching the look's file list (nothing is drawn yet).",
                AppearanceDownloadStage.Checking => $"Checking file {FileIndex} of {FileCount}{cached}.",
                AppearanceDownloadStage.Downloading => FilePercent is { } percent
                    ? $"Downloading the look: file {FileIndex} of {FileCount} ({percent} % of this file){cached}."
                    : $"Downloading the look: file {FileIndex} of {FileCount}{cached}.",
                AppearanceDownloadStage.Verifying => $"Checking file {FileIndex} of {FileCount}{cached}.",
                _ => Cached == FileCount && FileCount > 0
                    ? $"All {FileCount} files were already cached. Checking the look and preparing it (nothing is drawn yet)."
                    : "Checking the look and preparing it (nothing is drawn yet).",
            };
        }
    }
}

public enum HumanQueueKind
{
    /// <summary>Not admitted: the planner listed it waiting for an actor place.</summary>
    Place,
    /// <summary>Admitted, its place held: waiting for one of the preparation slots.</summary>
    Slot,
}

/// <summary>A waiting human's position, 1-based, among <see cref="Count"/> in its queue, from the host's own admission state.</summary>
public readonly record struct HumanQueuePosition(HumanQueueKind Kind, int Position, int Count);
