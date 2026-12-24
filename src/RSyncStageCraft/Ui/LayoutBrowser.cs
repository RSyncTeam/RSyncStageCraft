using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Ui;

internal sealed partial class StorageFolderPicker
{
    internal Func<bool>? StorageGuard { private get; set; }
    internal Func<bool>? WriteGuard { get; private set; }
    internal LayoutWriteTicket? Replacement { get; private set; }
    internal string? Collision { get; private set; }
    internal string? Details { get; private set; }
    internal string? CopyName { get; private set; }
    internal bool Checking => pending != null;
    internal bool CanReplace => reviewed?.Replacing == true;
    private LayoutWriteTicket? reviewed;
    private sealed record Review(string? Details = null, LayoutWriteTicket? Ticket = null, string? Copy = null);
    private Task<Review>? pending;
    private CancellationTokenSource? cancel;
    private Task<Dictionary<string, DateTime>>? dates;
    private Dictionary<string, DateTime>? modified;
    private static readonly SemaphoreSlim Readers = new(1);

    internal string? DateOf(string path) => modified != null && modified.TryGetValue(path, out var utc)
        ? utc.ToLocalTime().ToString("g") : null;
    internal bool WaitingForDates => Sort.ByDate && dates != null;

    private void ResetReview()
    {
        cancel?.Cancel();
        cancel?.Dispose();
        cancel = null;
        pending = null;
        Collision = CopyName = Details = null;
        reviewed = null;
    }

    private void ReadDates(string[] files)
    {
        dates = null;
        modified = null;
        if (files.Length == 0) return;
        var token = (directoryRead = new()).Token;
        dates = Task.Run(async () =>
        {
            await Readers.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var result = new Dictionary<string, DateTime>();
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.Exists && !StorageFiles.IsLink(info))
                            result[file] = info.LastWriteTimeUtc;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                return result;
            }
            finally { Readers.Release(); }
        }, token);
    }

    private CancellationTokenSource? directoryRead;
    private void CancelListing()
    {
        directoryRead?.Cancel();
        directoryRead?.Dispose();
        directoryRead = null;
        dates = null;
        modified = null;
        ResetReview();
    }

    private bool Permitted(string path)
    {
        var current = Path.GetDirectoryName(path);
        return ProtectedPath != null && StorageGuard?.Invoke() != false &&
            ((!string.Equals(current, initialSceneFolder, StringComparison.OrdinalIgnoreCase) && !ProtectedPath(path)) ||
             string.Equals(current, sceneFolder?.Invoke(), StringComparison.OrdinalIgnoreCase));
    }

    private void Inspect(string path, bool collision)
    {
        ResetReview();
        if (!Permitted(path)) return;
        if (collision) Collision = path;
        var token = (cancel = new()).Token;
        pending = Task.Run(async () =>
        {
            await Readers.WaitAsync(token).ConfigureAwait(false);
            string? copy = null;
            try
            {
                if (collision)
                {
                    copy = StorageFolderSource.AvailableCopy(path, token);
                    return new Review(Ticket: new LayoutWriteTicket(path, true), Copy: copy);
                }
                var items = SharedLayout.Read(path).Original.Objects;
                var lights = items.Count(item => item is LightCreatePayload);
                return new Review($"Furnishings: {items.Count - lights} · Lights: {lights}");
            }
            catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException)
            {
                return new Review(collision ? "Only writable RSC layouts can be replaced." :
                    "Cannot read layout details. Check the file and format.", Copy: copy);
            }
            finally { Readers.Release(); }
        }, token);
    }

    private void PollLayout()
    {
        if (dates is { IsCompleted: true } done)
        {
            if (done.IsCompletedSuccessfully) modified = done.Result;
            else _ = done.Exception;
            dates = null;
            if (Sort.ByDate) visible = null;
        }
        if (pending is not { IsCompleted: true } task) return;
        pending = null;
        if (!task.IsCompletedSuccessfully)
        {
            _ = task.Exception;
            Details = "Could not check this layout.";
            return;
        }
        (Details, reviewed, CopyName) = (task.Result.Details, task.Result.Ticket, task.Result.Copy);
    }

    private void CompleteChoice(string path, LayoutWriteTicket? ticket)
    {
        if (!Permitted(path))
        {
            ResetReview();
            ListError = "Storage changed. Choose the destination again.";
            return;
        }
        EndOpen();
        Replacement = ticket;
        WriteGuard = StorageGuard;
        ChosenFile = path;
    }

    private void AddLayoutShortcuts(string? scene)
    {
        var places = new List<(string Label, string Target)>();
        if (scene != null) places.Add(("Scene", scene));
        if (source is StorageFolderSource real && real.Downloads() is { } local && ProtectedPath?.Invoke(local) == false)
            places.Add(("Downloads", local));
        Shortcuts = places.Concat(Shortcuts).ToArray();
    }
}

internal sealed partial class StorageFolderSource
{
    internal string? Downloads()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            const string folders = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";
            const string downloads = "{374DE290-123F-4565-9164-39C4925E467B}";
            return Microsoft.Win32.Registry.GetValue(folders, downloads, null) is string path &&
                StorageDestination.Normalize(path, out _) is { } local && Exists(local) ? local : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    internal static string? AvailableCopy(string path, CancellationToken token)
    {
        var folder = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        for (int i = 1; i <= StorageFolderPicker.MaximumFolders; ++i)
        {
            token.ThrowIfCancellationRequested();
            var name = $"{stem} ({i}).json";
            var next = Path.Combine(folder, name);
            if (!File.Exists(next) && !Directory.Exists(next)) return name;
        }
        return null;
    }

}
