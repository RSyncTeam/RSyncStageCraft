using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Adapters;

internal static partial class StorageNative
{
    // FILE_ID_INFO and FILE_STANDARD_INFO. Keep the complete volume-scoped ID.
    [StructLayout(LayoutKind.Sequential)]
    internal struct LayoutId
    {
        public ulong Volume;
        public Guid FileId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint Links;
        public byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out LayoutId result, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out StandardInfo result, uint size);

    private static LayoutId Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out LayoutId id, (uint)Marshal.SizeOf<LayoutId>()) ||
            id.FileId == Guid.Empty) throw new IOException();
        return id;
    }

    internal static SafeFileHandle HoldLayoutFolder(string folder, out LayoutId id)
    {
        var handle = CreateFileW(folder, 0x81 /* list and read attributes */, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        try
        {
            if (!IsPlainFolder(handle) || StorageFiles.LinkInPath(folder) ||
                !string.Equals(FinalFolderPath(folder), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase))
                throw new IOException();
            id = Identity(handle);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal sealed record LayoutSnapshot(LayoutId Identity, long Changed, byte[] Bytes)
    {
        internal bool Matches(LayoutSnapshot other) => Identity.Equals(other.Identity) &&
            Changed == other.Changed && Bytes.AsSpan().SequenceEqual(other.Bytes);
    }

    internal static LayoutSnapshot InspectLayout(string path)
    {
        using var handle = CreateFileW(path, GenericRead, FileShareRead, IntPtr.Zero, OpenExisting,
            FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !IsPlainFile(handle) ||
            !GetFileInformationByHandleEx(handle, 1, out StandardInfo info, (uint)Marshal.SizeOf<StandardInfo>()) ||
            info.Links != 1 || info.DeletePending != 0 || info.EndOfFile is <= 0 or > ProtocolLimits.MaximumControlMessageBytes ||
            !GetFileInformationByHandleEx(handle, FileBasicInfoClass, out FileBasicInfo basic, (uint)Marshal.SizeOf<FileBasicInfo>()) ||
            ((FileAttributes)basic.FileAttributes & (FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden)) != 0)
            throw new IOException();
        var bytes = new byte[info.EndOfFile];
        using var stream = new FileStream(handle, FileAccess.Read);
        stream.ReadExactly(bytes);
        return new(Identity(handle), basic.LastWriteTime, bytes);
    }
}

/// <summary>One reviewed destination. Keep the previous bytes until the replacement and backup both verify.</summary>
internal sealed class LayoutWriteTicket : ILayoutWriteTicket
{
    private readonly string path;
    private readonly StorageNative.LayoutId parent;
    private readonly StorageNative.LayoutSnapshot? original;
    internal bool Replacing => original != null;

    internal static IDisposable HoldSceneDirectory(string folder)
    {
        if (!StorageDestination.LocalFixedDrive(folder) ||
            Path.GetFileName(folder) != "Scene") throw new IOException();
        return StorageNative.HoldLayoutFolder(folder, out _);
    }

    internal LayoutWriteTicket(string path, bool replace)
    {
        this.path = path;
        var folder = Path.GetDirectoryName(path) ?? throw new IOException();
        if (!StorageDestination.LocalFixedDrive(folder) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new IOException();
        using var held = StorageNative.HoldLayoutFolder(folder, out parent);
        if (!replace) return;
        original = StorageNative.InspectLayout(path);
        _ = SharedLayout.Decode(original.Bytes);
    }

    public IDisposable LockParent(string destination)
    {
        if (path != destination) throw new IOException();
        var held = StorageNative.HoldLayoutFolder(Path.GetDirectoryName(path)!, out var actual);
        if (actual.Equals(parent)) return held;
        held.Dispose();
        throw new IOException();
    }

    private bool replacing;
    public void DiscardStage(string staged, byte[] expected)
    {
        if (!replacing) StorageNative.DeleteIfUnchanged(staged, expected);
    }

    public void Commit(string staged, string destination, byte[] expected, Func<bool>? storageReady)
    {
        using var held = LockParent(destination);
        var next = StorageNative.InspectLayout(staged);
        if (!next.Bytes.AsSpan().SequenceEqual(expected)) throw new IOException();
        if (original == null)
        {
            if (storageReady?.Invoke() == false) throw new IOException();
            File.Move(staged, path, overwrite: false);
            if (!next.Matches(StorageNative.InspectLayout(path))) throw new IOException();
            return;
        }

        var backup = Path.Combine(Path.GetDirectoryName(path)!, $"rsc-recovery-{Guid.NewGuid():N}.bak");
        if (storageReady?.Invoke() == false || !original.Matches(StorageNative.InspectLayout(path)))
            throw new IOException();
        try
        {
            replacing = true;
            File.Replace(staged, path, backup);
            var saved = StorageNative.InspectLayout(path);
            if (!saved.Identity.Equals(next.Identity) || !saved.Bytes.AsSpan().SequenceEqual(expected) ||
                !original.Matches(StorageNative.InspectLayout(backup)) ||
                !StorageNative.DeleteIfUnchanged(backup, original.Bytes))
                throw new IOException();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new LayoutRecoveryException(Path.GetFileName(backup), error);
        }
    }
}

internal sealed class LayoutRecoveryException(string name, Exception cause) : IOException(
    $"Replacement could not be verified. Check the destination and look for {name} in that folder before saving again.", cause);
