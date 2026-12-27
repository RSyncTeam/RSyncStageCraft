using System.Text.Json;
using System.Text.Json.Serialization;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Actors.Humans;

// Names, notes and organization never become bundle metadata. The immutable
// catalogue revision holds verified original assets. Only the index is replaced.
public sealed record LibraryLook(Guid Id, Guid Revision, string Digest, string Name,
    string Folder, string Notes, bool Favorite, uint? Job, long Bytes, int Files)
{
    public override string ToString() => $"Local look {Id:N}";
}

public sealed partial class AppearanceLibrary
{
    private const int IndexLimit = 4 * 1024 * 1024;
    private sealed record Index(int Format, long Generation, LibraryLook[] Looks);
    private static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, MaxDepth = 8
    };
    private readonly string root;
    private readonly string path;
    private readonly HumanCatalogueStore store;
    private readonly SemaphoreSlim writer = new(1,1);
    private readonly Dictionary<Guid,int> pins = new();
    private Index current;

    // One instance per active storage session. The session owns the root lock.
    private readonly Storage.StorageSession? owner;
    internal AppearanceLibrary(string ownedRoot, Storage.StorageSession? owner = null)
    {
        if (!Path.IsPathFullyQualified(ownedRoot)) throw new ArgumentException(nameof(ownedRoot));
        this.owner = owner;
        // A newly owned root need not have opened the legacy catalogue.
        // Do not create through a linked ancestor or follow a linked index.
        for (var dir=new DirectoryInfo(ownedRoot);dir!=null;dir=dir.Parent)
        {
            if (dir.LinkTarget!=null) throw new InvalidDataException("Linked library storage is unavailable.");
            if (dir.Exists) Check(dir.FullName);
        }
        Directory.CreateDirectory(ownedRoot);
        Check(ownedRoot);
        root = Path.Combine(ownedRoot,"library-v2");
        if (new DirectoryInfo(root).LinkTarget!=null) throw new InvalidDataException("Linked library storage is unavailable.");
        Directory.CreateDirectory(root);
        Check(root);
        path = Path.Combine(root,"library.json");
        store = new HumanCatalogueStore(root,HumanCatalogueStore.DefaultLimitBytes,removeLeftovers:false);
        current = Read();
    }

    public IReadOnlyList<LibraryLook> Looks => Array.AsReadOnly(Volatile.Read(ref current).Looks);

    private static void Check(string name)
    {
        if (File.GetAttributes(name).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Linked library storage is unavailable.");
    }

    public static bool NameTaken(IEnumerable<LibraryLook> rows,string name,string folder,Guid? except=null) =>
        rows.Any(x=>x.Id!=except && string.Equals(x.Folder,folder,StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Name,name.Trim(),StringComparison.OrdinalIgnoreCase));

    public static string CopyName(IEnumerable<LibraryLook> rows,string name,string folder)
    {
        var used=rows.Where(x=>string.Equals(x.Folder,folder,StringComparison.OrdinalIgnoreCase))
            .Select(x=>x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        name=name.Trim();
        for(int i=1;i<=used.Count+1;i++)
        {
            var suffix=i==1 ? " (Copy)" : $" (Copy {i})";
            var end=Math.Min(name.Length,64-suffix.Length);
            if(end>0 && char.IsHighSurrogate(name[end-1])) end--;
            var proposal=name[..end].TrimEnd()+suffix;
            if(!used.Contains(proposal)) return proposal;
        }
        throw new InvalidOperationException();
    }

    private static bool ValidName(string? name) => name is { Length: > 0 and <= 64 } &&
        name == name.Trim() && name is not ("." or "..") &&
        !name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '#');

    private static void Validate(Index index)
    {
        if (index is not { Format: 1, Generation: > 0, Looks.Length: <= 4096 })
            throw new InvalidDataException("Unsupported appearance index.");
        HashSet<Guid> ids = [];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in index.Looks)
            if (row == null || row.Id == Guid.Empty || !ids.Add(row.Id) || row.Revision == Guid.Empty ||
                !ContentHash.TryParse(row.Digest,out _) || !ValidName(row.Name) ||
                row.Folder is not { Length: <= 256 } ||
                row.Folder.Length > 0 && (row.Folder.Split('/') is not { Length: <= 8 } parts || !parts.All(ValidName)) ||
                !names.Add(row.Folder+"/"+row.Name) || row.Notes is not { Length: <= 512 } ||
                row.Notes.Any(char.IsControl) || row.Bytes < 0 || row.Files < 0 || row.Job == 0)
                throw new InvalidDataException("Invalid or conflicting local appearance.");
    }

    private Index Read()
    {
        Check(root);
        if (new FileInfo(path).LinkTarget!=null) throw new InvalidDataException("Linked library index.");
        try { Check(path); }
        catch (FileNotFoundException) { return new(1,0,[]); }
        using var input = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (input.Length is <=0 or > IndexLimit) throw new InvalidDataException("Invalid library length.");
        var value = JsonSerializer.Deserialize<Index>(input,Json) ?? throw new InvalidDataException();
        Validate(value);
        return value;
    }

    private void Publish(LibraryLook[] rows,CancellationToken token)
    {
        var next = new Index(1,checked(current.Generation+1),rows);
        Validate(next);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next,Json);
        if (bytes.Length > IndexLimit) throw new InvalidDataException("Library index full.");
        var temp = Path.Combine(root,Guid.NewGuid().ToString("N")+".pending");
        Check(root);
        using (var file = new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
        {
            file.Write(bytes);
            file.Flush(true);
            file.Position = 0;
            var copy = new byte[bytes.Length];
            file.ReadExactly(copy);
            if (!copy.AsSpan().SequenceEqual(bytes)) throw new IOException("Library verification failed.");
        }
        var disk = Read();
        if (disk.Generation != current.Generation || !disk.Looks.SequenceEqual(current.Looks))
            throw new IOException("Library changed. Reopen it before making edits.");
        token.ThrowIfCancellationRequested();
        File.Move(temp,path,overwrite:disk.Generation != 0);
        Volatile.Write(ref current,next);
    }

    // The index commit is final. Only retire a superseded immutable revision
    // after the last copy is gone. On ambiguity keep the bytes charged to the store.
    public bool RetainedFiles { get; private set; }
    private async Task RetireAsync(LibraryLook old)
    {
        if(current.Looks.Any(x=>x.Revision==old.Revision)) return;
        try
        {
            var disk=Read();
            if(disk.Generation!=current.Generation || !disk.Looks.SequenceEqual(current.Looks)) { RetainedFiles=true; return; }
            var entry=store.FindEntry(old.Revision.ToString("N"),out _);
            if(entry!=null && ContentHash.Of(HumanCatalogueEntryCodec.Serialize(entry)).Value==old.Digest)
                {
                    var result=await store.DeleteAsync(entry.ShortId,entry.Label,CancellationToken.None).ConfigureAwait(false);
                    if(!result.Deleted || result.NotRemoved!=0) RetainedFiles=true;
                }
            else RetainedFiles=true;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        { RetainedFiles=true; /* Keep the committed change. */ }
    }

    private void EnsureFree(Guid revision)
    {
        lock (pins)
            if (pins.ContainsKey(revision)) throw new InvalidOperationException("This appearance is in use.");
    }

    public async Task<LibraryLook> SaveAsync(string name,string folder,string notes,
        Func<CancellationToken,Task<HumanCatalogueReadResult>> read, CancellationToken token,
        LibraryLook? confirmedUpdate = null)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (confirmedUpdate != null)
            {
                if (!current.Looks.Contains(confirmedUpdate)) throw new InvalidOperationException("Selection changed.");
                EnsureFree(confirmedUpdate.Revision);
            }
            var id = confirmedUpdate?.Id ?? Guid.NewGuid();
            var row = new LibraryLook(id,Guid.NewGuid(),new string('a',64),name.Trim(),folder,notes,
                confirmedUpdate?.Favorite ?? false,null,0,0);
            LibraryLook[] With(LibraryLook value) => [..current.Looks.Where(x=>x.Id!=id),value];
            Validate(new(1,1,With(row)));
            uint? job = null;
            var capture = await HumanCatalogueCapture.CaptureAsync(row.Revision.ToString("N"),store,async ct =>
            {
                var result = await read(ct).ConfigureAwait(false);
                job = result.Read?.CapturedJob;
                return result;
            },()=>DateTimeOffset.UtcNow,token,currentProfile:true,requireComplete:true).ConfigureAwait(false);
            if (capture.Entry is not { } entry)
                throw new InvalidDataException(capture.Refusal ?? "Incomplete capture.");
            row = row with { Digest=ContentHash.Of(HumanCatalogueEntryCodec.Serialize(entry)).Value,
                Job=job,Bytes=entry.Blobs.Sum(x=>x.Size),Files=entry.Blobs.Count };
            Publish(With(row),token);
            if(confirmedUpdate!=null) await RetireAsync(confirmedUpdate).ConfigureAwait(false);
            return row;
        }
        finally { writer.Release(); }
    }

    public async Task<LibraryLook> EditAsync(LibraryLook selected,string name,string folder,string notes,bool favorite,
        CancellationToken token,bool duplicate=false)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!current.Looks.Contains(selected)) throw new InvalidOperationException("Selection changed.");
            var row = selected with { Name=name.Trim(),Folder=folder,Notes=notes,Favorite=favorite,
                Id=duplicate ? Guid.NewGuid() : selected.Id };
            Publish([.. current.Looks.Where(x=>x.Id!=row.Id),row],token);
            return row;
        }
        finally { writer.Release(); }
    }

    public static bool WithinFolder(LibraryLook row,string folder) => folder.Length>0 &&
        (row.Folder.Equals(folder,StringComparison.OrdinalIgnoreCase) ||
         row.Folder.StartsWith(folder+"/",StringComparison.OrdinalIgnoreCase));

    public Task<LibraryLook> RemoveFolderAsync(LibraryLook selected,LibraryLook[] expected,CancellationToken token)
        => ChangeFolderAsync(selected,expected,selected.Folder,null,token);

    // One index commit for the complete subtree. Never change a revision or move asset files.
    public async Task<LibraryLook> ChangeFolderAsync(LibraryLook selected, LibraryLook[] expected,
        string folder, string? destination, CancellationToken token)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if(!current.Looks.Contains(selected) || !WithinFolder(selected,folder) ||
                !current.Looks.SequenceEqual(expected)) throw new InvalidOperationException("Refresh the library first.");
            var next=current.Looks.ToArray();
            if (destination != null)
            {
                if (destination.Length==0 || destination.StartsWith(folder+"/",StringComparison.OrdinalIgnoreCase) ||
                    next.Any(x=>!WithinFolder(x,folder) && WithinFolder(x,destination)))
                    throw new InvalidOperationException("Choose an unused folder outside this branch.");
                for (var i=0; i<next.Length; i++)
                    if (WithinFolder(next[i],folder))
                        next[i]=next[i] with { Folder=destination+next[i].Folder[folder.Length..] };
                Publish(next,token);
                return next.Single(x=>x.Id==selected.Id);
            }
            var names=next.Where(x=>x.Folder=="").Select(x=>x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for(int i=0;i<next.Length;i++)
            {
                var row=next[i];
                if(!WithinFolder(row,folder)) continue;
                var label=row.Name;
                for(int number=2;!names.Add(label);number++)
                {
                    var suffix=$" ({number})";
                    var end=Math.Min(row.Name.Length,64-suffix.Length);
                    if(char.IsHighSurrogate(row.Name[end-1])) end--;
                    label=row.Name[..end].TrimEnd()+suffix;
                }
                next[i]=row with {Name=label,Folder=""};
            }
            Publish(next,token);
            return next.Single(x=>x.Id==selected.Id);
        }
        finally { writer.Release(); }
    }

    public async Task RemoveConfirmedAsync(LibraryLook selected,CancellationToken token)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!current.Looks.Contains(selected)) throw new InvalidOperationException("Selection changed.");
            EnsureFree(selected.Revision);
            Publish(current.Looks.Where(x=>x.Id!=selected.Id).ToArray(),token);
            await RetireAsync(selected).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    public sealed class Snapshot : IDisposable, IAsyncDisposable
    {
        internal Snapshot(HumanCatalogueEntry entry,HumanCatalogueStore store,Action release,bool temporary=false)
            => (Entry,Store,this.release,this.temporary) = (entry,store,release,temporary);
        private readonly bool temporary;
        public async ValueTask DisposeAsync()
        {
            var finish=Interlocked.Exchange(ref release,null);
            if(finish==null) return;
            try
            {
                if(temporary)
                    await Store.DeleteAsync(Entry.ShortId,Entry.Label,CancellationToken.None).ConfigureAwait(false);
            }
            finally { finish(); }
        }
        private Action? release;
        public HumanCatalogueEntry Entry { get; }
        internal HumanCatalogueStore Store { get; }
        public void Dispose() => Interlocked.Exchange(ref release,null)?.Invoke();
    }

    public async Task<Snapshot> AcquireAsync(LibraryLook selected,CancellationToken token)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        List<HumanCatalogueHold> holds = [];
        var use = owner?.TryUse();
        try
        {
            if (!current.Looks.Contains(selected)) throw new InvalidOperationException("Selection changed.");
            if (owner != null && use == null) throw new InvalidOperationException("Storage changed.");
            var entry = store.FindEntry(selected.Revision.ToString("N"),out _);
            if (entry == null || entry.Counts.Outside != 0 || ContentHash.Of(HumanCatalogueEntryCodec.Serialize(entry)).Value != selected.Digest)
                throw new InvalidDataException("The saved revision is unavailable.");
            foreach(var blob in entry.Blobs)
            {
                var (hold,_) = await store.HoldAsync(blob,token).ConfigureAwait(false);
                holds.Add(hold ?? throw new InvalidDataException("A required asset is unavailable."));
            }
            lock(pins) pins[selected.Revision] = pins.GetValueOrDefault(selected.Revision)+1;
            return new(entry,store,() =>
            {
                foreach(var hold in holds) hold.Dispose();
                use?.Dispose();
                lock(pins) if (--pins[selected.Revision] == 0) pins.Remove(selected.Revision);
            });
        }
        catch
        {
            foreach(var hold in holds) hold.Dispose();
            use?.Dispose();
            throw;
        }
        finally { writer.Release(); }
    }
}
