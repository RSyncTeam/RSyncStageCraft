using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Tests;

/// <summary>The plugin's storage native calls, on the CI runner's own NTFS volume.</summary>
public sealed class StorageNativeTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "rsc-s2-native-" + Guid.NewGuid().ToString("N"));

    public StorageNativeTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void TheProcessQueryIsPresentForThisProcessAndAbsentOnlyForAnIdWithNoProcess()
    {
        Assert.Equal(ProcessPresence.Present, StorageNative.QueryProcess(Environment.ProcessId));
        // An id far above the Windows process-id range: deterministic, with no child process.
        Assert.True(StorageNative.RawAbsent(0x7FFFFFFC));
        Assert.Equal(ProcessPresence.Absent, StorageNative.QueryProcess(0x7FFFFFFC));
        // 0 (the idle process) also fails with ERROR_INVALID_PARAMETER: an id of 0 or below is Unknown and never queried.
        Assert.Equal(ProcessPresence.Unknown, StorageNative.QueryProcess(0));
        Assert.Equal(ProcessPresence.Unknown, StorageNative.QueryProcess(-4));
    }

    [Fact]
    public void AnExitedProcessWhoseObjectIsStillHeldIsPresent()
    {
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0") { UseShellExecute = false, CreateNoWindow = true })!;
        // The Process object keeps its handle, so the exited process object still exists.
        _ = child.Handle;
        child.WaitForExit();
        Assert.Equal(ProcessPresence.Present, StorageNative.QueryProcess(child.Id));
    }

    [Fact]
    public void TheGuardedDeleteRemovesOnlyTheBytesItWasGiven()
    {
        var file = Path.Combine(folder, HumanCatalogueJournal.FileName);
        File.WriteAllBytes(file, [1, 2, 3]);
        Assert.False(StorageNative.DeleteIfUnchanged(file, [1, 2, 4]));
        Assert.False(StorageNative.DeleteIfUnchanged(file, [1, 2]));
        Assert.False(StorageNative.DeleteIfUnchanged(file, [1, 2, 3, 4]));
        Assert.True(File.Exists(file));
        // Open elsewhere for writing: the delete's open shares nothing and fails.
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Assert.False(StorageNative.DeleteIfUnchanged(file, [1, 2, 3]));
        Assert.True(File.Exists(file));
        Assert.True(StorageNative.DeleteIfUnchanged(file, [1, 2, 3]));
        Assert.False(File.Exists(file));
        Assert.False(StorageNative.DeleteIfUnchanged(file, [1, 2, 3]));
        // A folder is never deleted.
        Assert.False(StorageNative.DeleteIfUnchanged(folder, []));
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void ThePluginsStoragePInvokesAreDeclaredOnlyInTheNativeClass()
    {
        // Include ProtectedAccessKeyStore's crypt32 and kernel32 imports in the expected list.
        Type[] types;
        try
        {
            types = typeof(StorageNative).Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            types = exception.Types.OfType<Type>().ToArray();
        }
        var declared = types
            .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(method => method.GetCustomAttribute<DllImportAttribute>() is not null)
                .Select(method => (Type: type.FullName!, method.Name, method.GetCustomAttribute<DllImportAttribute>()!.Value)))
            .Distinct()
            .OrderBy(entry => entry.Type, StringComparer.Ordinal)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
        const string native = "RSyncStageCraft.Adapters.StorageNative";
        const string keys = "RSyncStageCraft.Adapters.ProtectedAccessKeyStore";
        Assert.Equal(
            new[]
            {
                (keys, "CryptProtectData", "crypt32.dll"),
                (keys, "CryptUnprotectData", "crypt32.dll"),
                (keys, "LocalFree", "kernel32.dll"),
                (native, "CloseHandle", "kernel32.dll"),
                (native, "CreateFileW", "kernel32.dll"),
                (native, "DeviceIoControl", "kernel32.dll"),
                (native, "GetCompressedFileSizeW", "kernel32.dll"),
                (native, "GetDiskFreeSpaceW", "kernel32.dll"),
                (native, "GetFileInformationByHandleEx", "kernel32.dll"),
                (native, "GetFinalPathNameByHandleW", "kernel32.dll"),
                (native, "GetVolumeInformationW", "kernel32.dll"),
                (native, "OpenProcess", "kernel32.dll"),
                (native, "SetFileInformationByHandle", "kernel32.dll"),
            },
            declared);
        Assert.All(typeof(StorageNative).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Select(method => method.GetCustomAttribute<DllImportAttribute>()).OfType<DllImportAttribute>(),
            import => Assert.True(import.SetLastError));
        Assert.DoesNotContain(declared, entry => entry.Name.Contains("Wof", StringComparison.OrdinalIgnoreCase) || entry.Value.Contains("wof", StringComparison.OrdinalIgnoreCase));
    }

    // ---------- real NTFS (the runner's own volume) ----------

    [Fact]
    public void AFileAndAFolderAreCompressedAndClearedAndANewFileInheritsTheFolders()
    {
        var native = new NativeFileCompression();
        Assert.Null(native.VolumeRefusal(folder));
        var file = Path.Combine(folder, "blob");
        var bytes = Enumerable.Repeat((byte)7, 256 * 1024).ToArray();
        File.WriteAllBytes(file, bytes);
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, stamp);

        Assert.Equal(CompressionOpen.Opened, native.Open(file, write: true, out var handle));
        using (handle)
        {
            Assert.False(handle!.IsCompressed());
            Assert.Equal(CompressionCall.Done, handle.Set(true));
            Assert.True(handle.IsCompressed());
            handle.LastWriteTimeUtc = stamp;
            Assert.True(handle.OnDiskBytes() < bytes.Length);
        }
        Assert.True((File.GetAttributes(file) & FileAttributes.Compressed) != 0);
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
        Assert.Equal(CompressionOpen.Opened, native.Open(file, write: true, out handle));
        using (handle)
            Assert.Equal(CompressionCall.Done, handle!.Set(false));
        Assert.True((File.GetAttributes(file) & FileAttributes.Compressed) == 0);

        var sub = Path.Combine(folder, "shard");
        Directory.CreateDirectory(sub);
        Assert.True(native.SetFolder(sub, on: true));
        Assert.True(native.IsFolderCompressed(sub));
        File.WriteAllBytes(Path.Combine(sub, "new"), bytes);
        Assert.True((File.GetAttributes(Path.Combine(sub, "new")) & FileAttributes.Compressed) != 0);
        Assert.True(native.SetFolder(sub, on: false));
        Assert.False(native.IsFolderCompressed(sub));
    }

    [Fact]
    public void OnAFreshInstallTheStoresFirstBlobIsCompressedAtTheLoadThatAppliesTheSetting()
    {
        // As the plugin composes a Ready load: startup, the cache's constructor, the folder setting, then the store.
        var layout = new StorageLayout(Path.Combine(folder, "config"));
        Directory.CreateDirectory(layout.ConfigDirectory);
        var native = new NativeFileCompression();
        var startup = StorageStartupResolver.Resolve(
            new StorageStartupContext(layout, new HumanCatalogueProcess(Environment.ProcessId, 1), new MemoryLease(), [], () => Path.Combine(folder, "mods"),
                "hv6-shared", () => false, _ => true, _ => long.MaxValue / 4) { Locks = new FileStorageLocks(layout), Compression = native });
        Assert.Equal(StorageStartupKind.Ready, startup.Kind);
        try
        {
            _ = new RSyncStageCraft.Core.Appearance.AppearanceBlobCache(startup.CacheRoot!);
            var blobs = Path.Combine(startup.CatalogueRoot!, StorageCompressionScope.StoreBlobs);
            Assert.False(Directory.Exists(blobs));

            StorageCompressionFolders.Apply(layout, settingOn: true, native, new FileStorageLocks(layout));

            Assert.True(native.IsFolderCompressed(blobs));
            _ = new HumanCatalogueStore(startup.CatalogueRoot!);
            var first = Path.Combine(blobs, new string('a', 64) + ".blob");
            File.WriteAllBytes(first, RandomNumberGenerator.GetBytes(64 * 1024));
            Assert.True((File.GetAttributes(first) & FileAttributes.Compressed) != 0);
        }
        finally
        {
            startup.Hold?.Dispose();
        }
    }

    [Fact]
    public async Task TheWorkersOneHandleRefusesEveryOtherOpenUntilItCloses()
    {
        var layout = new StorageLayout(Path.Combine(folder, "config"));
        Directory.CreateDirectory(layout.ConfigDirectory);
        var lease = new MemoryLease();
        var native = new NativeFileCompression();
        StorageStartupContext Context() =>
            new(layout, new HumanCatalogueProcess(Environment.ProcessId, 1), lease, [], () => Path.Combine(folder, "mods"), "hv6-shared", () => false,
                _ => true, _ => long.MaxValue / 4)
            {
                Locks = new FileStorageLocks(layout),
                Compression = native,
            };
        StorageStartupResolver.Resolve(Context()).Hold?.Dispose();
        var bytes = RandomNumberGenerator.GetBytes(128 * 1024);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var blob = Path.Combine(layout.Cache(null), "v1", "blobs", hash[..2], hash);
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        File.WriteAllBytes(blob, bytes);
        var stamp = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(blob, stamp);
        Assert.Null(StorageCompressionPass.Choose(layout, new FileStorageLocks(layout), StorageCompressionAction.Compress));
        var startup = StorageStartupResolver.Resolve(Context());
        Assert.Equal(StorageStartupKind.CompressionStarting, startup.Kind);
        var worker = StorageCompressionWorker.Begin(layout, startup.Pass!, lease, native, _ => long.MaxValue / 4);
        worker.Own(startup.Hold!, startup.RecordHold!);
        var refused = new List<string>();
        worker.Checkpoint = (point, _) =>
        {
            if (point is not ("set" or "hashed" or "restored"))
                return;
            foreach (var access in new[] { FileAccess.Read, FileAccess.ReadWrite })
            {
                try
                {
                    using var other = new FileStream(blob, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete);
                }
                catch (IOException)
                {
                    refused.Add(point + " " + access);
                }
            }
        };

        var (outcome, _) = await worker.RunAsync(CancellationToken.None);

        Assert.Equal(StorageCompressionOutcome.Finished, outcome);
        Assert.Equal(6, refused.Count);
        using (var after = new FileStream(blob, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(bytes.Length, after.Length);
        Assert.True((File.GetAttributes(blob) & FileAttributes.Compressed) != 0);
        Assert.Equal(bytes, File.ReadAllBytes(blob));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(blob));
        Assert.Null(lease.Read());
    }

    [Fact]
    public void ALinkInPlaceOfABlobIsOpenedAsItselfAndRefused()
    {
        var target = Path.Combine(folder, "target");
        File.WriteAllBytes(target, [1]);
        var link = Path.Combine(folder, "link");
        // A machine that cannot create the link fails this test; it never passes without its assertions.
        File.CreateSymbolicLink(link, target);
        Assert.NotNull(new FileInfo(link).LinkTarget);

        Assert.Equal(CompressionOpen.NotPlain, new NativeFileCompression().Open(link, write: true, out var file));
        Assert.Null(file);
        Assert.True((File.GetAttributes(target) & FileAttributes.Compressed) == 0);
    }

    [Fact]
    public void AVerifyOpenLeavesAConcurrentReaderAble()
    {
        var file = Path.Combine(folder, "verify");
        File.WriteAllBytes(file, [1, 2, 3]);
        Assert.Equal(CompressionOpen.Opened, new NativeFileCompression().Open(file, write: false, out var handle));
        using (handle)
        {
            using var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.Throws<IOException>(() => new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite));
        }
    }

    [Fact]
    public void TheLockFileExcludesAChildProcessUntilTheParentCloses()
    {
        var layout = new StorageLayout(Path.Combine(folder, "config"));
        Directory.CreateDirectory(layout.ConfigDirectory);
        var locks = new FileStorageLocks(layout);
        var path = Path.Combine(layout.ConfigDirectory, FileStorageLocks.RecordFile);
        int Child()
        {
            var script = "try { $s = [IO.File]::Open('" + path.Replace("'", "''") + "', 'OpenOrCreate', 'ReadWrite', 'None'); $s.Dispose(); exit 0 } catch { exit 1 }";
            using var child = Process.Start(new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            child.WaitForExit();
            return child.ExitCode;
        }

        using (var held = locks.TryRecord())
        {
            Assert.NotNull(held);
            Assert.Null(locks.TryRecord());
            Assert.Equal(1, Child());
        }
        Assert.Equal(0, Child());
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void CompressNewFilesIsOffByDefaultAndForAnOlderSavedConfiguration()
    {
        // The property's default is still false, but it is no longer
        // the setting. It is only the best-effort mirror; the preference authority decides, and an older saved configuration
        // without the property is a migration input of Unset, so a first use adopts On (compression on by default). The
        // migration rows themselves are in StoragePreferenceTests.
        Assert.False(new Configuration().CompressNewFiles);
        const string older = """
            {
              "$type": "RSyncStageCraft.Configuration, RSyncStageCraft",
              "Version": 1,
              "ConnectEnabled": true
            }
            """;
        var loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<Configuration>(older,
            new Newtonsoft.Json.JsonSerializerSettings { TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Objects });
        Assert.False(loaded!.CompressNewFiles);
        Assert.Equal(1, loaded.Version);
        var saved = Path.Combine(folder, "RSyncStageCraft.json");
        File.WriteAllText(saved, older);
        Assert.Equal(StorageMigrationInput.Unset, StoragePreferences.ReadConfiguration(saved));
        File.WriteAllText(saved, Newtonsoft.Json.JsonConvert.SerializeObject(new Configuration { CompressNewFiles = true },
            new Newtonsoft.Json.JsonSerializerSettings { TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Objects }));
        Assert.Equal(StorageMigrationInput.On, StoragePreferences.ReadConfiguration(saved));
    }

    private sealed class MemoryLease : IStorageMoveLease
    {
        private string? value;

        public string? Read() => value;

        public void Write(string? next) => value = next;
    }
}
