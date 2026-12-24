using System.Security.Cryptography;

namespace RSyncStageCraft.Core.Furniture;

// These values may populate the picker. They never supply renderer or placement inputs.
internal enum FurnitureHint : byte { Unknown, Hidden, Visible, Silent }

internal sealed class FurniturePickerCache(string directory, string? gameVersion, Func<string?> assetStamp)
{
    private const string FileName = "furnishing-compatibility.bin";
    private string? initialStamp;

    // One byte per row in exact catalogue order. A digest binds the ordering, resolver
    // build, game data and row classifications together. Unknown rows require a read.
    private byte[]? Header(FurnitureCatalog catalog)
    {
        var stamp = assetStamp();
        initialStamp ??= stamp ?? string.Empty;
        if (catalog.Count is 0 or > FurnitureSupportResolver.MaximumCachedResults ||
            string.IsNullOrWhiteSpace(gameVersion) || string.IsNullOrWhiteSpace(stamp) || initialStamp != stamp)
            return null;
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write("RSC furniture 1");
        writer.Write(typeof(FurnitureSupportResolver).Module.ModuleVersionId.ToByteArray());
        writer.Write(gameVersion);
        writer.Write(stamp);
        writer.Write(catalog.Count);
        foreach (var row in catalog.Rows)
        {
            writer.Write(row.Identity);
            writer.Write(row.ModelKey);
        }
        return SHA256.HashData(data.ToArray());
    }

    private string? PathIfSafe()
    {
        if (!Path.IsPathFullyQualified(directory)) return null;
        for (var folder = new DirectoryInfo(directory); folder != null; folder = folder.Parent)
            if (!folder.Exists || folder.LinkTarget != null || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return null;
        var file = new FileInfo(Path.Combine(directory, FileName));
        if (file.LinkTarget != null || Directory.Exists(file.FullName) ||
            file.Exists && (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            return null;
        return file.FullName;
    }

    internal FurnitureHint[]? Read(FurnitureCatalog catalog)
    {
        try
        {
            if (Header(catalog) is not { } header || PathIfSafe() is not { } path) return null;
            using var file = File.OpenRead(path);
            var body = new byte[header.Length + catalog.Count];
            if (file.Length != body.Length + SHA256.HashSizeInBytes) return null;
            file.ReadExactly(body);
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            file.ReadExactly(hash);
            if (!body.AsSpan(0, header.Length).SequenceEqual(header) || !hash.SequenceEqual(SHA256.HashData(body)))
                return null;
            var hints = new FurnitureHint[catalog.Count];
            for (var i = 0; i < hints.Length; i++)
            {
                hints[i] = (FurnitureHint)body[header.Length + i];
                if (!Enum.IsDefined(hints[i])) return null;
            }
            return hints;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never associate a scan that began without a known stamp with a later build.
            initialStamp ??= string.Empty;
            return null;
        }
    }

    internal void Save(FurnitureCatalog catalog, FurnitureHint[] hints)
    {
        try
        {
            if (hints.Length != catalog.Count || PathIfSafe() is not { } path ||
                Header(catalog) is not { } header) return;
            var body = new byte[header.Length + hints.Length];
            header.CopyTo(body, 0);
            for (var i = 0; i < hints.Length; i++) body[header.Length + i] = (byte)hints[i];
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            var created = false;
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    file.Write(body);
                    file.Write(SHA256.HashData(body));
                    file.Flush(true);
                }
                if (PathIfSafe() == path)
                {
                    File.Move(temporary, path, overwrite: true);
                    created = false;
                }
            }
            finally
            {
                if (created && PathIfSafe() == path) File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* A cache miss costs a scan only. */ }
    }
}

