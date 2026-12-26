using RSyncStageCraft.Core.Protocol;
using Host = RSyncStageCraft.Core.Actors.Humans.HumanReplacement<RSyncStageCraft.Tests.HumanReplacementTests.Lease>;

namespace RSyncStageCraft.Tests;

public sealed class HumanReplacementTests
{
    internal sealed class Lease : IDisposable
    {
        public int Releases { get; private set; }
        public void Dispose() => Assert.Equal(1, ++Releases);
    }
    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private readonly Clock time = new();
    private readonly HumanActorState a = new(new(Guid.NewGuid()),new(1),new("alice"),new RscSceneId(Guid.NewGuid()),
        new string('a',64),new(1,2,3),0,HumanWeaponVisibility.Hidden);

    private static Host.Ticket Spawn(Host host, HumanActorState state)
    {
        var ticket = Assert.IsType<Host.Ticket>(host.Observe(state));
        var lease = new Lease();
        host.Ready(ticket, lease);
        Assert.Same(lease, host.Take(ticket));
        Assert.Equal(state, host.Reveal(ticket));
        return ticket;
    }

    private HumanActorState Second => a with { Revision = new(2), AppearanceBundleId = new string('b',64) };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiveAndLateViewerConvergeAfterSingleHandoff(bool changeWeapon)
    {
        var host = new Host(time);
        var old = Spawn(host, a);
        var b = Second with { WeaponVisibility = changeWeapon ? HumanWeaponVisibility.Shown : a.WeaponVisibility };
        var next = host.Observe(b)!;
        Assert.True(host.Visible);
        Assert.Null(host.Observe(b));
        var lease = new Lease();
        host.Ready(next, lease);
        Assert.False(host.Visible);
        Assert.Null(host.Take(next));
        Assert.Same(old, host.Releasing);
        var moved = b with { Revision = new(3), Position = new(7,8,9), Yaw = 1 };
        Assert.Null(host.Observe(moved));
        host.Released(old,true,true);
        Assert.Same(lease, host.Take(next));
        Assert.Null(host.Take(next));
        Assert.Null(host.Reveal(old));
        Assert.Equal(moved, host.Reveal(next));
        var late = new Host(time);
        Spawn(late, moved);
        Assert.Equal(late.Desired,host.Desired);
        Assert.Null(host.Observe(a));
        Assert.True(host.Visible);
    }

    [Theory]
    [InlineData(false,true)]
    [InlineData(true,false)]
    public void UncertainReleaseBlocksSuccessor(bool providers, bool slot)
    {
        var host = new Host(time);
        var old = Spawn(host,a);
        var next = host.Observe(Second)!;
        var lease = new Lease();
        host.Ready(next,lease);
        host.Released(old,providers,slot);
        host.Released(old,true,true);
        Assert.True(host.Stopped);
        Assert.Null(host.Releasing);
        Assert.Null(host.Take(next));
        Assert.Equal(1,lease.Releases);
    }

    [Fact]
    public void SupersededPreparationAndHiddenSpawnNeverReveal()
    {
        var host = new Host(time);
        var old = Spawn(host,a);
        var b = host.Observe(Second)!;
        var c = host.Observe(a with { Revision = new(3), AppearanceBundleId = new string('c',64) })!;
        var stale = new Lease();
        host.Ready(b,stale);
        Assert.Equal(1,stale.Releases);
        Assert.True(host.Visible);
        host.Ready(c,new());
        host.Released(old,true,true);
        using var held = host.Take(c);
        Assert.NotNull(held);
        var next = host.Observe(Second with { Revision = new(4) })!;
        Assert.Null(host.Reveal(c));
        Assert.True(host.NeedsRelease);
        host.End();
        var late = new Lease();
        host.Ready(next,late);
        Assert.Equal(1,late.Releases);
        Assert.Null(host.Take(next));
    }

    [Fact]
    public void ExplicitReapplyHasItsOwnMarkerAndDuplicateBytesDoNotBuyTime()
    {
        var host = new Host(time);
        Spawn(host,a);
        var same = a with { Revision = new(2) };
        var next = host.Observe(same,2)!;
        Assert.NotNull(next);
        host.Progress(next,64);
        time.Seconds = 59;
        var change = host.Observe(same with { Revision = new(3), WeaponVisibility = HumanWeaponVisibility.Shown },2)!;
        host.Progress(change,64);
        time.Seconds = 60;
        host.Tick();
        Assert.False(host.Visible);
        Assert.True(host.NeedsRelease);
    }

    [Theory]
    [InlineData(59,true)]
    [InlineData(60,false)]
    [InlineData(61,false)]
    [InlineData(299,true)]
    [InlineData(300,false)]
    [InlineData(301,false)]
    public void StalenessBoundsAndLateSuccess(int seconds,bool visible)
    {
        var host = new Host(time);
        var old = Spawn(host,a);
        var next = host.Observe(Second)!;
        host.Progress(next,1);
        if (seconds > 61)
            for (int s=50;s<=250;s+=50)
            {
                time.Seconds=s;
                host.Progress(next,s);
                if (s==200)
                    next=host.Observe(Second with { Revision=new(3), WeaponVisibility=HumanWeaponVisibility.Shown })!;
            }
        time.Seconds=seconds;
        host.Progress(next,1);
        host.Tick();
        Assert.Equal(visible,host.Visible);
        host.Ready(next,new());
        host.Released(old,true,true);
        using var lease=host.Take(next);
        Assert.NotNull(host.Reveal(next));
    }
}
