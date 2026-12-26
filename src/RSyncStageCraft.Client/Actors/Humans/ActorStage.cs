using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Appearance;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft.Core.Actors.Humans;

public sealed partial class AppearanceLibrary
{
    // A transient capture uses the same verified content store without
    // publishing a user-visible library row or uploading any private labels.
    public async Task<Snapshot> CaptureForActorAsync(
        Func<CancellationToken,Task<HumanCatalogueReadResult>> read,CancellationToken token)
    {
        await writer.WaitAsync(token).ConfigureAwait(false);
        var use=owner?.TryUse();
        try
        {
            if (owner != null && use == null) throw new InvalidOperationException();
            var result=await HumanCatalogueCapture.CaptureAsync(Guid.NewGuid().ToString("N"),store,
                read,()=>DateTimeOffset.UtcNow,token,currentProfile:true,requireComplete:true).ConfigureAwait(false);
            if (result.Entry is not { } entry) throw new InvalidDataException();
            return new(entry,store,()=>use?.Dispose(),temporary:true);
        }
        catch { use?.Dispose(); throw; }
        finally { writer.Release(); }
    }

    public async Task<HumanLookUploadOutcome?> StageAsync(Snapshot snapshot, StorageSession storage,
        ServerConnectionService service,long serial,RscUserId account,HumanCatalogueVersions versions,
        Action<HumanLookUploadProgress,long> report,CancellationToken token,HumanBc7Context? conversion=null, Guid? requiredStage=null, Action<Guid>? stagedAt=null)
    {
        if (owner != storage || snapshot.Store != store || snapshot.Entry.Counts.Outside != 0 ||
            service.SessionSerial != serial || service.SelfUserId != account)
            return null;
        var entry=snapshot.Entry;
        using var lease=await store.UseAsync(token).ConfigureAwait(false);
        List<HumanCatalogueHold> holds=[];
        HumanBc7Lease? workspace=null;
        HumanBc7Lease? attached=null;
        AppearanceCacheReservation? budget=null;
        Dictionary<ContentHash,string>? staged=null;
        try
        {
            if(conversion!=null)
            {
                if(conversion.Session!=storage) return null;
                List<(AppearanceBlobRef Blob,string Source)> files=[];
                foreach(var item in entry.Blobs)
                {
                    if(!ContentHash.TryParse(item.Hash,out var hash)) return null;
                    var (hold,_)=await store.HoldAsync(item,token).ConfigureAwait(false);
                    if(hold==null) return null;
                    holds.Add(hold);
                    files.Add((new(hash,item.Size),hold.FilePath));
                }
                var plan=new HumanCataloguePlan(entry.Paths,files,entry.Skeleton,entry.Counts);
                var usage=storage.Cache.Usage;
                var available=Math.Max(0,usage.LimitBytes-usage.TotalBytes);
                // Reserve inside the same accounting gate as incoming downloads.
                // A point-in-time free-space sample alone races concurrent viewers.
                long allowed=Math.Min(conversion.BudgetBytes,available);
                if(allowed>0 && files.Count>0)
                {
                    budget=await storage.Cache.ReserveAsync(allowed,token).ConfigureAwait(false);
                    if(budget==null) return new(HumanLookUploadStatus.NotUploaded,null,"Temporary storage is busy. Check storage and try again.");
                }
                var result=await HumanBc7Conversion.ConvertAsync(plan,conversion with
                    { BudgetBytes=allowed, OnWorkspaceAttached=lease=>attached=lease },token).ConfigureAwait(false);
                workspace=result.Lease;
                if(result.Plan is not { } output)
                    return new(HumanLookUploadStatus.NotUploaded,null,"Texture conversion stopped. Check available space or turn off BC7.");
                entry=ForTransfer(entry,output);
                staged=output.Files.ToDictionary(f=>f.Blob.Hash,f=>f.Source);
            }
            var package=HumanSharedPackageBuilder.Build(entry,account,entry.Profile != null,versions.Bounded(),out _);
            if (package == null) return null;
            return await HumanLookCatalogue.UploadAsync(package,string.Empty,account,store,storage.Cache,
                storage.Transfer,token,p=>report(p,package.Manifest.TotalBytes),actorStage:true,
                authorized:target=>service.AllowsStage(serial,account,target),stagedFiles:staged,requiredStage:requiredStage,stagedAt:stagedAt).ConfigureAwait(false);
        }
        finally
        {
            workspace?.Consumer.Dispose();
            if(budget!=null)
            {
                if(attached==null || attached.IsSettled) budget.Dispose();
                else _=attached.Settlement.ContinueWith(_=>budget.Dispose(),
                    CancellationToken.None,TaskContinuationOptions.None,TaskScheduler.Default);
            }
            foreach(var hold in holds) hold.Dispose();
        }
    }

    internal static HumanCatalogueEntry ForTransfer(HumanCatalogueEntry original,HumanCataloguePlan output)
    {
        var result=original with { Paths=output.Paths,Counts=output.Counts,
            Blobs=output.Files.Select(f=>new HumanCatalogueBlob(f.Blob.Hash.Value,f.Blob.Size)).ToArray() };
        if(HumanCatalogueEntryCodec.Problem(result)!=null) throw new InvalidDataException();
        return result;
    }
}
