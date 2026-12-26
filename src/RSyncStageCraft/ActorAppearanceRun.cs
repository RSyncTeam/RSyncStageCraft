using System.Numerics;
using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Location;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Storage;

namespace RSyncStageCraft;

internal sealed partial class HumanCatalogueRun
{
    internal enum ActorAction { Spawn, Replace, Check, Close, AcceptCurrent, AcceptMissing }
    private volatile string? actorNotice;
    private volatile bool sharing;
    private CancellationTokenSource? preparing;
    internal bool CanCancelShare => Volatile.Read(ref preparing)!=null;
    internal void CancelShare()
    {
        lock(gate) preparing?.Cancel();
    }
    internal string? Savings { get; private set; }
    internal string? ActorNotice => actorNotice;
    internal bool Sharing { get { lock(gate) return sharing || waiting.Count!=0; } }
    private Guid? batchGeneration;
    internal bool CanQueue { get { lock(gate) return batchGeneration.HasValue && !discardWaiting; } }

    internal string SpawnName = "";
    private sealed record WaitingShare(PluginConnection Connection, ActorAction Action, SceneLocation Place,
        LibraryLook Saved, HumanActorState? Target, Vector3 Position, float Yaw, string Draft, StorageSession Storage,
        long Serial, RscUserId Account,bool Bc7);
    private readonly List<WaitingShare> waiting=[];
    private volatile bool discardWaiting;
    internal string[] WaitingLabels
    {
        get { lock(gate) return waiting.Select(x=>(x.Target==null ? "Spawn" : "Update")+" · "+x.Saved.Name).ToArray(); }
    }

    internal void CancelWaiting(int index)
    {
        lock(gate)
        {
            if ((uint)index >= (uint)waiting.Count) return;
            var item=waiting[index];
            waiting.RemoveAt(index);
            if(item.Target!=null) item.Connection.Service.Scenes.ReleaseWaitingTarget(item.Target.ObjectId);
        }
    }

    private void TickWaiting()
    {
        lock(gate)
        {
            if(waiting.Count==0) return;
            if(shutDown || discardWaiting || waiting.Any(x=>
                x.Storage!=sessions.Current || x.Connection.Service.SessionSerial!=x.Serial ||
                x.Connection.Service.SelfUserId!=x.Account || shared?.StillHere(x.Place)!=true ||
                x.Bc7!=x.Connection.Configuration.ShareBc7 || !LibraryStatus.Looks.Contains(x.Saved) ||
                x.Target!=null && x.Connection.Current(x.Target.ObjectId)!=x.Target))
            {
                while(waiting.Count>0) CancelWaiting(waiting.Count-1);
                if(!shutDown && !discardWaiting) actorNotice="Queue cancelled. The scene, connection or selection changed.";
                return;
            }
            if(sharing || pending!=null || running is {IsCompleted:false} || shared?.CommandRunning==true) return;
            var next=waiting[0];
            // Move the target lock to active on the same framework tick.
            StartActor(next.Connection,next.Action,next.Place,next.Saved,next.Target,next.Position,next.Yaw,next.Draft);
            CancelWaiting(0);
            if(!sharing) discardWaiting=true;
        }
    }

    internal void StartActor(PluginConnection connection,ActorAction action,SceneLocation location,
        LibraryLook? saved=null,HumanActorState? actor=null,Vector3 position=default,float yaw=0,string? queuedDraft=null)
    {
        var proposed=queuedDraft ?? SpawnName;
        var name=string.IsNullOrWhiteSpace(proposed) ? null : proposed.Trim();
        if (action==ActorAction.Spawn && !ObjectNamePatch.ValidName(name))
        { actorNotice="Choose a name of up to 48 characters without ## or control characters."; return; }
        var service=connection.Service;
        var serial=service.SessionSerial;
        var folder=connection.Storage.Layout.ConfigDirectory;
        var checking=action is ActorAction.Check or ActorAction.Close or ActorAction.AcceptCurrent or ActorAction.AcceptMissing;
        if (shutDown || sessions.Current is not { } session || shared is not { } host ||
            serial<=0 || service.SelfUserId is not { } account || !host.StillHere(location) ||
            !checking && (CurrentRefusal()!=null || host.PlaceBlock!=null) ||
            saved!=null && !LibraryStatus.Looks.Contains(saved) ||
            action is ActorAction.Replace or ActorAction.AcceptCurrent && (actor==null || actor.OwnerId!=account || actor.SceneId==null || actor.SceneId!=LocationScenes.SceneFor(location) || actor.Location!=location))
        { actorNotice="Check the connection, location and selection."; return; }

        lock (gate)
        {
            if(queuedDraft==null && (sharing || waiting.Count>0))
            {
                if(batchGeneration==null) { actorNotice="Wait for the server check before queuing."; return; }
                if(checking || saved==null || waiting.Count>=5 || discardWaiting ||
                   actor!=null && !service.Scenes.ReserveWaitingTarget(actor.ObjectId))
                    return;
                waiting.Add(new(connection,action,location,saved,actor,position,yaw,proposed,session,serial,account,
                    connection.Configuration.ShareBc7));
                return;
            }
            if (pending!=null || running is { IsCompleted:false } || host.CommandRunning)
            { actorNotice="Wait for the current operation."; return; }
            var operation=operations.TryEnter();
            if (operation==null) { actorNotice=StorageUnavailable; return; }
            var use=session.TryUse();
            if (use==null) { operation.Dispose(); actorNotice=StorageUnavailable; return; }
            bool queued=false;
            try
            {
#if RSC_DEVELOPMENT
                if (admission?.TryEnter(LocalLookWork.Catalogue) is { } denied) { actorNotice=denied; return; }
#endif
                var versions=CurrentVersions();
                var frozen=!checking && saved==null ? ReadOnFramework(HumanCatalogueProfileMode.Current) : null;
                if (frozen is { Read:null }) { actorNotice="Cannot capture your current appearance."; return; }
#if RSC_DEVELOPMENT
                if (admission!=null && !admission.IsHeldBy(LocalLookWork.Catalogue)) { actorNotice="Local capture is busy."; return; }
#endif
                if (!checking && actor!=null && !service.Scenes.BeginReplacement(actor.ObjectId))
                { actorNotice="Check the last replacement first."; return; }
                var warning=Math.Clamp(connection.Configuration.TransferWarningMb,1,10000)*1_000_000L;
                var shareBc7=connection.Configuration.ShareBc7;
                Savings=null;
                var local=CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                var token=local.Token;
                if(!checking) preparing=local;
                if(queuedDraft==null) batchGeneration=null;
                var requiredGeneration=batchGeneration;
                discardWaiting=false;
                sharing=true;
                actorNotice=checking ? "Checking previous change..." : "Preparing appearance...";
                var confirmed=false;
                running=Task.Run(async () =>
                {
                    using (operation)
                    using (use)
                    try
                    {
                        if (action==ActorAction.AcceptMissing)
                        {
                            actorNotice=DescribeActor(await service.Scenes.AcceptMissingActorAsync(folder,serial,
                                account,true,token).ConfigureAwait(false));
                            return;
                        }
                        if (action==ActorAction.AcceptCurrent)
                        {
                            actorNotice=DescribeActor(await service.Scenes.AcceptCurrentLookAsync(folder,serial,
                                account,actor!,true,token).ConfigureAwait(false));
                            return;
                        }
                        var result=await service.Scenes.CheckReplacementAsync(folder,serial,account,
                            action==ActorAction.Close,token).ConfigureAwait(false);
                        if (checking || result!=ReplacementStatus.Ready) { actorNotice=DescribeActor(result); return; }
                        var library=session.Library();
                        bool first=true;
                        await using var snapshot=saved!=null ? await library.AcquireAsync(saved,token).ConfigureAwait(false) :
                            await library.CaptureForActorAsync(ct =>
                            {
                                if (!first) return ReadAsync(HumanCatalogueProfileMode.Current,ct);
                                first=false;
                                return Task.FromResult(frozen!);
                            },token).ConfigureAwait(false);
                        if (!host.StillHere(location)) { actorNotice="Location changed. Stopped."; return; }
                        HumanBc7Context? conversion=null;
                        if(shareBc7)
                        {
                            actorNotice="Checking textures for BC7...";
                            conversion=new(textureConverter,session,session.CatalogueRoot,session.Commit.CatalogueId,
                                CurrentProcess(),HumanCatalogueHoldSet.DetachHandle,FreeBytes:FreeBytes);
                        }
                        var staged=await library.StageAsync(snapshot,session,service,serial,account,versions,
                            (p,total)=>
                            {
                                actorNotice=p.Text;
                                if(p.EstimatedNewBytes is not { } size || size<0 || size>total) return;
                                Savings=$"Estimated upload {size/1_000_000d:F1} MB of {total/1_000_000d:F1} MB. " +
                                    $"Your account already has {(total-size)/1_000_000d:F1} MB. Sizes before transport compression.";
                                actorNotice=$"{p.Text} · {(size>warning ? "Large transfer · " : "")}Estimated {size/1_000_000d:F1} MB";
                            },token,conversion,requiredGeneration,
                            value=> { lock(gate) batchGeneration=value; }).ConfigureAwait(false);
                        lock(gate)
                        {
                            token.ThrowIfCancellationRequested();
                            preparing=null;
                        }
                        if (staged is { Status:not HumanLookUploadStatus.Uploaded })
                        { actorNotice=staged.Line; return; }
                        var bundle=staged?.BundleId?.Value;
                        if (bundle==null || !host.StillHere(location) || host.PlaceBlock!=null ||
                            sessions.Current!=session || service.SessionSerial!=serial)
                        { actorNotice="Sharing stopped before the actor changed. Check files and connection."; return; }
                        actorNotice="Waiting for the server...";
                        if (action==ActorAction.Spawn)
                        {
                            var spawn=await service.Scenes.SpawnLookAsync(serial,account,location,bundle,position,yaw,token,name)
                                .ConfigureAwait(false);
                            confirmed=spawn.Completed;
                            if(spawn.Completed) Interlocked.CompareExchange(ref SpawnName,"",proposed);
                            actorNotice=spawn.Completed ? "Actor added. Waiting for display." :
                                "Spawn not confirmed. Check Scene here before trying again.";
                        }
                        else
                        {
                            var outcome=await service.Scenes.ReplaceLookAsync(folder,serial,account,
                                actor!.SceneId!.Value,actor.ObjectId,actor.Revision,bundle,token).ConfigureAwait(false);
                            confirmed=outcome==ReplacementStatus.Applied;
                            actorNotice=DescribeActor(outcome);
                        }
                    }
                    catch(OperationCanceledException) when(ReferenceEquals(Volatile.Read(ref preparing),local))
                    { actorNotice="Cancelled before changing the actor."; }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { actorNotice="Appearance not confirmed. Check the scene and previous change."; }
                    finally
                    {
                        lock(gate) { preparing=null; local.Dispose(); }
                        if (!checking && actor!=null) service.Scenes.EndReplacement(actor.ObjectId);
                        if(!confirmed) discardWaiting=true;
                        sharing=false;
                    }
                });
                queued=true;
            }
            finally { if (!queued)
                {
                    if(!checking && actor!=null && sharing) service.Scenes.EndReplacement(actor.ObjectId);
                    preparing?.Dispose(); preparing=null;
                    sharing=false; use.Dispose(); operation.Dispose();
                } }
        }
    }

    private static string DescribeActor(ReplacementStatus result) => result switch
    {
        ReplacementStatus.Recovered => "Current server state accepted. No actor was changed.",
        ReplacementStatus.Ready => "No pending replacement.",
        ReplacementStatus.Applied => "Appearance changed on the server. Waiting for display.",
        ReplacementStatus.Closed => "Change closed without applying.",
        ReplacementStatus.Reconcile => "Change unconfirmed. Check again or close the pending change.",
        ReplacementStatus.Review => "Check the actor in Scene here. Use Replacement recovery only after verifying its current appearance.",
        ReplacementStatus.Busy => "Wait for the current scene operation.",
        _ => "Unable to confirm the change. Check the scene and connection."
    };
}
