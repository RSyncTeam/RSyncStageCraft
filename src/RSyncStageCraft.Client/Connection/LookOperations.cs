using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Core.Connection;

public enum ReplacementStatus { Ready, Applied, Closed, Refused, Busy, Reconcile, Review, Recovered }

public sealed partial class SceneOperations
{
    // Never persist an endpoint, credential, look name or executable Commit request.
    private sealed record Receipt(int Format, string Scope, [property:JsonRequired] LookRequest? Query,
        [property:JsonRequired] LookRequest? Previous);
    private static readonly JsonSerializerOptions ReceiptJson = new()
    {
        MaxDepth = 8, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public Task<ServerCommandResult> SpawnLookAsync(long serial,RscUserId account,SceneLocation location,
        string bundle,System.Numerics.Vector3 position,float yaw,CancellationToken token,string? customName=null)
    {
        if (current() is not { } session || session.Serial!=serial || session.Account!=account)
            return Invalid();
        return new Furniture.FurnitureEditor((message,ct) => message is CreateObjectRequest request
            ? send(session,request,request.ClientRequestId,ct) : Invalid())
            .PlaceHumanAsync(location,bundle,position,yaw,token,customName);
    }

    public Task<ReplacementStatus> ReplaceLookAsync(string directory, long expectedSession, RscUserId account,
        RscSceneId scene, RscObjectId actor, ObjectRevision revision, string bundle, CancellationToken token) =>
        ExchangeAsync(directory,expectedSession,account,
            new(Guid.NewGuid(),LookAction.Prepare,Guid.NewGuid(),scene,actor,revision,bundle,null,0,null),false,token);

    public Task<ReplacementStatus> CheckReplacementAsync(string directory, long expectedSession, RscUserId account,
        bool closeIfPending, CancellationToken token) =>
        ExchangeAsync(directory,expectedSession,account,null,closeIfPending,token);

    public Task<ReplacementStatus> AcceptCurrentLookAsync(string directory,long serial,RscUserId account,
        HumanActorState actor,bool confirmed,CancellationToken token) =>
        confirmed && actor.OwnerId==account && actor.SceneId is { } scene && actor.IsValid
        ? ExchangeAsync(directory,serial,account,new(Guid.NewGuid(),LookAction.Inspect,Guid.NewGuid(),
            scene,actor.ObjectId,actor.Revision,actor.AppearanceBundleId,null,0,null),false,token)
        : Task.FromResult(ReplacementStatus.Refused);

    public Task<ReplacementStatus> AcceptMissingActorAsync(string directory,long serial,RscUserId account,
        bool confirmed,CancellationToken token) => confirmed
        ? ExchangeAsync(directory,serial,account,null,false,token,missing:true)
        : Task.FromResult(ReplacementStatus.Refused);

    private sealed record Block(RscObjectId Actor);
    private volatile Block? unresolved;
    private Block? active;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<RscObjectId,byte> waitingTargets=new();
    public bool ReserveWaitingTarget(RscObjectId id) =>
        id.IsValid && unresolved==null && Volatile.Read(ref active)?.Actor!=id &&
        waitingTargets.Count<5 && waitingTargets.TryAdd(id,0);
    public void ReleaseWaitingTarget(RscObjectId id) => waitingTargets.TryRemove(id,out _);
    public bool IsTargetBusy(RscObjectId id) =>
        Volatile.Read(ref active)?.Actor==id || unresolved?.Actor==id || waitingTargets.ContainsKey(id);
    public bool BeginReplacement(RscObjectId actor) => actor.IsValid && unresolved==null &&
        Interlocked.CompareExchange(ref active,new Block(actor),null)==null;
    public void EndReplacement(RscObjectId actor)
    {
        var held=Volatile.Read(ref active);
        if (held?.Actor==actor) Interlocked.CompareExchange(ref active,null,held);
    }

    internal bool Blocks(object command)
    {
        var target=command switch
        {
            UpdateObjectRequest update => update.ObjectId,
            DeleteObjectRequest deletion => deletion.ObjectId,
            _ => default
        };
        return target.IsValid && IsTargetBusy(target);
    }

    private static string Scope(string endpoint,RscUserId account) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint + "\0" + account.Value)));

    internal void RecoverLock(string directory,string endpoint,RscUserId account)
    {
        RejectLink(directory);
        var scope=Scope(endpoint,account);
        var saved=Load(Path.Combine(directory,"appearance-"+scope+".json"),scope);
        unresolved=saved.Query is { } query ? new Block(query.Target) : null;
    }

    private static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
        }
        catch (FileNotFoundException) { }
    }

    private static Receipt Load(string path,string scope)
    {
        RejectLink(path);
        FileStream input;
        try { input = File.OpenRead(path); }
        catch (FileNotFoundException) { return new(2,scope,null,null); }
        using (input)
        {
            if (input.Length is < 1 or > 4096) throw new InvalidDataException();
            var saved = JsonSerializer.Deserialize<Receipt>(input,ReceiptJson);
            if (saved is not { Format:2 } || saved.Scope != scope ||
                saved.Previous is { } last && (!last.IsValid || last.Action != LookAction.Resolve) ||
                saved.Query is { } q && (!q.IsValid || q.Action != LookAction.Resolve))
                throw new InvalidDataException();
            return saved;
        }
    }

    private static void Save(string path,Receipt value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        using (var output = new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            JsonSerializer.Serialize(output,value,ReceiptJson);
            output.Flush(true);
        }
        File.Move(temporary,path,true);
        if (Load(path,value.Scope) != value) throw new InvalidDataException();
    }

    private async Task<ReplacementStatus> ExchangeAsync(string directory,long serial,RscUserId account,
        LookRequest? prepare,bool close,CancellationToken token,bool missing=false)
    {
        if (current() is not { } session || session.Serial != serial || session.Account != account ||
            !account.IsValid || !Path.IsPathFullyQualified(directory) || prepare is { IsValid:false })
            return ReplacementStatus.Refused;
        if (Interlocked.CompareExchange(ref busy,1,0) != 0) return ReplacementStatus.Busy;
        bool recorded = false;
        try
        {
            RejectLink(directory);
            var scope = Scope(session.Endpoint,account);
            var path = Path.Combine(directory,"appearance-" + scope + ".json");
            RejectLink(path + ".lock");
            using var guard = File.Open(path + ".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            var state = Load(path,scope);
            var previous = state.Query;
            recorded = previous.HasValue;
            if (previous is { } priorRequest) unresolved=new(priorRequest.Target);
            LookRequest request;
            if (missing)
            {
                if (previous is not { } lost) return ReplacementStatus.Refused;
                prepare=lost with { RequestId=Guid.NewGuid(),Action=LookAction.InspectMissing };
            }
            if (prepare is { Action:LookAction.Inspect or LookAction.InspectMissing } inspect)
            {
                if (previous is { } retained && (retained.Target!=inspect.Target || retained.Scene!=inspect.Scene))
                    return ReplacementStatus.Review;
                var response=await send(session,inspect,inspect.RequestId,token).ConfigureAwait(false);
                if (!response.Completed || current()!=session || token.IsCancellationRequested ||
                    response.SceneReply is not LookReply { IsValid:true } proof ||
                    proof.Operation!=inspect.Operation || proof.RequestId!=inspect.RequestId ||
                    proof.Result is not (LookResult.Fresh or LookResult.Reconciled) ||
                    proof.Result==LookResult.Fresh && (proof.Serial!=1 || proof.Writer!=inspect.Operation))
                    return ReplacementStatus.Review;
                // A possible same-epoch decision must still be queried or closed.
                if (previous is { } pending && pending.Epoch==proof.Epoch &&
                    (proof.Result==LookResult.Fresh || proof.Serial<=pending.Serial))
                    return ReplacementStatus.Reconcile;
                if (state.Previous is { } old && old.Epoch==proof.Epoch &&
                    (proof.Result==LookResult.Fresh || proof.Serial<old.Serial ||
                     proof.Serial==old.Serial && proof.Writer!=old.Writer))
                    return ReplacementStatus.Review;
                if (previous!=null || state.Previous!=null)
                    File.Copy(path,path+"."+Guid.NewGuid().ToString("N")+".prior",false);
                // Previous is only used to echo the predecessor triple. No
                // inferred commit success and no automatic submission.
                Save(path,state with { Query=null, Previous=proof.Result==LookResult.Fresh ? null :
                    inspect with { Action=LookAction.Resolve,Epoch=proof.Epoch,Writer=proof.Writer,Serial=proof.Serial } });
                unresolved=null;
                return ReplacementStatus.Recovered;
            }
            if (prepare is { } start)
            {
                if (recorded) return ReplacementStatus.Reconcile;
                if (state.Previous is { } prior)
                    start = start with { Epoch=prior.Epoch, Serial=prior.Serial, Writer=prior.Writer };
                var reply = await send(session,start,start.RequestId,token).ConfigureAwait(false);
                if (reply.RejectReason==ProtocolRejectReason.OperationSequenceMismatch) return ReplacementStatus.Review;
                if (!reply.Completed || reply.SceneReply is not LookReply { IsValid:true, Result:LookResult.Prepared } grant ||
                    grant.RequestId != start.RequestId || grant.Operation != start.Operation ||
                    grant.Serial != start.Serial+1 || start.Epoch.HasValue && grant.Epoch != start.Epoch)
                    return ReplacementStatus.Refused;
                request = start with { RequestId=Guid.NewGuid(),Action=LookAction.Commit,Epoch=grant.Epoch,
                    Serial=grant.Serial,Writer=grant.Writer };
                Save(path,state with { Query=request with { Action=LookAction.Resolve } });
                unresolved=new(request.Target);
                recorded = true;
            }
            else if (previous is { } query)
                request = query with { RequestId=Guid.NewGuid(),Action=close ? LookAction.Close : LookAction.Resolve };
            else return ReplacementStatus.Ready;

            if (current() != session || token.IsCancellationRequested) return ReplacementStatus.Reconcile;
            var outcome = await send(session,request,request.RequestId,token).ConfigureAwait(false);
            if (!outcome.Completed || outcome.SceneReply is not LookReply answer) return ReplacementStatus.Reconcile;
            if (!answer.IsValid || answer.RequestId != request.RequestId || answer.Operation != request.Operation ||
                answer.Epoch != request.Epoch || answer.Serial != request.Serial || answer.Writer != request.Writer)
                return ReplacementStatus.Review;
            if (answer.Result == LookResult.Unresolved) return ReplacementStatus.Reconcile;
            if (answer.Result == LookResult.Abandoned && request.Action == LookAction.Close)
            {
                Save(path,state with { Query=null });
                unresolved=null;
                return ReplacementStatus.Closed;
            }
            if (answer.Result != LookResult.Closed &&
                (answer.Result != LookResult.Committed || answer.AppliedRevision != checked(request.Expected.Value+1)))
                return ReplacementStatus.Review;
            Save(path,state with { Query=null,Previous=request with { Action=LookAction.Resolve } });
            unresolved=null;
            return answer.Result == LookResult.Committed ? ReplacementStatus.Applied : ReplacementStatus.Closed;
        }
        catch (OperationCanceledException) { return recorded ? ReplacementStatus.Reconcile : ReplacementStatus.Refused; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or OverflowException)
        { return ReplacementStatus.Review; }
        finally { Volatile.Write(ref busy,0); }
    }
}
