using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Protocol;

namespace RSyncStageCraft.Tests;

public sealed class LookOperationTests
{
    [Fact]
    public void WaitingSharesLockOnlyTheirOwnActorsAndCancellationReleasesOnlyThatTarget()
    {
        var ops=new SceneOperations(()=>new SceneSession(1,"test",new("owner")),
            (_,_,_,_)=>throw new InvalidOperationException("No network operation expected"));
        var ids=Enumerable.Range(0,7).Select(_=>new RscObjectId(Guid.NewGuid())).ToArray();
        Assert.True(ops.BeginReplacement(ids[0]));
        Assert.False(ops.ReserveWaitingTarget(ids[0]));
        for(var i=1;i<=5;i++) Assert.True(ops.ReserveWaitingTarget(ids[i]));
        Assert.False(ops.ReserveWaitingTarget(ids[1]));
        Assert.False(ops.ReserveWaitingTarget(ids[6]));
        bool Blocked(int i)=>ops.Blocks(new DeleteObjectRequest(Guid.NewGuid(),ids[i],new(1)));
        Assert.False(Blocked(6));
        ops.ReleaseWaitingTarget(ids[2]);
        Assert.False(Blocked(2));
        Assert.True(Blocked(0));
        Assert.True(Blocked(1));
        ops.EndReplacement(ids[0]);
        Assert.True(ops.BeginReplacement(ids[1]));
        ops.ReleaseWaitingTarget(ids[1]);
        Assert.True(Blocked(1));
        ops.EndReplacement(ids[1]);
        Assert.False(Blocked(1));
        Assert.True(Blocked(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostReplyNeverResendsCommitAcrossRestart(bool close)
    {
        var root = Directory.CreateTempSubdirectory("receipt-").FullName;
        SceneSession current = new(1,"test",new("owner"));
        List<LookAction> sent = [];
        var epoch = Guid.NewGuid();
        var writer = Guid.NewGuid();
        LookRequest? commit = null;
        bool mismatch = true;
        Task<ServerCommandResult> Send(SceneSession session,object body,Guid id,CancellationToken token)
        {
            var q = Assert.IsType<LookRequest>(body);
            Assert.True(q.IsValid);
            Assert.Equal(id,q.RequestId);
            Assert.Equal(current,session);
            sent.Add(q.Action);
            if (q.Action == LookAction.Commit)
            {
                commit=q;
                return Task.FromResult(new ServerCommandResult(ServerCommandStatus.NotConnected){ OutcomeUnknown=true });
            }
            if (q.Action != LookAction.Prepare)
                Assert.Equal(commit!.Value,q with { RequestId=commit.Value.RequestId,Action=LookAction.Commit });
            var result = q.Action == LookAction.Prepare ? LookResult.Prepared :
                q.Action == LookAction.Close ? LookResult.Closed : close ? LookResult.Unresolved : LookResult.Committed;
            var reply = new LookReply(id,q.Operation,result,epoch,1,
                mismatch && q.Action == LookAction.Resolve ? Guid.NewGuid() : writer,result==LookResult.Committed ? 4 : 0);
            return Task.FromResult(new ServerCommandResult(ServerCommandStatus.Completed){ SceneReply=reply });
        }
        SceneOperations Fresh() => new(()=>current,Send);
        Task<ReplacementStatus> Start() => Fresh().ReplaceLookAsync(root,current.Serial,current.Account,
            new(Guid.NewGuid()),new(Guid.NewGuid()),new(3),new string('c',64),default);
        Task<ReplacementStatus> Read(bool cancel=false) => Fresh().CheckReplacementAsync(root,current.Serial,current.Account,cancel,default);
        Assert.Equal(ReplacementStatus.Reconcile,await Start());
        var resumed=Fresh();
        resumed.RecoverLock(root,current.Endpoint,current.Account);
        var deletion=new DeleteObjectRequest(Guid.NewGuid(),commit!.Value.Target,new(3));
        Assert.True(resumed.Blocks(deletion));
        Assert.True(resumed.Blocks(new UpdateObjectRequest(Guid.NewGuid(),deletion.ObjectId,new(3),
            new HumanTransformPatch(new(1,2,3),null))));
        Assert.False(resumed.Blocks(deletion with { ObjectId=new(Guid.NewGuid()) }));
        current=current with { Serial=2,Endpoint="other" };
        Assert.Equal(ReplacementStatus.Ready,await Read());
        current=current with { Endpoint="test" };
        Assert.Equal(ReplacementStatus.Reconcile,await Start());
        Assert.Equal(ReplacementStatus.Review,await Read());
        mismatch=false;
        Assert.Equal(close ? ReplacementStatus.Reconcile : ReplacementStatus.Applied,await Read());
        if (close) Assert.Equal(ReplacementStatus.Closed,await Read(true));
        Assert.Equal(ReplacementStatus.Ready,await Read());
        resumed.RecoverLock(root,current.Endpoint,current.Account);
        Assert.False(resumed.Blocks(deletion));
        Assert.True(resumed.BeginReplacement(deletion.ObjectId));
        Assert.True(resumed.Blocks(deletion));
        resumed.EndReplacement(deletion.ObjectId);
        Assert.False(resumed.Blocks(deletion));
        Assert.Equal(new[]{LookAction.Prepare,LookAction.Commit,LookAction.Resolve,LookAction.Resolve},sent.Take(4));
        Assert.Equal(close?5:4,sent.Count);
        var file = Assert.Single(Directory.GetFiles(root,"*.json"));
        var saved = File.ReadAllText(file);
        Assert.Contains("\"Query\":null,",saved,StringComparison.Ordinal);
        File.WriteAllText(file,saved.Replace("\"Query\":null,","",StringComparison.Ordinal));
        Assert.Equal(ReplacementStatus.Review,await Start());
        Assert.Single(sent,action=>action==LookAction.Commit);
    }
}
