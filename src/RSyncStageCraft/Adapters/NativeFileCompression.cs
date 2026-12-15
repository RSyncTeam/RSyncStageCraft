using Microsoft.Win32.SafeHandles;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Adapters;

/// <summary>
/// <see cref="IFileCompression"/> on Windows, through <see cref="StorageNative"/>
/// (where every P/Invoke is declared). LZNT1 only; no WOF. Timestamps and
/// reads go through .NET's handle overloads on the pass's one handle.
/// </summary>
internal sealed class NativeFileCompression : IFileCompression
{
    private const int ErrorSharingViolation = 32;
    private const int ErrorDiskFull = 112;

    public string? VolumeRefusal(string folder) => StorageNative.VolumeSupportsCompression(folder) switch
    {
        true => null,
        false => "the drive does not support NTFS compression (or its clusters are larger than 4 KiB)",
        null => "the drive's compression support could not be read",
    };

    public bool? IsFolderCompressed(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return null;
            return (info.Attributes & FileAttributes.Compressed) != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public bool SetFolder(string folder, bool on)
    {
        try
        {
            using var handle = StorageNative.OpenFolder(folder);
            return !handle.IsInvalid && StorageNative.IsPlainFolder(handle) && StorageNative.SetCompression(handle, on);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    public CompressionOpen Open(string path, bool write, out ICompressionFile? file)
    {
        file = null;
        SafeFileHandle handle;
        try
        {
            handle = StorageNative.OpenFile(path, write);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return CompressionOpen.Failed;
        }
        if (handle.IsInvalid)
        {
            var error = StorageNative.LastError();
            handle.Dispose();
            return error == ErrorSharingViolation ? CompressionOpen.Busy : CompressionOpen.Failed;
        }
        if (!StorageNative.IsPlainFile(handle))
        {
            handle.Dispose();
            return CompressionOpen.NotPlain;
        }
        file = new PassFile(handle);
        return CompressionOpen.Opened;
    }

    public long? OnDiskBytes(string path) => StorageNative.OnDiskBytes(path);

    private sealed class PassFile(SafeFileHandle handle) : ICompressionFile
    {
        public bool? IsCompressed() => StorageNative.IsCompressed(handle);

        public CompressionCall Set(bool on)
        {
            if (StorageNative.SetCompression(handle, on))
                return CompressionCall.Done;
            return StorageNative.LastError() == ErrorDiskFull ? CompressionCall.DiskFull : CompressionCall.Failed;
        }

        public int Read(Span<byte> buffer, long offset) => RandomAccess.Read(handle, buffer, offset);

        public DateTime LastWriteTimeUtc
        {
            get => File.GetLastWriteTimeUtc(handle);
            set => File.SetLastWriteTimeUtc(handle, value);
        }

        public long? OnDiskBytes() => StorageNative.OnDiskBytes(handle);

        public void Dispose() => handle.Dispose();
    }
}
