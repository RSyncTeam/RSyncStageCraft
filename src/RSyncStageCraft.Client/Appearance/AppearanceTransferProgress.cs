namespace RSyncStageCraft.Core.Appearance;

/// <summary>Where one file of an upload is (after the server named it missing).</summary>
public enum AppearanceUploadFileStage
{
    /// <summary>Waiting for the encode gate (one encoding at a time).</summary>
    WaitingToPrepare,
    /// <summary>Being encoded to its envelope file (raw or Brotli).</summary>
    Preparing,
    /// <summary>Its envelope is being sent; <see cref="AppearanceUploadProgress.SentBytes"/> of <see cref="AppearanceUploadProgress.TotalBytes"/>.</summary>
    Sending,
    /// <summary>Its last byte was sent; the server's answer is awaited.</summary>
    WaitingForServer,
}

/// <summary>
/// One upload progress report. <see cref="FileIndex"/> is 1-based among
/// the <see cref="FileCount"/> files the server named missing. Bytes are the
/// envelope's wire bytes, measured only against that envelope's own length
/// (never against a raw size).
/// </summary>
public sealed record AppearanceUploadProgress(
    int FileIndex, int FileCount, AppearanceUploadFileStage Stage, long SentBytes = 0, long? TotalBytes = null);

public enum AppearanceDownloadStage
{
    /// <summary>The manifest is being read; the file count is not known yet.</summary>
    ReadingManifest,
    /// <summary>File <see cref="AppearanceDownloadProgress.FileIndex"/> is being checked against the cache (a cached file's verification).</summary>
    Checking,
    /// <summary>File <see cref="AppearanceDownloadProgress.FileIndex"/> is being received.</summary>
    Downloading,
    /// <summary>File <see cref="AppearanceDownloadProgress.FileIndex"/> was received; it is decoded and re-hashed.</summary>
    Verifying,
    /// <summary>Every file of the bundle is verified (downloaded or cached).</summary>
    Done,
}

/// <summary>
/// One download progress report. <see cref="FileCount"/> is the manifest's
/// exact file count (0 before the manifest is read). <see cref="Finished"/>
/// counts files verified so far, <see cref="Cached"/> those of them taken from
/// the cache. <see cref="ReceivedBytes"/> and <see cref="TotalBytes"/> are the
/// current file's wire bytes and its declared Content-Length (null when the
/// server declared none); they are never compared with a raw size.
/// </summary>
public sealed record AppearanceDownloadProgress(
    AppearanceDownloadStage Stage, int FileIndex, int FileCount, int Finished, int Cached, long ReceivedBytes = 0, long? TotalBytes = null)
{
    /// <summary>
    /// The download bar's value in [0, 1], or null while there is no reliable
    /// total (before the manifest). Files finished, plus the current file's
    /// fraction only while it is received with a declared length, and the
    /// whole file once it was received and is being verified (so the bar never
    /// drops back when verification starts). Checking a cached file adds nothing.
    /// </summary>
    public double? Fraction
    {
        get
        {
            if (FileCount <= 0)
                return Stage == AppearanceDownloadStage.Done ? 1 : null;
            double part = 0;
            if (Stage == AppearanceDownloadStage.Verifying)
                part = 1;
            else if (Stage == AppearanceDownloadStage.Downloading && TotalBytes is { } total && total > 0)
                part = Math.Clamp((double)ReceivedBytes / total, 0, 1);
            return Math.Clamp((Math.Min(Finished, FileCount) + part) / FileCount, 0, 1);
        }
    }
}

/// <summary>
/// The callback contract. A progress callback is synchronous and is
/// expected to do one volatile write; it is never awaited, and an exception
/// in it is swallowed so it never changes the transfer.
/// </summary>
public static class AppearanceProgress
{
    public static void Report<T>(Action<T>? sink, T value)
    {
        if (sink is null)
            return;
        try
        {
            sink(value);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Display only: a failing observer never changes the transfer.
        }
    }
}
