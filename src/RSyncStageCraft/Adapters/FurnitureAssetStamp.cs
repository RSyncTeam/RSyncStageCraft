using System.Security.Cryptography;

namespace RSyncStageCraft.Adapters;

internal static class FurnitureAssetStamp
{
    // A patch or repair can replace an archive without changing the client version.
    // Read only directory metadata, off the draw thread. Failure disables disk hints.
    internal static string? Read()
    {
        if (Environment.ProcessPath is not { } exe || Path.GetDirectoryName(exe) is not { } root) return null;
        var files = new DirectoryInfo(Path.Combine(root, "sqpack", "ffxiv"))
            .EnumerateFiles("*.win32.*").Take(513).OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        if (files.Length > 512 || !files.Any(f => f.Name.StartsWith("01", StringComparison.Ordinal) &&
            f.Name.EndsWith(".dat0", StringComparison.OrdinalIgnoreCase))) return null;
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(typeof(FurnitureAssetStamp).Module.ModuleVersionId.ToByteArray());
        foreach (var file in files)
        {
            if (file.LinkTarget != null || file.Length == 0) return null;
            writer.Write(file.Name);
            writer.Write(file.Length);
            writer.Write(file.LastWriteTimeUtc.Ticks);
        }
        return Convert.ToHexString(SHA256.HashData(data.ToArray()));
    }
}
