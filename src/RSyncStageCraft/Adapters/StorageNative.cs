using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Adapters;

/// <summary>
/// The plugin's one class of storage native calls (Windows only). Every
/// P/Invoke the storage work uses is declared here and nowhere else, each with
/// <c>SetLastError = true</c>; a test pins the list. No WOF function is declared.
/// </summary>
internal static partial class StorageNative
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint Delete = 0x00010000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint FileShareDelete = 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;
    private const uint FileAttributeCompressed = 0x800;

    private const int FileBasicInfoClass = 0;
    private const int FileDispositionInfoClass = 4;
    private const int FileCompressionInfoClass = 8;

    private const uint FsctlSetCompression = 0x9C040;
    private const ushort CompressionFormatNone = 0;
    private const ushort CompressionFormatDefault = 1;
    private const uint FileFileCompression = 0x10;
    private const uint InvalidFileSize = 0xFFFFFFFF;

    /// <summary>The production journal cleanup: the process query and the guarded delete below.</summary>
    internal static HumanCatalogueJournalCleanup JournalCleanup { get; } = new(new Presence(), new GuardedDelete());

    /// <summary>
    /// Absent only when <c>OpenProcess</c> fails with
    /// <c>ERROR_INVALID_PARAMETER</c> (no such process id), read immediately
    /// after the call. A successful open (even of an exited process object)
    /// and access denied are Present. An id of 0 or below is Unknown and never
    /// queried (<c>OpenProcess(0)</c> also fails with that error). Anything else is Unknown.
    /// </summary>
    internal static ProcessPresence QueryProcess(int processId)
    {
        if (processId <= 0)
            return ProcessPresence.Unknown;
        try
        {
            var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
            var error = Marshal.GetLastPInvokeError();
            if (handle != IntPtr.Zero)
            {
                CloseHandle(handle);
                return ProcessPresence.Present;
            }
            return error switch
            {
                ErrorInvalidParameter => ProcessPresence.Absent,
                ErrorAccessDenied => ProcessPresence.Present,
                _ => ProcessPresence.Unknown,
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return ProcessPresence.Unknown;
        }
    }

    /// <summary>Test seam: the raw <c>OpenProcess</c> outcome for an id, without the id check (true: Absent).</summary>
    internal static bool RawAbsent(uint processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        var error = Marshal.GetLastPInvokeError();
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
            return false;
        }
        return error == ErrorInvalidParameter;
    }

    /// <summary>
    /// Opens <paramref name="file"/> for read and delete, sharing nothing
    /// and without following a reparse point, checks it is a plain file,
    /// re-reads it and compares with <paramref name="expected"/>; only then is
    /// it marked for deletion through that handle. Any failure keeps the file.
    /// </summary>
    internal static bool DeleteIfUnchanged(string file, byte[] expected)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        ArgumentNullException.ThrowIfNull(expected);
        try
        {
            using var handle = CreateFileW(file, GenericRead | Delete, 0, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid || !IsPlainFile(handle))
                return false;
            var buffer = new byte[expected.Length + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = RandomAccess.Read(handle, buffer.AsSpan(total), total);
                if (read == 0)
                    break;
                total += read;
            }
            if (total != expected.Length || !buffer.AsSpan(0, total).SequenceEqual(expected))
                return false;
            var disposition = new FileDispositionInfo { DeleteFile = 1 };
            return SetFileInformationByHandle(handle, FileDispositionInfoClass, ref disposition, (uint)Marshal.SizeOf<FileDispositionInfo>());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// The volume holding <paramref name="path"/> supports NTFS compression
    /// (the <c>FILE_FILE_COMPRESSION</c> flag) with clusters of at most 4 KiB.
    /// Null: the answer could not be read.
    /// </summary>
    internal static bool? VolumeSupportsCompression(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root))
                return null;
            if (!GetVolumeInformationW(root, null, 0, out _, out _, out var flags, null, 0))
                return null;
            if (!GetDiskFreeSpaceW(root, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
                return null;
            return (flags & FileFileCompression) != 0 && (ulong)sectorsPerCluster * bytesPerSector <= 4096;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a file for the pass with one handle: read and write, sharing
    /// nothing (verify only: read, sharing read), never following a reparse
    /// point. The caller checks <see cref="IsPlainFile"/> on it.
    /// </summary>
    internal static SafeFileHandle OpenFile(string path, bool write) =>
        CreateFileW(path, write ? GenericRead | GenericWrite : GenericRead, write ? 0 : FileShareRead, IntPtr.Zero, OpenExisting,
            FileFlagOpenReparsePoint, IntPtr.Zero);

    /// <summary>The Win32 error of the last call on this thread (for a sharing violation: 32).</summary>
    internal static int LastError() => Marshal.GetLastPInvokeError();

    /// <summary>A regular file, not a folder and not a reparse point, by its handle.</summary>
    internal static bool IsPlainFile(SafeFileHandle handle) =>
        BasicAttributes(handle) is { } attributes && (attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) == 0;

    /// <summary>The file's compressed attribute, by its handle; null if it could not be read.</summary>
    internal static bool? IsCompressed(SafeFileHandle handle) =>
        BasicAttributes(handle) is { } attributes ? (attributes & FileAttributeCompressed) != 0 : null;

    /// <summary>Sets or clears NTFS compression (LZNT1) through the handle. RSC never interrupts this call.</summary>
    internal static bool SetCompression(SafeFileHandle handle, bool on)
    {
        var format = on ? CompressionFormatDefault : CompressionFormatNone;
        return DeviceIoControl(handle, FsctlSetCompression, ref format, sizeof(ushort), IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    /// <summary>Bytes on disk, by the pass's own handle (<c>FileCompressionInfo</c>); null if unavailable.</summary>
    internal static long? OnDiskBytes(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, FileCompressionInfoClass, out FileCompressionInfo info, (uint)Marshal.SizeOf<FileCompressionInfo>()))
            return null;
        return info.CompressedFileSize;
    }

    /// <summary>Bytes on disk, by path, for the admission measurement only; null if unavailable.</summary>
    internal static long? OnDiskBytes(string path)
    {
        try
        {
            var low = GetCompressedFileSizeW(path, out var high);
            if (low == InvalidFileSize && Marshal.GetLastPInvokeError() != 0)
                return null;
            return ((long)high << 32) | low;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a folder (read and write data, needed by
    /// <c>FSCTL_SET_COMPRESSION</c>; full sharing; backup semantics) without
    /// following a reparse point. The caller checks it is a plain folder.
    /// </summary>
    internal static SafeFileHandle OpenFolder(string path) =>
        CreateFileW(path, GenericRead | GenericWrite, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);

    /// <summary>
    /// A folder's canonical path, the final path
    /// Windows reports for an open handle (normalized, without the
    /// <c>\\?\</c> prefix); null when it cannot be read or the folder is a
    /// link. The handle is opened for attributes only, with full sharing.
    /// </summary>
    internal static string? FinalFolderPath(string folder)
    {
        using var handle = CreateFileW(folder, 0, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !IsPlainFolder(handle))
            return null;
        var buffer = new char[1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length)
            return null;
        var path = new string(buffer, 0, (int)length);
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return null;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>A folder, not a reparse point, by its handle.</summary>
    internal static bool IsPlainFolder(SafeFileHandle handle) =>
        BasicAttributes(handle) is { } attributes && (attributes & FileAttributeDirectory) != 0 && (attributes & FileAttributeReparsePoint) == 0;

    private static uint? BasicAttributes(SafeFileHandle handle)
    {
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, FileBasicInfoClass, out FileBasicInfo info, (uint)Marshal.SizeOf<FileBasicInfo>()))
            return null;
        return info.FileAttributes;
    }

    private sealed class Presence : IProcessPresence
    {
        public ProcessPresence Query(int processId) => QueryProcess(processId);
    }

    private sealed class GuardedDelete : IGuardedFileDelete
    {
        public bool DeleteIfUnchanged(string file, byte[] expected) => StorageNative.DeleteIfUnchanged(file, expected);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        public byte DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileCompressionInfo
    {
        public long CompressedFileSize;
        public ushort CompressionFormat;
        public byte CompressionUnitShift;
        public byte ChunkShift;
        public byte ClusterShift;
        public byte Reserved1;
        public byte Reserved2;
        public byte Reserved3;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, ref ushort inBuffer, uint inBufferSize,
        IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string rootPathName, char[]? volumeNameBuffer, uint volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags, char[]? fileSystemNameBuffer, uint fileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceW(string rootPathName, out uint sectorsPerCluster, out uint bytesPerSector,
        out uint numberOfFreeClusters, out uint totalNumberOfClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string fileName, out uint fileSizeHigh);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] filePath, uint filePathSize, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, out FileBasicInfo info, uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, out FileCompressionInfo info, uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int fileInformationClass, ref FileDispositionInfo info, uint bufferSize);
}
