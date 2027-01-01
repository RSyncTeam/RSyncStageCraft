using RSyncStageCraft.Core.Actors.Humans;
using RSyncStageCraft.Core.Protocol;
using System.Diagnostics;

namespace RSyncStageCraft.Tests;

public sealed class BodyPlaybackTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class Port : IHumanPosePort
    {
        public bool Enabled = true, Observed = true, Locked;
        public bool NoDefault, ChairFive;
        public ushort Override;
        public int Writes, Reads, Plays;
        public nint Draw = 10;
        public ushort Resolve(string key) => !Enabled ? (ushort)0 : (ushort)(key switch
        {
            "idle" => 3, "chair5" when ChairFive => 8004, _ when NoDefault => 0, "chair" => 643, "ground" => 654, "sleep" => 585, _ => 0
        });
        public BodyFrame Read(nint owner, ushort clip)
        {
            if (owner != 1) throw new InvalidOperationException();
            Reads++;
            return new(Draw,!Locked,Locked,0,Override,Observed);
        }
        public void Apply(nint owner, PoseStep step, ushort id)
        {
            if (owner != 1) throw new InvalidOperationException();
            Writes++;
            if (step == PoseStep.Lock) Locked = true;
            if (step == PoseStep.Unlock) Locked = false;
            if (step == PoseStep.Override) Override = id;
            if (step == PoseStep.Play) Plays++;
        }
    }

    [Theory]
    [InlineData("ground2", 654)]
    [InlineData("ground3", 654)]
    [InlineData("ground4", 654)]
    [InlineData("chair2", 643)]
    [InlineData("chair3", 643)]
    [InlineData("chair4", 643)]
    [InlineData("chair5", 643)]
    [InlineData("sleep2", 585)]
    [InlineData("sleep3", 585)]
    public void AbsentVariantUsesOnlyItsOwnPostureThenIdle(string key, int id)
    {
        var port = new Port();
        var play = new HumanPosePlayback();
        play.Tick(port,key,10,()=>1);
        play.Tick(port,key,10,()=>1);
        Assert.Equal(id, port.Override);
        Assert.Contains("locally", play.Notice);
        Assert.Equal(1,port.Plays);
        Assert.False(play.NeedsTick(key));
        port.NoDefault = true;
        play.Redrawn();
        port.Draw++;
        play.Tick(port,key,11,()=>1);
        play.Tick(port,key,11,()=>1);
        Assert.Equal(0, port.Override);
        Assert.False(port.Locked);
        Assert.Contains("standing idle locally",play.Notice);
        Assert.False(play.NeedsTick(key));
        Assert.Equal(2,port.Plays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameClipFallbackMustStillBeObservedWithoutReplay(bool recover)
    {
        long now = 50;
        var play = new HumanPosePlayback(() => now);
        var port = new Port();
        play.Tick(port,"chair",10,()=>1);
        play.Tick(port,"chair",10,()=>1);
        Assert.False(play.NeedsTick("chair"));
        port.Observed = false;
        play.Tick(port,"chair5",10,()=>1);
        Assert.True(play.NeedsTick("chair5"));
        Assert.Contains("Waiting",play.Notice);
        now += 2900;
        play.Tick(port,"chair2",10,()=>1);
        Assert.True(play.NeedsTick("chair2"));
        Assert.Contains("Waiting",play.Notice);
        port.Observed = recover;
        if (!recover) now += 100;
        play.Tick(port,"chair5",10,()=>1);
        Assert.Contains(recover ? "Chair sit locally" : "timeline 643 absent",play.Notice);
        Assert.False(play.NeedsTick("chair5"));
        Assert.Equal(1,port.Plays);
        Assert.Equal(3,port.Writes);
    }

    [Fact]
    public void ReturningToOriginalKeyCannotCancelMissingPostureObservation()
    {
        long now = 0;
        var play = new HumanPosePlayback(() => now);
        var port = new Port();
        play.Tick(port,"sleep",10,()=>1);
        play.Tick(port,"sleep",10,()=>1);
        port.Observed = false;
        play.Tick(port,"sleep3",10,()=>1);
        now = 3000;
        play.Tick(port,"sleep",10,()=>1);
        Assert.Contains("timeline 585 absent",play.Notice);
        Assert.Equal(1,port.Plays);
        Assert.Equal(3,port.Writes);
    }

    [Fact]
    public void SameDefaultDoesNotRestartAndANewDrawRestoresTheActualVariant()
    {
        var port = new Port();
        var play = new HumanPosePlayback();
        foreach (var key in new[]{"chair","chair","chair2","chair5"})
            play.Tick(port,key,10,()=>1);
        Assert.Equal(1,port.Plays);
        Assert.False(play.NeedsTick("chair5"));
        Assert.Contains("Chair sit locally",play.Notice);
        port.ChairFive = true;
        play.Redrawn();
        port.Draw++;
        play.Tick(port,"chair5",11,()=>1);
        play.Tick(port,"chair5",11,()=>1);
        Assert.Equal(8004,port.Override);
        Assert.Equal(2,port.Plays);
        Assert.False(play.NeedsTick("chair5"));
        Assert.Null(play.Notice);
    }

    [Fact]
    public void NewerRequestSupersedesPartialWriteAndRedrawCanRestoreIdle()
    {
        var play = new HumanPosePlayback();
        var port = new Port();
        play.Tick(port,"chair",10,()=>port.Writes == 1 ? HumanPosePlayback.Superseded : 1);
        Assert.True(port.Locked);
        Assert.Equal(0,port.Plays);
        play.Tick(port,"sleep",10,()=>1);
        Assert.Equal(585,port.Override);
        Assert.Equal(1,port.Plays);
        play.Redrawn();
        port.Draw++;
        play.Tick(port,"idle",11,()=>1);
        Assert.Equal(0,port.Override);
        Assert.False(port.Locked);
        Assert.Equal(2,port.Plays);
        play.Tick(port,"idle",11,()=>1);
        Assert.False(play.NeedsTick("idle"));
    }

    [Fact]
    public void FailureStopsWithoutASecondAttempt()
    {
        for (var limit = 0; limit <= 3; limit++)
        {
            var port = new Port();
            var play = new HumanPosePlayback();
            play.Tick(port,"chair",10,()=>port.Writes >= limit ? 0 : 1);
            play.Tick(port,"sleep",10,()=>1);
            Assert.Equal(limit,port.Writes);
            Assert.NotNull(play.Notice);
        }
        foreach (var p in new[] { new Port { Enabled=false }, new Port { Draw=11 },
            new Port { Locked=true }, new Port { Override=8 }, new Port { Observed=false } })
        {
            long now = 0;
            var play = new HumanPosePlayback(() => now);
            for (int i=0; i<200; i++, now+=20) play.Tick(p,"ground",10,()=>1);
            Assert.False(play.NeedsTick("ground"));
            Assert.Equal(0,p.Writes);
            Assert.NotNull(play.Notice);
        }
    }

    [Fact]
    public void MissingChoiceFallsBackOnlyOnThisReplica()
    {
        var p = new Port();
        var play = new HumanPosePlayback();
        play.Tick(p,"chair",10,()=>1);
        play.Tick(p,"stand2",10,()=>1);
        play.Tick(p,"stand2",10,()=>1);
        Assert.False(play.NeedsTick("stand2"));
        Assert.False(p.Locked);
        Assert.NotNull(play.Notice);
        Assert.Equal(2,p.Plays);
    }

    [Fact]
    public void SupersededBeforeFirstWriteDoesNotPlayIdleOrRestartChair()
    {
        foreach (var original in new[] { "idle", "chair" })
        {
            var play = new HumanPosePlayback();
            var p = new Port();
            play.Tick(p, original, 10, () => 1);
            play.Tick(p, original, 10, () => 1);
            int before = p.Writes, calls = 0;
            play.Tick(p, "sleep", 10, () => ++calls == 1 ? 1 : HumanPosePlayback.Superseded);
            p.Observed = false;
            play.Tick(p, original, 10, () => 1);
            Assert.False(play.NeedsTick(original));
            Assert.Equal(before, p.Writes);
        }
    }

    [Fact]
    public void SupersededChangeKeepsPendingConfirmationAndOriginalDeadline()
    {
        long now = 0;
        var play = new HumanPosePlayback(() => now);
        var p = new Port();
        play.Tick(p,"chair",10,()=>1);
        p.Observed = false;
        play.Tick(p,"chair",10,()=>1);
        now = 2500;
        int calls = 0;
        play.Tick(p,"sleep",10,()=> ++calls == 1 ? 1 : HumanPosePlayback.Superseded);
        Assert.True(play.NeedsTick("chair"));
        now = 3000;
        play.Tick(p,"chair",10,()=>1);
        Assert.Contains("timeline 643 absent", play.Notice);
        Assert.Equal(3, p.Writes);
    }

    [Fact]
    public void SupersessionPreservesFallbackUntilNewDrawResetsIt()
    {
        var play = new HumanPosePlayback();
        var p = new Port();
        play.Tick(p,"stand2",10,()=>1);
        int calls = 0;
        play.Tick(p,"chair",10,()=> ++calls == 1 ? 1 : HumanPosePlayback.Superseded);
        Assert.Contains("unavailable", play.Notice);
        play.Redrawn();
        p.Draw = 11;
        play.Tick(p,"idle",11,()=>1);
        Assert.Null(play.Notice);
        Assert.Equal(0, p.Writes);
    }

    [Fact]
    public void CancelledIdleWaitStartsFreshAndKeepsFallbackNotice()
    {
        long now = 50;
        var play = new HumanPosePlayback(() => now);
        var p = new Port { Observed = false };
        play.Tick(p,"chair",10,()=>1);
        Assert.True(play.NeedsTick("idle"));
        now += 5000;
        play.Tick(p,"idle",10,()=>1);
        Assert.Null(play.Notice);
        play.Tick(p,"chair",10,()=>1);
        Assert.Contains("Waiting", play.Notice);
        p.Observed = true;
        play.Tick(p,"chair",10,()=>1);
        play.Tick(p,"stand2",10,()=>1);
        p.Observed = false;
        play.Tick(p,"stand2",10,()=>1);
        p.Observed = true;
        play.Tick(p,"stand2",10,()=>1);
        Assert.Contains("unavailable", play.Notice);
        Assert.Equal(2, p.Plays);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(20)]
    public void SyntheticFrameCost(int count)
    {
        var group = Enumerable.Range(0,count).Select(_ => (body:new HumanPosePlayback(), port:new Port())).ToArray();
        Func<nint> owner = () => 1;
        foreach (var mode in new[] { "idle","chair","rapid","idle" })
        {
            void Frame(int index)
            {
                var key = mode == "rapid" ? (index % 2 == 0 ? "sleep" : "chair") : mode;
                foreach (var (body,port) in group)
                    if (body.NeedsTick(key)) body.Tick(port,key,10,owner);
            }
            for (int j=0; j<100; j++) Frame(j);
            var plays = group.Sum(x=>x.port.Plays);
            var reads = group.Sum(x=>x.port.Reads);
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            for (int i=0; i<10000; i++) Frame(i);
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var growth = GC.GetAllocatedBytesForCurrentThread()-bytes;
            output.WriteLine($"{count} {mode} 10000 frames {ms:F3} ms {growth} allocated bytes");
            Assert.Equal(plays + (mode=="rapid" ? count * 10000 : 0),group.Sum(x=>x.port.Plays));
            if (mode != "rapid") Assert.Equal(reads,group.Sum(x=>x.port.Reads));
        }
    }
}
